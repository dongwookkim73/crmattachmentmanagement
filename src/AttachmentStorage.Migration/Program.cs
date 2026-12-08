using AttachmentStorage.Core;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Services;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// ams-migrate: bulk jobs that are too long for a Function call.
// Authentication: DefaultAzureCredential (az login locally, managed identity on a VM / container job).
//
//   ams-migrate migrate  --env prod [--tables annotation,activitymimeattachment] [--parallel 8] [--max 1000] [--created-before 2026-01-01] [--dry-run]
//   ams-migrate relink   --env uat  [--alias primary] [--prefix annotation/2025/] [--id-map ids.csv] [--clear-copied-bodies] [--dry-run]
//   ams-migrate restore  --env prod --table annotation --id <guid>
//   ams-migrate purge-deleted --alias primary --before 2026-11-01 [--dry-run]

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    PrintHelp();
    return 1;
}

var command = args[0];
var options = ParseOptions(args.Skip(1).ToArray());

var builder = Host.CreateApplicationBuilder(args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray());
builder.Services.AddAttachmentStorage(builder.Configuration);
using var host = builder.Build();
var services = host.Services;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("Stopping after the files in progress... (safe to run again later)");
    cts.Cancel();
};

try
{
    switch (command)
    {
        case "migrate":
        {
            var report = await services.GetRequiredService<BulkMigrationService>().RunAsync(
                Required(options, "env"),
                new BulkMigrationOptions
                {
                    Tables = options.TryGetValue("tables", out var t) ? t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : new[] { "annotation", "activitymimeattachment" },
                    MaxParallelism = int.Parse(options.GetValueOrDefault("parallel", "8")),
                    MaxRecords = int.Parse(options.GetValueOrDefault("max", "0")),
                    CreatedBefore = options.TryGetValue("created-before", out var cb) ? DateTime.Parse(cb).ToUniversalTime() : null,
                    DryRun = options.ContainsKey("dry-run"),
                },
                cts.Token);
            Console.WriteLine(report);
            return report.Failed == 0 ? 0 : 2;
        }

        case "relink":
        {
            var report = await services.GetRequiredService<RelinkService>().RelinkAsync(
                Required(options, "env"),
                new RelinkOptions
                {
                    Alias = options.GetValueOrDefault("alias"),
                    Prefix = options.GetValueOrDefault("prefix"),
                    IdMap = options.TryGetValue("id-map", out var map) ? RelinkService.ReadIdMap(map) : new Dictionary<Guid, Guid>(),
                    ClearCopiedBodies = options.ContainsKey("clear-copied-bodies"),
                    DryRun = options.ContainsKey("dry-run"),
                },
                cts.Token);
            Console.WriteLine(report);
            return 0;
        }

        case "restore":
        {
            // Puts the file back into Dataverse (the original if it was kept, otherwise the stored copy)
            // and removes the reference. Use it to roll back single records.
            var env = Required(options, "env");
            var table = AttachmentTable.FromLogicalName(Required(options, "table"));
            var id = Guid.Parse(Required(options, "id"));
            var gateway = services.GetRequiredService<IDataverseGatewayFactory>().Get(env);
            var blobs = services.GetRequiredService<IBlobStore>();
            var reference = await gateway.GetReferenceAsync(id, cts.Token) ?? throw new InvalidOperationException("No reference row for this record.");
            var location = string.IsNullOrEmpty(reference.OriginalBlobPath)
                ? new BlobLocation(reference.StorageAlias, BlobKind.Stored, reference.BlobPath)
                : new BlobLocation(reference.StorageAlias, BlobKind.Original, reference.OriginalBlobPath);
            var bytes = await blobs.DownloadAsync(location, cts.Token);
            await gateway.RestoreBodyAsync(table, id, bytes, cts.Token);
            await gateway.DeleteReferenceAsync(id, cts.Token);
            Console.WriteLine($"Restored {bytes.Length:N0} bytes to {table.LogicalName} {id}. Blob kept at {location.Path}.");
            return 0;
        }

        case "purge-deleted":
        {
            var count = await services.GetRequiredService<AttachmentDeletionService>().PurgeTaggedAsync(
                Required(options, "alias"),
                DateOnly.Parse(Required(options, "before")),
                options.ContainsKey("dry-run"),
                cts.Token);
            Console.WriteLine($"{(options.ContainsKey("dry-run") ? "Would delete" : "Deleted")} {count} blob(s).");
            return 0;
        }

        default:
            PrintHelp();
            return 1;
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("Cancelled.");
    return 3;
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        var key = args[i][2..];
        var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
        result[key] = hasValue ? args[++i] : "true";
    }

    return result;
}

static string Required(Dictionary<string, string> options, string key) =>
    options.TryGetValue(key, out var value) ? value : throw new ArgumentException($"--{key} is required");

static void PrintHelp() => Console.WriteLine("""
    ams-migrate <command> [options]

      migrate        Move files already stored in Dataverse to blob storage.
                     --env <name> [--tables annotation,activitymimeattachment] [--parallel 8]
                     [--max N] [--created-before yyyy-MM-dd] [--dry-run]

      relink         Point records in another environment at blobs that already exist.
                     --env <target> [--alias primary] [--prefix path/] [--id-map old_new.csv]
                     [--clear-copied-bodies] [--dry-run]

      restore        Put one file back into Dataverse and remove its reference.
                     --env <name> --table annotation|activitymimeattachment --id <guid>

      purge-deleted  Delete blobs tagged as deleted (DeletePolicy = TagAsDeleted).
                     --alias <alias> --before yyyy-MM-dd [--dry-run]

    Settings come from appsettings.json and AttachmentStorage__* environment variables.
    """);
