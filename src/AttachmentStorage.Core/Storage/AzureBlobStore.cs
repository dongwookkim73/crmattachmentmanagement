using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AttachmentStorage.Core.Configuration;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;

namespace AttachmentStorage.Core.Storage;

/// <summary>
/// Azure Blob implementation using managed identity (no account keys, no stored SAS).
/// Roles on each storage account: "Storage Blob Data Owner" (upload, delete, read/write index tags,
/// find by tags) and "Storage Blob Delegator" (user delegation SAS for downloads).
/// GUESS: "Storage Blob Data Contributor" plus a custom role for the tags actions also works;
/// confirm which role your tenant allows in the PoC.
/// </summary>
public sealed class AzureBlobStore : IBlobStore
{
    private readonly EnvironmentRegistry _registry;
    private readonly TokenCredential _credential;
    private readonly ConcurrentDictionary<string, BlobServiceClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UserDelegationKey> _delegationKeys = new(StringComparer.OrdinalIgnoreCase);

    public AzureBlobStore(EnvironmentRegistry registry, TokenCredential credential)
    {
        _registry = registry;
        _credential = credential;
    }

    public async Task UploadAsync(BlobUpload upload, CancellationToken ct)
    {
        var blob = GetBlob(new BlobLocation(upload.Alias, upload.Kind, upload.Path));
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = upload.ContentType },
            Metadata = upload.Metadata,
            Tags = upload.Tags,
            AccessTier = string.IsNullOrWhiteSpace(upload.AccessTier) ? null : new AccessTier(upload.AccessTier),
            // Large files are sent in 8 MB blocks, 4 in parallel.
            TransferOptions = new Azure.Storage.StorageTransferOptions
            {
                InitialTransferSize = 8 * 1024 * 1024,
                MaximumTransferSize = 8 * 1024 * 1024,
                MaximumConcurrency = 4,
            },
        };

        await blob.UploadAsync(BinaryData.FromBytes(upload.Content), options, ct);
    }

    public async Task<bool> DeleteAsync(BlobLocation location, CancellationToken ct)
    {
        var response = await GetBlob(location).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
        return response.Value;
    }

    public async Task<IDictionary<string, string>?> GetTagsAsync(BlobLocation location, CancellationToken ct)
    {
        try
        {
            var response = await GetBlob(location).GetTagsAsync(cancellationToken: ct);
            return response.Value.Tags;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public Task SetTagsAsync(BlobLocation location, IDictionary<string, string> tags, CancellationToken ct) =>
        GetBlob(location).SetTagsAsync(tags, cancellationToken: ct);

    public async Task<byte[]> DownloadAsync(BlobLocation location, CancellationToken ct)
    {
        var response = await GetBlob(location).DownloadContentAsync(ct);
        return response.Value.Content.ToArray();
    }

    public async Task<Uri> CreateReadUriAsync(BlobLocation location, string downloadFileName, string contentType, TimeSpan lifetime, CancellationToken ct)
    {
        var blob = GetBlob(location);
        var key = await GetDelegationKeyAsync(location.Alias, ct);
        var sas = new BlobSasBuilder
        {
            BlobContainerName = blob.BlobContainerName,
            BlobName = blob.Name,
            Resource = "b",
            StartsOn = DateTimeOffset.UtcNow.AddMinutes(-2),
            ExpiresOn = DateTimeOffset.UtcNow.Add(lifetime),
            Protocol = SasProtocol.Https,
            ContentDisposition = ContentDispositionHeader(downloadFileName),
            ContentType = contentType,
        };
        sas.SetPermissions(BlobSasPermissions.Read);

        var builder = new BlobUriBuilder(blob.Uri)
        {
            Sas = sas.ToSasQueryParameters(key, blob.AccountName),
        };
        return builder.ToUri();
    }

    public async IAsyncEnumerable<(string Path, IDictionary<string, string> Tags)> FindByObjectIdAsync(
        string alias, BlobKind kind, Guid objectId, [EnumeratorCancellation] CancellationToken ct)
    {
        var container = GetContainer(alias, kind);
        var query = $"\"{BlobTags.ObjectId}\" = '{objectId:D}'";
        await foreach (var item in container.FindBlobsByTagsAsync(query, ct))
        {
            var tags = await container.GetBlobClient(item.BlobName).GetTagsAsync(cancellationToken: ct);
            yield return (item.BlobName, tags.Value.Tags);
        }
    }

    public async IAsyncEnumerable<BlobItemInfo> ListAsync(string alias, BlobKind kind, string? prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        var container = GetContainer(alias, kind);
        await foreach (var item in container.GetBlobsAsync(BlobTraits.Metadata | BlobTraits.Tags, BlobStates.None, prefix, ct))
        {
            yield return new BlobItemInfo(
                item.Name,
                item.Tags ?? new Dictionary<string, string>(),
                item.Metadata ?? new Dictionary<string, string>());
        }
    }

    public async IAsyncEnumerable<string> FindByTagQueryAsync(string alias, BlobKind kind, string tagQuery, [EnumeratorCancellation] CancellationToken ct)
    {
        var container = GetContainer(alias, kind);
        await foreach (var item in container.FindBlobsByTagsAsync(tagQuery, ct))
        {
            yield return item.BlobName;
        }
    }

    internal static string ContentDispositionHeader(string fileName)
    {
        var ascii = new string(fileName.Select(c => c < 32 || c > 126 || c == '"' || c == '\\' ? '_' : c).ToArray());
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    private BlobClient GetBlob(BlobLocation location) =>
        GetContainer(location.Alias, location.Kind).GetBlobClient(location.Path);

    private BlobContainerClient GetContainer(string alias, BlobKind kind)
    {
        var target = _registry.GetStorage(alias);
        return GetService(alias).GetBlobContainerClient(kind == BlobKind.Original ? target.OriginalsContainer : target.Container);
    }

    private BlobServiceClient GetService(string alias) =>
        _clients.GetOrAdd(alias, a => new BlobServiceClient(new Uri(_registry.GetStorage(a).BlobServiceUri), _credential));

    private async Task<UserDelegationKey> GetDelegationKeyAsync(string alias, CancellationToken ct)
    {
        if (_delegationKeys.TryGetValue(alias, out var cached) && cached.SignedExpiresOn > DateTimeOffset.UtcNow.AddMinutes(30))
        {
            return cached;
        }

        var response = await GetService(alias).GetUserDelegationKeyAsync(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(6), ct);
        _delegationKeys[alias] = response.Value;
        return response.Value;
    }
}
