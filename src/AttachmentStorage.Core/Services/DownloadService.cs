using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Storage;

namespace AttachmentStorage.Core.Services;

public sealed record DownloadTicket(Uri Url, string FileName, string ContentType, DateTimeOffset ExpiresOn, bool Compressed);

/// <summary>
/// Builds a short-lived read link. The caller (the Dataverse plugin behind the ams_GetAttachmentUrl
/// Custom API) has already retrieved the record as the signed-in user, so Dataverse security has been
/// enforced before this is reached.
/// </summary>
public sealed class DownloadService
{
    private readonly EnvironmentRegistry _registry;
    private readonly IDataverseGatewayFactory _gateways;
    private readonly IBlobStore _blobs;

    public DownloadService(EnvironmentRegistry registry, IDataverseGatewayFactory gateways, IBlobStore blobs)
    {
        _registry = registry;
        _gateways = gateways;
        _blobs = blobs;
    }

    public async Task<DownloadTicket?> CreateTicketAsync(string environmentName, Guid recordId, bool original, CancellationToken ct)
    {
        var (location, reference, _) = await ResolveAsync(environmentName, recordId, original, ct);
        if (location is null || reference is null)
        {
            return null;
        }

        var lifetime = TimeSpan.FromMinutes(Math.Clamp(_registry.Options.Sas.LifetimeMinutes, 1, 60));
        var contentType = location.Kind == BlobKind.Original ? reference.MimeType : reference.StoredMimeType;
        var url = await _blobs.CreateReadUriAsync(location, reference.FileName, contentType, lifetime, ct);
        return new DownloadTicket(url, reference.FileName, contentType, DateTimeOffset.UtcNow.Add(lifetime), reference.Compressed && location.Kind == BlobKind.Stored);
    }

    public async Task<(byte[] Content, AttachmentReference Reference)?> GetContentAsync(string environmentName, Guid recordId, CancellationToken ct)
    {
        var (location, reference, _) = await ResolveAsync(environmentName, recordId, original: false, ct);
        if (location is null || reference is null)
        {
            return null;
        }

        return (await _blobs.DownloadAsync(location, ct), reference);
    }

    private async Task<(BlobLocation? Location, AttachmentReference? Reference, EnvironmentOptions Env)> ResolveAsync(
        string environmentName, Guid recordId, bool original, CancellationToken ct)
    {
        var (_, env) = _registry.GetByName(environmentName);
        var reference = await _gateways.Get(environmentName).GetReferenceAsync(recordId, ct);
        if (reference is null)
        {
            return (null, null, env);
        }

        if (!_registry.CanRead(env, reference.StorageAlias))
        {
            throw new UnauthorizedAccessException(
                $"Environment '{environmentName}' is not allowed to read storage alias '{reference.StorageAlias}'. Add it to ReadableStorageAliases.");
        }

        var location = original && !string.IsNullOrEmpty(reference.OriginalBlobPath)
            ? new BlobLocation(reference.StorageAlias, BlobKind.Original, reference.OriginalBlobPath)
            : new BlobLocation(reference.StorageAlias, BlobKind.Stored, reference.BlobPath);
        return (location, reference, env);
    }
}
