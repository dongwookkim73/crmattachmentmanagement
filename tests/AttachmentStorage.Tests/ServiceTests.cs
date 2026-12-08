using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Imaging;
using AttachmentStorage.Core.Services;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace AttachmentStorage.Tests;

public class ServiceTests
{
    private readonly FakeGatewayFactory _gateways = new();
    private readonly FakeBlobStore _blobs = new();

    private (AttachmentOffloader Offloader, EnvironmentRegistry Registry) CreateOffloader(Action<AttachmentStorageOptions>? configure = null)
    {
        var registry = TestConfig.Registry(configure);
        var offloader = new AttachmentOffloader(registry, _gateways, _blobs, new ImageCompressor(registry.Options.Compression), NullLogger<AttachmentOffloader>.Instance);
        return (offloader, registry);
    }

    private Guid AddNote(string gateway, string fileName, byte[] bytes, string mime = "application/pdf")
    {
        var id = Guid.NewGuid();
        _gateways.Gateways[gateway].Records[id] = new AttachmentContent(AttachmentTable.Annotation, id, fileName, mime, bytes);
        return id;
    }

    private static byte[] BigPhoto()
    {
        var random = new Random(7);
        using var bitmap = new SKBitmap(2400, 1800);
        for (var y = 0; y < 1800; y++)
        {
            for (var x = 0; x < 2400; x++)
            {
                var n = random.Next(-40, 40);
                bitmap.SetPixel(x, y, new SKColor((byte)Math.Clamp(x / 10 + n, 0, 255), (byte)Math.Clamp(y / 8 + n, 0, 255), (byte)Math.Clamp(120 + n, 0, 255)));
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 100).ToArray();
    }

    [Fact]
    public async Task Offload_uploads_writes_reference_and_clears_body()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "견적서.pdf", new byte[] { 1, 2, 3 });

        var result = await offloader.OffloadAsync("prod", "annotation", id, default);

