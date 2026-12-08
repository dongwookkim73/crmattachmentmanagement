using System.Security.Cryptography;
using System.Text;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Imaging;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Core.Services;

public enum OffloadStatus
{
    Offloaded,
    OffloadedBodyNotCleared,
    AlreadyOffloaded,
    NoBody,
    TooSmall,
    NotSafeYet,
    Disabled,
}

public sealed record OffloadResult(OffloadStatus Status, long OriginalSize = 0, long StoredSize = 0, string? Note = null);

/// <summary>
/// Moves one attachment to blob storage: read body, compress images, upload, write the reference row,
/// then clear the body in Dataverse. Every step is safe to repeat, so queue retries are harmless.
/// </summary>
public sealed class AttachmentOffloader
{
    private readonly EnvironmentRegistry _registry;
    private readonly IDataverseGatewayFactory _gateways;
    private readonly IBlobStore _blobs;
    private readonly IImageCompressor _compressor;
    private readonly ILogger<AttachmentOffloader> _logger;
    private readonly TimeProvider _time;

    public AttachmentOffloader(
        EnvironmentRegistry registry,
        IDataverseGatewayFactory gateways,
        IBlobStore blobs,
        IImageCompressor compressor,
        ILogger<AttachmentOffloader> logger,
        TimeProvider? time = null)
    {
        _registry = registry;
        _gateways = gateways;
        _blobs = blobs;
        _compressor = compressor;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<OffloadResult> OffloadAsync(string environmentName, string tableLogicalName, Guid recordId, CancellationToken ct)
    {
        var (_, env) = _registry.GetByName(environmentName);
        if (!env.OffloadEnabled || !env.Tables.Contains(tableLogicalName, StringComparer.OrdinalIgnoreCase))
        {
            return new OffloadResult(OffloadStatus.Disabled);
        }

        var table = AttachmentTable.FromLogicalName(tableLogicalName);
        var gateway = _gateways.Get(environmentName);

        var existing = await gateway.GetReferenceAsync(recordId, ct);
        if (existing is not null)
        {
            // A previous run uploaded the file but may have failed before clearing the body.
            var leftover = await gateway.GetAttachmentAsync(table, recordId, ct);
            if (leftover is not null && await TryClearAsync(gateway, table, recordId, ct))
            {
                return new OffloadResult(OffloadStatus.Offloaded, existing.OriginalSize, existing.StoredSize, "cleared body left by an earlier run");
            }

            return new OffloadResult(OffloadStatus.AlreadyOffloaded);
        }

        if (!await gateway.IsSafeToOffloadAsync(table, recordId, ct))
        {
            return new OffloadResult(OffloadStatus.NotSafeYet, Note: "email is not completed, or attachment belongs to a template");
        }

        var content = await gateway.GetAttachmentAsync(table, recordId, ct);
        if (content is null)
        {
            return new OffloadResult(OffloadStatus.NoBody);
        }

        if (content.Bytes.LongLength < env.MinFileSizeBytes)
        {
            return new OffloadResult(OffloadStatus.TooSmall, content.Bytes.LongLength);
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(content.Bytes)).ToLowerInvariant();
        var compression = _compressor.Compress(content.Bytes, content.MimeType, content.FileName);
        var path = BlobPathBuilder.Build(table.LogicalName, recordId, content.FileName, _time.GetUtcNow());
        var alias = env.StorageAlias;
        var options = _registry.Options.Compression;

        string? originalPath = null;
        if (compression.Compressed && options.KeepOriginal)
        {
            originalPath = path;
            await _blobs.UploadAsync(
                new BlobUpload(
                    alias,
                    BlobKind.Original,
                    originalPath,
                    content.Bytes,
                    content.MimeType,
                    BuildMetadata(content, sha256, compressed: false, originalPath: null, env.OrganizationId),
                    BuildTags(table, recordId, env.OrganizationId),
                    options.OriginalAccessTier),
                ct);
        }

        await _blobs.UploadAsync(
            new BlobUpload(
                alias,
                BlobKind.Stored,
                path,
                compression.Content,
                compression.ContentType,
                BuildMetadata(content, sha256, compression.Compressed, originalPath, env.OrganizationId),
                BuildTags(table, recordId, env.OrganizationId)),
            ct);

        var reference = new AttachmentReference
        {
            ObjectType = table.LogicalName,
            ObjectId = recordId,
            FileName = content.FileName,
            StorageAlias = alias,
            BlobPath = path,
            OriginalBlobPath = originalPath,
            MimeType = content.MimeType,
            StoredMimeType = compression.ContentType,
            OriginalSize = content.Bytes.LongLength,
            StoredSize = compression.Content.LongLength,
            Compressed = compression.Compressed,
            Sha256 = sha256,
            OwnerOrganizationId = env.OrganizationId,
        };
        await gateway.UpsertReferenceAsync(reference, ct);

        var cleared = await TryClearAsync(gateway, table, recordId, ct);
        _logger.LogInformation(
            "Moved {Table} {Id} ({Original} -> {Stored} bytes, compressed={Compressed}) to {Alias}/{Path}. {Note}",
            table.LogicalName, recordId, reference.OriginalSize, reference.StoredSize, reference.Compressed, alias, path, compression.Note);

        return new OffloadResult(
            cleared ? OffloadStatus.Offloaded : OffloadStatus.OffloadedBodyNotCleared,
            reference.OriginalSize,
            reference.StoredSize,
            compression.Note);
    }

    private async Task<bool> TryClearAsync(IDataverseGateway gateway, AttachmentTable table, Guid id, CancellationToken ct)
    {
        try
        {
            await gateway.ClearBodyAsync(table, id, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file is safe in blob storage and referenced; the body just stays in Dataverse for now.
            _logger.LogWarning(ex, "Could not clear the body of {Table} {Id}; it stays in Dataverse.", table.LogicalName, id);
            return false;
        }
    }

    internal static Dictionary<string, string> BuildTags(AttachmentTable table, Guid id, Guid ownerOrg) => new()
    {
        [BlobTags.ObjectId] = id.ToString("D"),
        [BlobTags.ObjectType] = table.LogicalName,
        [BlobTags.OwnerOrganization] = ownerOrg.ToString("D"),
    };

    internal static Dictionary<string, string> BuildMetadata(AttachmentContent content, string sha256, bool compressed, string? originalPath, Guid ownerOrg)
    {
        var metadata = new Dictionary<string, string>
        {
            [BlobMetadata.ObjectId] = content.Id.ToString("D"),
            [BlobMetadata.ObjectType] = content.Table.LogicalName,
            [BlobMetadata.FileNameBase64] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content.FileName)),
            [BlobMetadata.MimeType] = content.MimeType,
            [BlobMetadata.OriginalSize] = content.Bytes.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [BlobMetadata.Sha256] = sha256,
            [BlobMetadata.Compressed] = compressed ? "true" : "false",
            [BlobMetadata.OwnerOrganization] = ownerOrg.ToString("D"),
        };
        if (originalPath is not null)
        {
            metadata[BlobMetadata.OriginalPath] = Convert.ToBase64String(Encoding.UTF8.GetBytes(originalPath));
        }

        return metadata;
    }
}
