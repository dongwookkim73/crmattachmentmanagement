using System.Runtime.CompilerServices;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Options;

namespace AttachmentStorage.Tests;

internal static class TestConfig
{
    public static readonly Guid ProdOrg = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    public static readonly Guid UatOrg = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    public static EnvironmentRegistry Registry(Action<AttachmentStorageOptions>? configure = null)
    {
        var options = new AttachmentStorageOptions
        {
            StorageAccounts = { ["primary"] = new StorageTargetOptions { BlobServiceUri = "https://x.blob.core.windows.net" } },
            Environments =
            {
                ["prod"] = new EnvironmentOptions { OrganizationId = ProdOrg, Url = "https://prod.crm5.dynamics.com", StorageAlias = "primary" },
                ["uat"] = new EnvironmentOptions { OrganizationId = UatOrg, Url = "https://uat.crm5.dynamics.com", StorageAlias = "primary", DeletePolicy = DeletePolicy.DeleteIfOwner },
            },
        };
        configure?.Invoke(options);
        return new EnvironmentRegistry(Options.Create(options));
    }
}

internal sealed class FakeGateway(Guid organizationId) : IDataverseGateway
{
    public Guid OrganizationId { get; } = organizationId;
    public Dictionary<Guid, AttachmentContent> Records { get; } = new();
    public Dictionary<Guid, AttachmentReference> References { get; } = new();
    public HashSet<Guid> Cleared { get; } = new();
    public HashSet<Guid> Unsafe { get; } = new();
    public bool FailClear { get; set; }

    public Task<AttachmentContent?> GetAttachmentAsync(AttachmentTable table, Guid id, CancellationToken ct) =>
        Task.FromResult(Records.TryGetValue(id, out var c) && !Cleared.Contains(id) ? c : null);

    public Task ClearBodyAsync(AttachmentTable table, Guid id, CancellationToken ct)
    {
        if (FailClear)
        {
            throw new InvalidOperationException("cannot update a sent email");
        }

        Cleared.Add(id);
        return Task.CompletedTask;
    }

    public Task RestoreBodyAsync(AttachmentTable table, Guid id, byte[] bytes, CancellationToken ct)
    {
        Cleared.Remove(id);
        return Task.CompletedTask;
    }

    public Task<AttachmentReference?> GetReferenceAsync(Guid objectId, CancellationToken ct) =>
        Task.FromResult(References.TryGetValue(objectId, out var r) ? r with { ReferenceId = objectId } : null);

    public Task UpsertReferenceAsync(AttachmentReference reference, CancellationToken ct)
    {
        References[reference.ObjectId] = reference;
        return Task.CompletedTask;
    }

    public Task DeleteReferenceAsync(Guid objectId, CancellationToken ct)
    {
        References.Remove(objectId);
        return Task.CompletedTask;
    }

    public Task<bool> RecordExistsAsync(AttachmentTable table, Guid id, CancellationToken ct) => Task.FromResult(Records.ContainsKey(id));

    public Task<bool> IsSafeToOffloadAsync(AttachmentTable table, Guid id, CancellationToken ct) => Task.FromResult(!Unsafe.Contains(id));

    public async IAsyncEnumerable<(Guid Id, long Size)> FindRecordsWithBodyAsync(AttachmentTable table, long minSize, DateTime? createdBefore, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (id, c) in Records.ToList())
        {
            if (!Cleared.Contains(id) && c.Table == table && c.Bytes.Length > minSize)
            {
                yield return (id, c.Bytes.Length);
            }
        }

        await Task.CompletedTask;
    }

    public Task<HashSet<Guid>> FilterExistingAsync(AttachmentTable table, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult(ids.Where(Records.ContainsKey).ToHashSet());
}

internal sealed class FakeGatewayFactory : IDataverseGatewayFactory
{
    public Dictionary<string, FakeGateway> Gateways { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["prod"] = new FakeGateway(TestConfig.ProdOrg),
        ["uat"] = new FakeGateway(TestConfig.UatOrg),
    };

    public IDataverseGateway Get(string environmentName) => Gateways[environmentName];
}

internal sealed class FakeBlobStore : IBlobStore
{
    public sealed record Item(byte[] Content, string ContentType, Dictionary<string, string> Metadata, Dictionary<string, string> Tags, string? Tier);

    public Dictionary<(string Alias, BlobKind Kind, string Path), Item> Items { get; } = new();

    public Task UploadAsync(BlobUpload upload, CancellationToken ct)
    {
        Items[(upload.Alias, upload.Kind, upload.Path)] = new Item(upload.Content, upload.ContentType, new(upload.Metadata), new(upload.Tags), upload.AccessTier);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(BlobLocation l, CancellationToken ct) => Task.FromResult(Items.Remove((l.Alias, l.Kind, l.Path)));

    public Task<IDictionary<string, string>?> GetTagsAsync(BlobLocation l, CancellationToken ct) =>
        Task.FromResult<IDictionary<string, string>?>(Items.TryGetValue((l.Alias, l.Kind, l.Path), out var i) ? new Dictionary<string, string>(i.Tags) : null);

    public Task SetTagsAsync(BlobLocation l, IDictionary<string, string> tags, CancellationToken ct)
    {
        var item = Items[(l.Alias, l.Kind, l.Path)];
        Items[(l.Alias, l.Kind, l.Path)] = item with { Tags = new(tags) };
        return Task.CompletedTask;
    }

    public Task<byte[]> DownloadAsync(BlobLocation l, CancellationToken ct) => Task.FromResult(Items[(l.Alias, l.Kind, l.Path)].Content);

    public Task<Uri> CreateReadUriAsync(BlobLocation l, string fileName, string contentType, TimeSpan lifetime, CancellationToken ct) =>
        Task.FromResult(new Uri($"https://x.blob.core.windows.net/{l.Kind}/{l.Path}?sig=test"));

    public async IAsyncEnumerable<(string Path, IDictionary<string, string> Tags)> FindByObjectIdAsync(string alias, BlobKind kind, Guid objectId, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var ((a, k, p), i) in Items.ToList())
        {
            if (a == alias && k == kind && i.Tags.GetValueOrDefault(BlobTags.ObjectId) == objectId.ToString("D"))
            {
                yield return (p, i.Tags);
            }
        }

        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<BlobItemInfo> ListAsync(string alias, BlobKind kind, string? prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var ((a, k, p), i) in Items.ToList())
        {
            if (a == alias && k == kind && (prefix is null || p.StartsWith(prefix, StringComparison.Ordinal)))
            {
                yield return new BlobItemInfo(p, i.Tags, i.Metadata);
            }
        }

        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> FindByTagQueryAsync(string alias, BlobKind kind, string tagQuery, [EnumeratorCancellation] CancellationToken ct)
    {
        // Only understands the purge query: deleted = 'true' AND deletedon < 'date'.
        var cutoff = tagQuery[(tagQuery.LastIndexOf('<') + 1)..].Trim().Trim('\'');
        foreach (var ((a, k, p), i) in Items.ToList())
        {
            if (a == alias && k == kind && i.Tags.GetValueOrDefault(BlobTags.Deleted) == "true"
                && string.CompareOrdinal(i.Tags.GetValueOrDefault(BlobTags.DeletedOn), cutoff) < 0)
            {
                yield return p;
            }
        }

        await Task.CompletedTask;
    }
}
