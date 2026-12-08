namespace AttachmentStorage.Core.Dataverse;

/// <summary>Column names that differ between notes and email attachments.</summary>
public sealed record AttachmentTable(
    string LogicalName,
    string PrimaryIdColumn,
    string BodyColumn,
    string FileNameColumn,
    string MimeTypeColumn,
    string FileSizeColumn)
{
    public static readonly AttachmentTable Annotation =
        new("annotation", "annotationid", "documentbody", "filename", "mimetype", "filesize");

    public static readonly AttachmentTable ActivityMimeAttachment =
        new("activitymimeattachment", "activitymimeattachmentid", "body", "filename", "mimetype", "filesize");

    public static AttachmentTable FromLogicalName(string logicalName) => logicalName.ToLowerInvariant() switch
    {
        "annotation" => Annotation,
        "activitymimeattachment" => ActivityMimeAttachment,
        _ => throw new NotSupportedException($"Table '{logicalName}' is not supported."),
    };

    public static bool IsSupported(string logicalName) =>
        logicalName.Equals("annotation", StringComparison.OrdinalIgnoreCase)
        || logicalName.Equals("activitymimeattachment", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The custom table that holds the pointer from a Dataverse record to its blob.
/// Notes (annotation) cannot have custom columns, so the pointer lives in its own table and
/// joins to the record by the record id stored as text (ams_objectid is an alternate key).
/// Because the table is ordinary data, it travels with the records when they are migrated
/// to another environment.
/// </summary>
public static class ReferenceTable
{
    public const string LogicalName = "ams_attachmentreference";
    public const string PrimaryId = "ams_attachmentreferenceid";
    public const string Name = "ams_name";                       // file name
    public const string ObjectId = "ams_objectid";               // annotation / attachment id (text, alternate key)
    public const string ObjectType = "ams_objecttype";           // "annotation" or "activitymimeattachment"
    public const string StorageAlias = "ams_storagealias";       // logical storage name, e.g. "primary"
    public const string BlobPath = "ams_blobpath";
    public const string OriginalBlobPath = "ams_originalblobpath";
    public const string MimeType = "ams_mimetype";
    public const string StoredMimeType = "ams_storedmimetype";
    public const string OriginalSize = "ams_originalsize";       // whole number
    public const string StoredSize = "ams_storedsize";           // whole number
    public const string Compressed = "ams_compressed";           // yes/no
    public const string Sha256 = "ams_sha256";                   // hash of the original bytes
    public const string OwnerOrganizationId = "ams_ownerorganizationid"; // org that uploaded the blob
    public const string AlternateKeyName = "ams_objectid_key";
}

public sealed record AttachmentContent(
    AttachmentTable Table,
    Guid Id,
    string FileName,
    string MimeType,
    byte[] Bytes);

public sealed record AttachmentReference
{
    public Guid? ReferenceId { get; init; }
    public required string ObjectType { get; init; }
    public required Guid ObjectId { get; init; }
    public required string FileName { get; init; }
    public required string StorageAlias { get; init; }
    public required string BlobPath { get; init; }
    public string? OriginalBlobPath { get; init; }
    public required string MimeType { get; init; }
    public required string StoredMimeType { get; init; }
    public long OriginalSize { get; init; }
    public long StoredSize { get; init; }
    public bool Compressed { get; init; }
    public string? Sha256 { get; init; }
    public Guid OwnerOrganizationId { get; init; }
}