        Assert.Equal(OffloadStatus.Offloaded, result.Status);
        var reference = _gateways.Gateways["prod"].References[id];
        Assert.Equal("primary", reference.StorageAlias);
        Assert.Equal(TestConfig.ProdOrg, reference.OwnerOrganizationId);
        Assert.Contains(id.ToString("D"), reference.BlobPath);
        Assert.DoesNotContain(TestConfig.ProdOrg.ToString("D"), reference.BlobPath); // path is environment-neutral
        var blob = _blobs.Items[("primary", BlobKind.Stored, reference.BlobPath)];
        Assert.Equal(TestConfig.ProdOrg.ToString("D"), blob.Tags[BlobTags.OwnerOrganization]);
        Assert.Contains(id, _gateways.Gateways["prod"].Cleared);
    }

    [Fact]
    public async Task Offload_is_idempotent()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        await offloader.OffloadAsync("prod", "annotation", id, default);

        var second = await offloader.OffloadAsync("prod", "annotation", id, default);

        Assert.Equal(OffloadStatus.AlreadyOffloaded, second.Status);
        Assert.Single(_blobs.Items);
    }

    [Fact]
    public async Task Body_stays_when_dataverse_refuses_the_update()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        _gateways.Gateways["prod"].FailClear = true;

        var result = await offloader.OffloadAsync("prod", "annotation", id, default);

        Assert.Equal(OffloadStatus.OffloadedBodyNotCleared, result.Status);
        Assert.True(_gateways.Gateways["prod"].References.ContainsKey(id));
    }

    [Fact]
    public async Task Draft_email_attachments_wait()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        _gateways.Gateways["prod"].Unsafe.Add(id);

        var result = await offloader.OffloadAsync("prod", "annotation", id, default);

        Assert.Equal(OffloadStatus.NotSafeYet, result.Status);
        Assert.Empty(_blobs.Items);
    }

    [Fact]
    public async Task Small_files_stay_when_minimum_is_set()
    {
        var (offloader, _) = CreateOffloader(o => o.Environments["prod"].MinFileSizeBytes = 100);
        var id = AddNote("prod", "a.pdf", new byte[10]);

        Assert.Equal(OffloadStatus.TooSmall, (await offloader.OffloadAsync("prod", "annotation", id, default)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_photo_is_compressed_and_original_kept_only_when_configured(bool keepOriginal)
    {
        var (offloader, _) = CreateOffloader(o => o.Compression.KeepOriginal = keepOriginal);
        var photo = BigPhoto();
        var id = AddNote("prod", "site.jpg", photo, "image/jpeg");

        var result = await offloader.OffloadAsync("prod", "annotation", id, default);

        var reference = _gateways.Gateways["prod"].References[id];
        Assert.True(reference.Compressed);
        Assert.True(result.StoredSize < result.OriginalSize * 0.3);
        Assert.Equal(keepOriginal, reference.OriginalBlobPath is not null);
        Assert.Equal(keepOriginal, _blobs.Items.ContainsKey(("primary", BlobKind.Original, reference.BlobPath)));
        if (keepOriginal)
        {
            var original = _blobs.Items[("primary", BlobKind.Original, reference.BlobPath)];
            Assert.Equal(photo.Length, original.Content.Length);
            Assert.Equal("Cold", original.Tier);
        }
    }

    private AttachmentDeletionService CreateDeletion(Action<AttachmentStorageOptions>? configure = null) =>
        new(TestConfig.Registry(configure), _gateways, _blobs, NullLogger<AttachmentDeletionService>.Instance);

    [Fact]
    public async Task Owner_environment_deletes_the_blob()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        await offloader.OffloadAsync("prod", "annotation", id, default);

        var affected = await CreateDeletion().HandleDeletedAsync("prod", id, default);

        Assert.Equal(1, affected);
        Assert.Empty(_blobs.Items);
        Assert.Empty(_gateways.Gateways["prod"].References);
    }

    [Fact]
    public async Task Other_environment_never_deletes_a_shared_blob()
    {
        // prod uploaded; uat got the same record and reference by migration.
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        await offloader.OffloadAsync("prod", "annotation", id, default);
        _gateways.Gateways["uat"].References[id] = _gateways.Gateways["prod"].References[id];

        var affected = await CreateDeletion().HandleDeletedAsync("uat", id, default);

        Assert.Equal(0, affected);
        Assert.Single(_blobs.Items);
        Assert.Empty(_gateways.Gateways["uat"].References);
        Assert.Single(_gateways.Gateways["prod"].References);
    }

    [Fact]
    public async Task Tag_as_deleted_then_purge()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "a.pdf", new byte[] { 1 });
        await offloader.OffloadAsync("prod", "annotation", id, default);
        var deletion = CreateDeletion(o => o.Environments["prod"].DeletePolicy = DeletePolicy.TagAsDeleted);

        await deletion.HandleDeletedAsync("prod", id, default);
        Assert.Equal("true", _blobs.Items.Values.Single().Tags[BlobTags.Deleted]);

        Assert.Equal(0, await deletion.PurgeTaggedAsync("primary", DateOnly.FromDateTime(DateTime.UtcNow), dryRun: false, default));
        Assert.Equal(1, await deletion.PurgeTaggedAsync("primary", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)), dryRun: false, default));
        Assert.Empty(_blobs.Items);
    }

    private RelinkService CreateRelink(Action<AttachmentStorageOptions>? configure = null) =>
        new(TestConfig.Registry(configure), _gateways, _blobs, NullLogger<RelinkService>.Instance);

    [Fact]
    public async Task Relink_creates_references_for_records_migrated_with_same_ids()
    {
        var (offloader, _) = CreateOffloader();
        var id = AddNote("prod", "도면 v2.pdf", new byte[] { 1, 2 });
        var notMigrated = AddNote("prod", "b.pdf", new byte[] { 3 });
        await offloader.OffloadAsync("prod", "annotation", id, default);
        await offloader.OffloadAsync("prod", "annotation", notMigrated, default);

        // The migration copied the note (with its id) to uat, but not the reference rows.
        var uat = _gateways.Gateways["uat"];
        uat.Records[id] = _gateways.Gateways["prod"].Records[id];
        uat.Cleared.Add(id);

        var report = await CreateRelink().RelinkAsync("uat", new RelinkOptions(), default);

        Assert.Equal(1, report.Linked);
        Assert.Equal(1, report.RecordMissing);
        var reference = uat.References[id];
        Assert.Equal("도면 v2.pdf", reference.FileName);
        Assert.Equal(TestConfig.ProdOrg, reference.OwnerOrganizationId); // still owned by prod
        Assert.Equal(_gateways.Gateways["prod"].References[id].BlobPath, reference.BlobPath);

        var again = await CreateRelink().RelinkAsync("uat", new RelinkOptions(), default);
        Assert.Equal(0, again.Linked);
        Assert.Equal(1, again.AlreadyLinked);
    }

    [Fact]
    public async Task Relink_uses_id_map_when_ids_changed()
    {
        var (offloader, _) = CreateOffloader();
        var oldId = AddNote("prod", "a.pdf", new byte[] { 1 });
        await offloader.OffloadAsync("prod", "annotation", oldId, default);
        var newId = Guid.NewGuid();
        _gateways.Gateways["uat"].Records[newId] = new AttachmentContent(AttachmentTable.Annotation, newId, "a.pdf", "application/pdf", new byte[] { 1 });

        var report = await CreateRelink().RelinkAsync("uat", new RelinkOptions { IdMap = new Dictionary<Guid, Guid> { [oldId] = newId }, ClearCopiedBodies = true }, default);

        Assert.Equal(1, report.Linked);
        Assert.Equal(1, report.BodiesCleared);
        Assert.True(_gateways.Gateways["uat"].References.ContainsKey(newId));
    }

    [Fact]
    public async Task Relink_refuses_alias_the_environment_may_not_read()
    {
        var relink = CreateRelink(o =>
        {
            o.StorageAccounts["archive"] = new StorageTargetOptions { BlobServiceUri = "https://y.blob.core.windows.net" };
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => relink.RelinkAsync("uat", new RelinkOptions { Alias = "archive" }, default));
    }

    [Fact]
    public async Task Download_checks_readable_alias()
    {
        var registry = TestConfig.Registry(o => o.StorageAccounts["old"] = new StorageTargetOptions { BlobServiceUri = "https://old.blob.core.windows.net" });
        var downloads = new DownloadService(registry, _gateways, _blobs);
        var id = Guid.NewGuid();
        _gateways.Gateways["uat"].References[id] = new AttachmentReference
        {
            ObjectType = "annotation", ObjectId = id, FileName = "a.pdf", StorageAlias = "old", BlobPath = "p",
            MimeType = "application/pdf", StoredMimeType = "application/pdf",
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => downloads.CreateTicketAsync("uat", id, false, default));

        registry.Options.Environments["uat"].ReadableStorageAliases.Add("old");
        var ticket = await downloads.CreateTicketAsync("uat", id, false, default);
        Assert.NotNull(ticket);
        Assert.Equal("a.pdf", ticket!.FileName);
    }

    [Fact]
    public async Task Bulk_migration_moves_everything_and_respects_max()
    {
        var (offloader, registry) = CreateOffloader();
        for (var i = 0; i < 10; i++)
        {
            AddNote("prod", $"f{i}.pdf", new byte[] { (byte)i, 1 });
        }

        var bulk = new BulkMigrationService(registry, _gateways, offloader, NullLogger<BulkMigrationService>.Instance);

        var dry = await bulk.RunAsync("prod", new BulkMigrationOptions { DryRun = true }, default);
        Assert.Equal(10, dry.Total);
        Assert.Empty(_blobs.Items);

        var first = await bulk.RunAsync("prod", new BulkMigrationOptions { MaxRecords = 4, MaxParallelism = 1 }, default);
        Assert.Equal(4, first.ByStatus[OffloadStatus.Offloaded]);

        var rest = await bulk.RunAsync("prod", new BulkMigrationOptions(), default);
        Assert.Equal(6, rest.ByStatus[OffloadStatus.Offloaded]);
        Assert.Equal(10, _blobs.Items.Count);
    }
}
