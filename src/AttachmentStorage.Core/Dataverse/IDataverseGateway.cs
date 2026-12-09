namespace AttachmentStorage.Core.Dataverse;

/// <summary>All Dataverse calls the services need. One instance per environment.</summary>
public interface IDataverseGateway
{
    Guid OrganizationId { get; }

    /// <summary>Returns null when the record has no file body (already moved, or a plain note).</summary>
    Task<AttachmentContent?> GetAttachmentAsync(AttachmentTable table, Guid id, CancellationToken ct);

    /// <summary>Clears the file body in Dataverse. The file name stays so users still see the attachment.</summary>
    Task ClearBodyAsync(AttachmentTable table, Guid id, CancellationToken ct);

    /// <summary>Writes the file body back (used by the restore command).</summary>
    Task RestoreBodyAsync(AttachmentTable table, Guid id, byte[] bytes, CancellationToken ct);

    Task<AttachmentReference?> GetReferenceAsync(Guid objectId, CancellationToken ct);

    /// <summary>Creates or updates the reference row by its alternate key (ams_objectid).</summary>
    Task UpsertReferenceAsync(AttachmentReference reference, CancellationToken ct);

    Task DeleteReferenceAsync(Guid objectId, CancellationToken ct);

    Task<bool> RecordExistsAsync(AttachmentTable table, Guid id, CancellationToken ct);

    /// <summary>
    /// False when clearing the body now could lose data. Email attachments are only moved once the email is
    /// sent or received (Completed); attachments of drafts and email templates stay in Dataverse because
    /// Dataverse copies them when the email is sent or the template is used.
    /// </summary>
    Task<bool> IsSafeToOffloadAsync(AttachmentTable table, Guid id, CancellationToken ct);

    /// <summary>
    /// Pages through records that still hold a file body larger than minSize, for the bulk migration.
    /// </summary>
    IAsyncEnumerable<(Guid Id, long Size)> FindRecordsWithBodyAsync(AttachmentTable table, long minSize, DateTime? createdBefore, CancellationToken ct);

    /// <summary>Returns which of the given ids exist in this environment.</summary>
    Task<HashSet<Guid>> FilterExistingAsync(AttachmentTable table, IReadOnlyCollection<Guid> ids, CancellationToken ct);
}
