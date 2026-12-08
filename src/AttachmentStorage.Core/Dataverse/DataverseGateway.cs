using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace AttachmentStorage.Core.Dataverse;

/// <summary>Dataverse access through Microsoft.PowerPlatform.Dataverse.Client (not the legacy CrmServiceClient).</summary>
public sealed class DataverseGateway : IDataverseGateway
{
    private const int PageSize = 500;
    private readonly IOrganizationServiceAsync2 _service;
    private readonly ILogger _logger;

    public DataverseGateway(IOrganizationServiceAsync2 service, Guid organizationId, ILogger logger)
    {
        _service = service;
        OrganizationId = organizationId;
        _logger = logger;
    }

    public Guid OrganizationId { get; }

    public async Task<AttachmentContent?> GetAttachmentAsync(AttachmentTable table, Guid id, CancellationToken ct)
    {
        var entity = await _service.RetrieveAsync(
            table.LogicalName,
            id,
            new ColumnSet(table.BodyColumn, table.FileNameColumn, table.MimeTypeColumn, table.FileSizeColumn),
            ct);

        var body = entity.GetAttributeValue<string>(table.BodyColumn);
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        // GUESS: documentbody / body returned in one call is fine up to the org's max attachment size
        // (128 MB at most). If very large files fail, switch to InitializeAnnotationBlocksDownload / DownloadBlock.
        var bytes = Convert.FromBase64String(body);
        var fileName = entity.GetAttributeValue<string>(table.FileNameColumn) ?? $"{id}.bin";
        var mimeType = entity.GetAttributeValue<string>(table.MimeTypeColumn) ?? "application/octet-stream";
        return new AttachmentContent(table, id, fileName, mimeType, bytes);
    }

    public async Task ClearBodyAsync(AttachmentTable table, Guid id, CancellationToken ct)
    {
        // GUESS (verify in a PoC): setting the body to null keeps filename and mimetype, and filesize drops to 0.
        // For email attachments of sent emails Dataverse may refuse the update; the caller logs and leaves the
        // body in place in that case so nothing is lost.
        var update = new Entity(table.LogicalName, id)
        {
            [table.BodyColumn] = null,
        };
        await _service.UpdateAsync(update, ct);
    }

    public async Task RestoreBodyAsync(AttachmentTable table, Guid id, byte[] bytes, CancellationToken ct)
    {
        var update = new Entity(table.LogicalName, id)
        {
            [table.BodyColumn] = Convert.ToBase64String(bytes),
        };
        await _service.UpdateAsync(update, ct);
    }

