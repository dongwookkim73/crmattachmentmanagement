using System.Globalization;
using System.Text;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Core.Services;

public sealed record RelinkOptions
{
    /// <summary>Storage alias to scan. Defaults to the target environment's StorageAlias.</summary>
    public string? Alias { get; init; }

    /// <summary>Only blobs under this prefix, for example "annotation/2024/".</summary>
    public string? Prefix { get; init; }

    /// <summary>
    /// Old record id -> new record id, for migrations that did not keep record ids.
    /// Empty when the migration kept ids (Configuration Migration Tool, Data Export / Import with ids, environment copy).
    /// </summary>
    public IReadOnlyDictionary<Guid, Guid> IdMap { get; init; } = new Dictionary<Guid, Guid>();

    /// <summary>Clear the body in the target too, if the migration copied the file into it.</summary>
    public bool ClearCopiedBodies { get; init; }

    public bool DryRun { get; init; }
}

public sealed record RelinkReport(int Scanned, int Linked, int AlreadyLinked, int RecordMissing, int BodiesCleared, int Skipped);

/// <summary>
/// Makes records in another environment point at blobs that already exist, without copying files.
///
/// Typical cases:
///  1. Records and ams_attachmentreference rows were migrated together: nothing to relink, only configure the
///     target environment with the same storage alias (run "verify" to confirm).
///  2. Records were migrated with their ids, reference rows were not: relink scans the container and creates
///     the reference rows from the blob metadata.
///  3. Records got new ids: pass an id map (old,new) and relink writes reference rows for the new ids.
/// The blob stays owned by the environment that uploaded it, so a delete in the new environment never removes
/// a file the source environment still uses (see DeletePolicy.DeleteIfOwner).
/// </summary>
public sealed class RelinkService
{
    private const int BatchSize = 200;
    private readonly EnvironmentRegistry _registry;
    private readonly IDataverseGatewayFactory _gateways;
    private readonly IBlobStore _blobs;
    private readonly ILogger<RelinkService> _logger;

    public RelinkService(EnvironmentRegistry registry, IDataverseGatewayFactory gateways, IBlobStore blobs, ILogger<RelinkService> logger)
    {
        _registry = registry;
        _gateways = gateways;
        _blobs = blobs;
        _logger = logger;
    }

    public async Task<RelinkReport> RelinkAsync(string targetEnvironment, RelinkOptions options, CancellationToken ct)
    {
        var (_, env) = _registry.GetByName(targetEnvironment);
        var alias = options.Alias ?? env.StorageAlias;
        if (!_registry.CanRead(env, alias))
        {
            throw new InvalidOperationException(
                $"Environment '{targetEnvironment}' cannot read alias '{alias}'. Set StorageAlias or ReadableStorageAliases first.");
        }

        var gateway = _gateways.Get(targetEnvironment);
        int scanned = 0, linked = 0, already = 0, missing = 0, cleared = 0, skipped = 0;

        var batch = new List<BlobItemInfo>(BatchSize);
        async Task FlushAsync()
        {
            foreach (var group in batch.GroupBy(b => b.Metadata.Get(BlobMetadata.ObjectType) ?? string.Empty))
            {
                if (!AttachmentTable.IsSupported(group.Key))
                {
                    skipped += group.Count();
                    continue;
                }

                var table = AttachmentTable.FromLogicalName(group.Key);
                var candidates = group
                    .Select(b => (Blob: b, SourceId: ParseGuid(b.Metadata.Get(BlobMetadata.ObjectId))))
                    .Where(x => x.SourceId != Guid.Empty)
                    .Select(x => (x.Blob, TargetId: options.IdMap.TryGetValue(x.SourceId, out var mapped) ? mapped : x.SourceId))
                    .ToList();
                skipped += group.Count() - candidates.Count;

                var existing = await gateway.FilterExistingAsync(table, candidates.Select(c => c.TargetId).ToList(), ct);
                foreach (var (blob, targetId) in candidates.Select(c => (c.Blob, c.TargetId)))
                {
                    if (!existing.Contains(targetId))
                    {
                        missing++;
                        continue;
                    }

                    if (await gateway.GetReferenceAsync(targetId, ct) is not null)
                    {
                        already++;
                        continue;
                    }

                    if (!options.DryRun)
                    {
                        await gateway.UpsertReferenceAsync(FromBlob(blob, alias, table, targetId), ct);
                        if (options.ClearCopiedBodies && await gateway.GetAttachmentAsync(table, targetId, ct) is not null)
                        {
                            await gateway.ClearBodyAsync(table, targetId, ct);
                            cleared++;
                        }
                    }

                    linked++;
                }
            }

            batch.Clear();
        }

        await foreach (var blob in _blobs.ListAsync(alias, BlobKind.Stored, options.Prefix, ct))
        {
            scanned++;
            batch.Add(blob);
            if (batch.Count >= BatchSize)
            {
                await FlushAsync();
                _logger.LogInformation("Relink progress: scanned {Scanned}, linked {Linked}.", scanned, linked);
            }
        }

        if (batch.Count > 0)
        {
            await FlushAsync();
        }

        return new RelinkReport(scanned, linked, already, missing, cleared, skipped);
    }

    internal static AttachmentReference FromBlob(BlobItemInfo blob, string alias, AttachmentTable table, Guid targetId)
    {
        var md = blob.Metadata;
        var fileName = Decode(md.Get(BlobMetadata.FileNameBase64)) ?? Path.GetFileName(blob.Path);
        var originalPath = Decode(md.Get(BlobMetadata.OriginalPath));
        var owner = ParseGuid(md.Get(BlobMetadata.OwnerOrganization)
            ?? blob.Tags.Get(BlobTags.OwnerOrganization));
        var mimeType = md.Get(BlobMetadata.MimeType) ?? "application/octet-stream";
        var compressed = string.Equals(md.Get(BlobMetadata.Compressed), "true", StringComparison.OrdinalIgnoreCase);

        return new AttachmentReference
        {
            ObjectType = table.LogicalName,
            ObjectId = targetId,
            FileName = fileName,
            StorageAlias = alias,
            BlobPath = blob.Path,
            OriginalBlobPath = originalPath,
            MimeType = mimeType,
            // GUESS: when compressed, the stored type is JPEG/WebP/PNG matching the original unless the
            // PNG->JPEG option was on. The blob's own Content-Type would be exact; good enough for a v1.
            StoredMimeType = mimeType,
            OriginalSize = long.TryParse(md.Get(BlobMetadata.OriginalSize), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : 0,
            StoredSize = 0,
            Compressed = compressed,
            Sha256 = md.Get(BlobMetadata.Sha256),
            OwnerOrganizationId = owner,
        };
    }

    private static Guid ParseGuid(string? value) => Guid.TryParse(value, out var g) ? g : Guid.Empty;

    private static string? Decode(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Reads a CSV of "oldId,newId" lines (header optional).</summary>
    public static Dictionary<Guid, Guid> ReadIdMap(string path)
    {
        var map = new Dictionary<Guid, Guid>();
        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split(',', ';', '\t');
            if (parts.Length >= 2 && Guid.TryParse(parts[0].Trim(), out var oldId) && Guid.TryParse(parts[1].Trim(), out var newId))
            {
                map[oldId] = newId;
            }
        }

        return map;
    }
}
