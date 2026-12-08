using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Core.Services;

/// <summary>
/// Runs after a note or email attachment is deleted in Dataverse.
/// Several environments can point at the same blobs (for example a sandbox copied from production),
/// so by default a blob is only deleted by the environment that uploaded it (ams_ownerorg tag).
/// </summary>
public sealed class AttachmentDeletionService
{
    private readonly EnvironmentRegistry _registry;
    private readonly IDataverseGatewayFactory _gateways;
    private readonly IBlobStore _blobs;
    private readonly ILogger<AttachmentDeletionService> _logger;
    private readonly TimeProvider _time;

    public AttachmentDeletionService(
        EnvironmentRegistry registry,
        IDataverseGatewayFactory gateways,
        IBlobStore blobs,
        ILogger<AttachmentDeletionService> logger,
        TimeProvider? time = null)
    {
        _registry = registry;
        _gateways = gateways;
        _blobs = blobs;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<int> HandleDeletedAsync(string environmentName, Guid recordId, CancellationToken ct)
    {
        var (_, env) = _registry.GetByName(environmentName);
        var gateway = _gateways.Get(environmentName);
        var reference = await gateway.GetReferenceAsync(recordId, ct);
        if (reference is null)
        {
            return 0;
        }

        var affected = 0;
        var locations = new List<BlobLocation> { new(reference.StorageAlias, BlobKind.Stored, reference.BlobPath) };
        if (!string.IsNullOrEmpty(reference.OriginalBlobPath))
        {
            locations.Add(new BlobLocation(reference.StorageAlias, BlobKind.Original, reference.OriginalBlobPath));
        }

        foreach (var location in locations)
        {
            if (await ApplyPolicyAsync(env, location, ct))
            {
                affected++;
            }
        }

        await gateway.DeleteReferenceAsync(recordId, ct);
        return affected;
    }

    private async Task<bool> ApplyPolicyAsync(EnvironmentOptions env, BlobLocation location, CancellationToken ct)
    {
        if (env.DeletePolicy == DeletePolicy.Retain)
        {
            return false;
        }

        var tags = await _blobs.GetTagsAsync(location, ct);
        if (tags is null)
        {
            return false;
        }

        var isOwner = tags.TryGetValue(BlobTags.OwnerOrganization, out var owner)
            && Guid.TryParse(owner, out var ownerId)
            && ownerId == env.OrganizationId;
        if (!isOwner)
        {
            _logger.LogInformation("Kept {Path}: uploaded by another environment ({Owner}).", location.Path, owner);
            return false;
        }

        if (env.DeletePolicy == DeletePolicy.TagAsDeleted)
        {
            tags[BlobTags.Deleted] = "true";
            tags[BlobTags.DeletedBy] = env.OrganizationId.ToString("D");
            tags[BlobTags.DeletedOn] = _time.GetUtcNow().ToString("yyyy-MM-dd");
            await _blobs.SetTagsAsync(location, tags, ct);
            return true;
        }

        return await _blobs.DeleteAsync(location, ct);
    }

    /// <summary>Permanently deletes blobs tagged as deleted before the cut-off date.</summary>
    public async Task<int> PurgeTaggedAsync(string alias, DateOnly deletedBefore, bool dryRun, CancellationToken ct)
    {
        var count = 0;
        var query = $"\"{BlobTags.Deleted}\" = 'true' AND \"{BlobTags.DeletedOn}\" < '{deletedBefore:yyyy-MM-dd}'";
        foreach (var kind in new[] { BlobKind.Stored, BlobKind.Original })
        {
            await foreach (var path in _blobs.FindByTagQueryAsync(alias, kind, query, ct))
            {
                count++;
                if (!dryRun)
                {
                    await _blobs.DeleteAsync(new BlobLocation(alias, kind, path), ct);
                }
            }
        }

        return count;
    }
}
