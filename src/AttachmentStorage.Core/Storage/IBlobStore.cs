namespace AttachmentStorage.Core.Storage;

public enum BlobKind
{
    Stored,
    Original,
}

public sealed record BlobUpload(
    string Alias,
    BlobKind Kind,
    string Path,
    byte[] Content,
    string ContentType,
    IDictionary<string, string> Metadata,
    IDictionary<string, string> Tags,
    string? AccessTier = null);

public sealed record BlobLocation(string Alias, BlobKind Kind, string Path);

public sealed record BlobItemInfo(string Path, IDictionary<string, string> Tags, IDictionary<string, string> Metadata);

public interface IBlobStore
{
    /// <summary>Lists every blob with its tags and metadata (used by relink).</summary>
    IAsyncEnumerable<BlobItemInfo> ListAsync(string alias, BlobKind kind, string? prefix, CancellationToken ct);

    /// <summary>Runs a blob index tag query, for example "ams_deleted" = 'true'.</summary>
    IAsyncEnumerable<string> FindByTagQueryAsync(string alias, BlobKind kind, string tagQuery, CancellationToken ct);

    Task UploadAsync(BlobUpload upload, CancellationToken ct);

    Task<bool> DeleteAsync(BlobLocation location, CancellationToken ct);

    Task<IDictionary<string, string>?> GetTagsAsync(BlobLocation location, CancellationToken ct);

    Task SetTagsAsync(BlobLocation location, IDictionary<string, string> tags, CancellationToken ct);

    Task<byte[]> DownloadAsync(BlobLocation location, CancellationToken ct);

    /// <summary>Short-lived, read-only user delegation SAS (no account keys involved).</summary>
    Task<Uri> CreateReadUriAsync(BlobLocation location, string downloadFileName, string contentType, TimeSpan lifetime, CancellationToken ct);

    /// <summary>Finds blobs by the ams_objectid index tag. Used to relink records in another environment.</summary>
    IAsyncEnumerable<(string Path, IDictionary<string, string> Tags)> FindByObjectIdAsync(string alias, BlobKind kind, Guid objectId, CancellationToken ct);
}

public static class BlobTags
{
    public const string ObjectId = "ams_objectid";
    public const string ObjectType = "ams_objecttype";
    public const string OwnerOrganization = "ams_ownerorg";
    public const string Deleted = "ams_deleted";
    public const string DeletedBy = "ams_deletedby";
    public const string DeletedOn = "ams_deletedon";
}

/// <summary>Blob metadata keys. Metadata must be ASCII, so the file name is stored base64-encoded.</summary>
public static class BlobMetadata
{
    public const string ObjectId = "ams_objectid";
    public const string ObjectType = "ams_objecttype";
    public const string FileNameBase64 = "ams_filename_b64";
    public const string MimeType = "ams_mimetype";
    public const string OriginalSize = "ams_originalsize";
    public const string Sha256 = "ams_sha256";
    public const string Compressed = "ams_compressed";
    public const string OriginalPath = "ams_originalpath";
    public const string OwnerOrganization = "ams_ownerorg";
}

public static class DictionaryExtensions
{
    /// <summary>Case-insensitive lookup; blob metadata keys may come back in a different case.</summary>
    public static string? Get(this IDictionary<string, string> values, string key)
    {
        if (values.TryGetValue(key, out var direct))
        {
            return direct;
        }

        foreach (var (k, v) in values)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }

        return null;
    }
}
