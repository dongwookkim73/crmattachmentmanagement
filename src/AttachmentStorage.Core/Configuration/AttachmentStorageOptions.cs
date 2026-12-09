namespace AttachmentStorage.Core.Configuration;

/// <summary>
/// Root configuration. Bound from the "AttachmentStorage" section (Function app settings use
/// double underscores, for example AttachmentStorage__Environments__prod__Url).
/// </summary>
public sealed class AttachmentStorageOptions
{
    public const string SectionName = "AttachmentStorage";

    /// <summary>
    /// Storage targets keyed by a logical alias (for example "primary").
    /// Dataverse only ever stores the alias and the blob path, never the account URL.
    /// That is what lets a record migrated to another environment keep pointing at the
    /// same blob: the new environment maps the same alias to the same account.
    /// </summary>
    public Dictionary<string, StorageTargetOptions> StorageAccounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Dataverse environments served by this deployment, keyed by a friendly name.</summary>
    public Dictionary<string, EnvironmentOptions> Environments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public CompressionOptions Compression { get; set; } = new();

    public SasOptions Sas { get; set; } = new();
}

public sealed class StorageTargetOptions
{
    /// <summary>For example https://contosoattach.blob.core.windows.net</summary>
    public string BlobServiceUri { get; set; } = string.Empty;

    /// <summary>Container for the stored (possibly compressed) files.</summary>
    public string Container { get; set; } = "crm-attachments";

    /// <summary>Container for uncompressed originals, used only when Compression.KeepOriginal is true.</summary>
    public string OriginalsContainer { get; set; } = "crm-attachments-originals";
}

public enum DeletePolicy
{
    /// <summary>Delete the blob, but only if this environment is the one that uploaded it.</summary>
    DeleteIfOwner,

    /// <summary>Never delete blobs. Only the Dataverse reference row is removed.</summary>
    Retain,

    /// <summary>Do not delete; tag the blob as deleted so a lifecycle rule can remove it later.</summary>
    TagAsDeleted,
}

public sealed class EnvironmentOptions
{
    /// <summary>Dataverse organization id (the webhook payload carries it).</summary>
    public Guid OrganizationId { get; set; }

    /// <summary>For example https://contoso.crm5.dynamics.com</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Alias of the storage target new uploads go to (key of StorageAccounts).</summary>
    public string StorageAlias { get; set; } = "primary";

    /// <summary>
    /// Extra aliases this environment may read from. Useful when records were migrated from an
    /// environment that wrote to a different alias. Downloads resolve the alias stored on the
    /// reference row, so it must be either StorageAlias or listed here.
    /// </summary>
    public List<string> ReadableStorageAliases { get; set; } = new();

    /// <summary>Whether this environment moves new attachments to blob storage.</summary>
    public bool OffloadEnabled { get; set; } = true;

    public DeletePolicy DeletePolicy { get; set; } = DeletePolicy.DeleteIfOwner;

    /// <summary>Files smaller than this stay in Dataverse. 0 = move everything.</summary>
    public long MinFileSizeBytes { get; set; }

    /// <summary>Which tables to handle: annotation, activitymimeattachment.</summary>
    public List<string> Tables { get; set; } = new() { "annotation", "activitymimeattachment" };

    /// <summary>Optional: client id of a user-assigned managed identity. Empty = system-assigned / developer credential.</summary>
    public string? ManagedIdentityClientId { get; set; }
}

public sealed class CompressionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Only images larger than this are compressed. Default 2 MB.</summary>
    public long ThresholdBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Target size as a fraction of the original. 0.2 = about 80 % smaller.</summary>
    public double TargetRatio { get; set; } = 0.2;

    /// <summary>Longest edge in pixels after resizing. 0 = never resize.</summary>
    public int MaxDimension { get; set; } = 3840;

    /// <summary>Lowest JPEG/WebP quality the compressor will go down to.</summary>
    public int MinQuality { get; set; } = 45;

    /// <summary>Start quality for the first attempt.</summary>
    public int StartQuality { get; set; } = 82;

    /// <summary>
    /// PNG files have no lossy mode. When true, PNGs without transparency are re-encoded as JPEG
    /// (the file name extension in Dataverse is left unchanged; the blob keeps the new content type).
    /// </summary>
    public bool ConvertOpaquePngToJpeg { get; set; } = false;

    /// <summary>Keep the uncompressed original in the originals container. Still undecided, so configurable.</summary>
    public bool KeepOriginal { get; set; } = false;

    /// <summary>Access tier for kept originals: Hot, Cool, Cold or Archive.</summary>
    public string OriginalAccessTier { get; set; } = "Cold";
}

public sealed class SasOptions
{
    public int LifetimeMinutes { get; set; } = 5;
}