    public async Task<AttachmentReference?> GetReferenceAsync(Guid objectId, CancellationToken ct)
    {
        var query = new QueryExpression(ReferenceTable.LogicalName)
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 1,
        };
        query.Criteria.AddCondition(ReferenceTable.ObjectId, ConditionOperator.Equal, Normalize(objectId));
        var result = await _service.RetrieveMultipleAsync(query, ct);
        var row = result.Entities.FirstOrDefault();
        return row is null ? null : Map(row);
    }

    public async Task UpsertReferenceAsync(AttachmentReference reference, CancellationToken ct)
    {
        var entity = new Entity(ReferenceTable.LogicalName, ReferenceTable.ObjectId, Normalize(reference.ObjectId))
        {
            [ReferenceTable.Name] = Truncate(reference.FileName, 400),
            [ReferenceTable.ObjectType] = reference.ObjectType,
            [ReferenceTable.StorageAlias] = reference.StorageAlias,
            [ReferenceTable.BlobPath] = reference.BlobPath,
            [ReferenceTable.OriginalBlobPath] = reference.OriginalBlobPath,
            [ReferenceTable.MimeType] = reference.MimeType,
            [ReferenceTable.StoredMimeType] = reference.StoredMimeType,
            [ReferenceTable.OriginalSize] = (int)Math.Min(reference.OriginalSize, int.MaxValue),
            [ReferenceTable.StoredSize] = (int)Math.Min(reference.StoredSize, int.MaxValue),
            [ReferenceTable.Compressed] = reference.Compressed,
            [ReferenceTable.Sha256] = reference.Sha256,
            [ReferenceTable.OwnerOrganizationId] = reference.OwnerOrganizationId.ToString("D"),
        };

        await _service.ExecuteAsync(new Microsoft.Xrm.Sdk.Messages.UpsertRequest { Target = entity }, ct);
    }

    public async Task DeleteReferenceAsync(Guid objectId, CancellationToken ct)
    {
        var existing = await GetReferenceAsync(objectId, ct);
        if (existing?.ReferenceId is Guid id)
        {
            await _service.DeleteAsync(ReferenceTable.LogicalName, id, ct);
        }
    }

    public async Task<bool> RecordExistsAsync(AttachmentTable table, Guid id, CancellationToken ct)
    {
        var query = new QueryExpression(table.LogicalName)
        {
            ColumnSet = new ColumnSet(table.PrimaryIdColumn),
            TopCount = 1,
        };
        query.Criteria.AddCondition(table.PrimaryIdColumn, ConditionOperator.Equal, id);
        var result = await _service.RetrieveMultipleAsync(query, ct);
        return result.Entities.Count > 0;
    }

    public async Task<bool> IsSafeToOffloadAsync(AttachmentTable table, Guid id, CancellationToken ct)
    {
        if (table != AttachmentTable.ActivityMimeAttachment)
        {
            return true;
        }

        var attachment = await _service.RetrieveAsync(table.LogicalName, id, new ColumnSet("objectid", "objecttypecode"), ct);
        var parent = attachment.GetAttributeValue<EntityReference>("objectid");
        if (parent is null || !string.Equals(parent.LogicalName, "email", StringComparison.OrdinalIgnoreCase))
        {
            // Template attachments (objecttypecode = template) are copied into every new email: keep them.
            return false;
        }

        var email = await _service.RetrieveAsync("email", parent.Id, new ColumnSet("statecode"), ct);
        var state = email.GetAttributeValue<OptionSetValue>("statecode")?.Value;
        return state == 1; // 1 = Completed (sent or received). 0 = Open (draft), 2 = Canceled.
    }

    public async Task<HashSet<Guid>> FilterExistingAsync(AttachmentTable table, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var found = new HashSet<Guid>();
        foreach (var chunk in ids.Chunk(200))
        {
            var query = new QueryExpression(table.LogicalName) { ColumnSet = new ColumnSet(table.PrimaryIdColumn) };
            query.Criteria.AddCondition(table.PrimaryIdColumn, ConditionOperator.In, chunk.Cast<object>().ToArray());
            var result = await _service.RetrieveMultipleAsync(query, ct);
            foreach (var row in result.Entities)
            {
                found.Add(row.Id);
            }
        }

        return found;
    }

    public async IAsyncEnumerable<(Guid Id, long Size)> FindRecordsWithBodyAsync(
        AttachmentTable table,
        long minSize,
        DateTime? createdBefore,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Keyset paging on the primary id: records drop out of the filter as they are moved
        // (filesize becomes 0), which would make paging-cookie paging skip rows.
        Guid? lastId = null;
        while (!ct.IsCancellationRequested)
        {
            var query = new QueryExpression(table.LogicalName)
            {
                ColumnSet = new ColumnSet(table.PrimaryIdColumn, table.FileSizeColumn),
                TopCount = PageSize,
            };
            query.AddOrder(table.PrimaryIdColumn, OrderType.Ascending);
            query.Criteria.AddCondition(table.FileSizeColumn, ConditionOperator.GreaterThan, (int)Math.Max(minSize, 0));
            if (table == AttachmentTable.Annotation)
            {
                query.Criteria.AddCondition("isdocument", ConditionOperator.Equal, true);
            }

            if (createdBefore is DateTime before)
            {
                query.Criteria.AddCondition("createdon", ConditionOperator.LessThan, before);
            }

            if (lastId is Guid last)
            {
                query.Criteria.AddCondition(table.PrimaryIdColumn, ConditionOperator.GreaterThan, last);
            }

            var page = await _service.RetrieveMultipleAsync(query, ct);
            if (page.Entities.Count == 0)
            {
                yield break;
            }

            foreach (var row in page.Entities)
            {
                lastId = row.Id;
                yield return (row.Id, row.GetAttributeValue<int?>(table.FileSizeColumn) ?? 0);
            }

            if (page.Entities.Count < PageSize)
            {
                yield break;
            }
        }
    }

    internal static string Normalize(Guid id) => id.ToString("D").ToLowerInvariant();

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static AttachmentReference Map(Entity row) => new()
    {
        ReferenceId = row.Id,
        ObjectType = row.GetAttributeValue<string>(ReferenceTable.ObjectType),
        ObjectId = Guid.Parse(row.GetAttributeValue<string>(ReferenceTable.ObjectId)),
        FileName = row.GetAttributeValue<string>(ReferenceTable.Name) ?? string.Empty,
        StorageAlias = row.GetAttributeValue<string>(ReferenceTable.StorageAlias),
        BlobPath = row.GetAttributeValue<string>(ReferenceTable.BlobPath),
        OriginalBlobPath = row.GetAttributeValue<string>(ReferenceTable.OriginalBlobPath),
        MimeType = row.GetAttributeValue<string>(ReferenceTable.MimeType) ?? "application/octet-stream",
        StoredMimeType = row.GetAttributeValue<string>(ReferenceTable.StoredMimeType)
            ?? row.GetAttributeValue<string>(ReferenceTable.MimeType) ?? "application/octet-stream",
        OriginalSize = row.GetAttributeValue<int?>(ReferenceTable.OriginalSize) ?? 0,
        StoredSize = row.GetAttributeValue<int?>(ReferenceTable.StoredSize) ?? 0,
        Compressed = row.GetAttributeValue<bool?>(ReferenceTable.Compressed) ?? false,
        Sha256 = row.GetAttributeValue<string>(ReferenceTable.Sha256),
        OwnerOrganizationId = Guid.TryParse(row.GetAttributeValue<string>(ReferenceTable.OwnerOrganizationId), out var org) ? org : Guid.Empty,
    };
}
