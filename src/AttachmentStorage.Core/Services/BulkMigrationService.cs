using System.Collections.Concurrent;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Core.Services;

public sealed record BulkMigrationOptions
{
    public IReadOnlyList<string> Tables { get; init; } = new[] { "annotation", "activitymimeattachment" };

    /// <summary>Parallel workers. Dataverse service protection limits apply per application user (GUESS: 8 is safe).</summary>
    public int MaxParallelism { get; init; } = 8;

    /// <summary>Stop after this many records (0 = no limit). Handy for a nightly window or a first test.</summary>
    public int MaxRecords { get; init; }

    public DateTime? CreatedBefore { get; init; }

    /// <summary>Only count records and bytes; change nothing.</summary>
    public bool DryRun { get; init; }
}

public sealed class BulkMigrationReport
{
    private long _bytesBefore;
    private long _bytesAfter;

    public ConcurrentDictionary<OffloadStatus, int> ByStatus { get; } = new();

    public int Failed;
    public int Total;

    public long BytesBefore => Interlocked.Read(ref _bytesBefore);

    public long BytesAfter => Interlocked.Read(ref _bytesAfter);

    internal void Add(OffloadResult result)
    {
        ByStatus.AddOrUpdate(result.Status, 1, (_, n) => n + 1);
        Interlocked.Add(ref _bytesBefore, result.OriginalSize);
        Interlocked.Add(ref _bytesAfter, result.StoredSize);
    }

    public override string ToString() =>
        $"total={Total} failed={Failed} " + string.Join(' ', ByStatus.Select(kv => $"{kv.Key}={kv.Value}"))
        + $" bytes={BytesBefore:N0}->{BytesAfter:N0}";
}

/// <summary>
/// Moves files that are already in Dataverse (the "Move to Blob" bulk action of the old add-on, without the
/// 140-per-click limit). Safe to stop and restart: moved records drop out of the query.
/// </summary>
public sealed class BulkMigrationService
{
    private readonly EnvironmentRegistry _registry;
    private readonly IDataverseGatewayFactory _gateways;
    private readonly AttachmentOffloader _offloader;
    private readonly ILogger<BulkMigrationService> _logger;

    public BulkMigrationService(EnvironmentRegistry registry, IDataverseGatewayFactory gateways, AttachmentOffloader offloader, ILogger<BulkMigrationService> logger)
    {
        _registry = registry;
        _gateways = gateways;
        _offloader = offloader;
        _logger = logger;
    }

    public async Task<BulkMigrationReport> RunAsync(string environmentName, BulkMigrationOptions options, CancellationToken ct)
    {
        var (_, env) = _registry.GetByName(environmentName);
        var gateway = _gateways.Get(environmentName);
        var report = new BulkMigrationReport();
        var started = DateTime.UtcNow;

        foreach (var tableName in options.Tables.Where(t => env.Tables.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            var table = AttachmentTable.FromLogicalName(tableName);
            var records = gateway.FindRecordsWithBodyAsync(table, env.MinFileSizeBytes, options.CreatedBefore, ct);

            if (options.DryRun)
            {
                await foreach (var (_, size) in records.WithCancellation(ct))
                {
                    if (options.MaxRecords > 0 && report.Total >= options.MaxRecords)
                    {
                        break;
                    }

                    report.Total++;
                    report.Add(new OffloadResult(OffloadStatus.NoBody, size));
                }

                continue;
            }

            using var limitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = limitCts.Token };
            try
            {
                await Parallel.ForEachAsync(records, parallel, async (record, token) =>
                {
                    var n = Interlocked.Increment(ref report.Total);
                    if (options.MaxRecords > 0 && n > options.MaxRecords)
                    {
                        Interlocked.Decrement(ref report.Total);
                        limitCts.Cancel();
                        return;
                    }

                    try
                    {
                        report.Add(await _offloader.OffloadAsync(environmentName, table.LogicalName, record.Id, token));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref report.Failed);
                        _logger.LogError(ex, "Failed to move {Table} {Id}.", table.LogicalName, record.Id);
                    }

                    if (n % 100 == 0)
                    {
                        var rate = n / Math.Max(1, (DateTime.UtcNow - started).TotalSeconds);
                        _logger.LogInformation("Progress {Report} ({Rate:F1} files/s)", report, rate);
                    }
                });
            }
            catch (OperationCanceledException) when (limitCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                _logger.LogInformation("Reached MaxRecords={Max}.", options.MaxRecords);
                break;
            }
        }

        _logger.LogInformation("Finished: {Report}", report);
        return report;
    }
}
