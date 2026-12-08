using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Functions.Functions;

/// <summary>
/// Nightly catch-up: moves anything the real-time path skipped (attachments of emails that were still drafts,
/// failures that went to the poison queue, records created while the webhook was off).
/// Default schedule 18:00 UTC = 03:00 KST. Change with the Sweep__Schedule setting.
/// </summary>
public sealed class SweepFunction
{
    private readonly EnvironmentRegistry _registry;
    private readonly BulkMigrationService _bulk;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SweepFunction> _logger;

    public SweepFunction(EnvironmentRegistry registry, BulkMigrationService bulk, IConfiguration configuration, ILogger<SweepFunction> logger)
    {
        _registry = registry;
        _bulk = bulk;
        _configuration = configuration;
        _logger = logger;
    }

    [Function("NightlySweep")]
    public async Task Run([TimerTrigger("%Sweep__Schedule%")] TimerInfo timer, CancellationToken ct)
    {
        var max = _configuration.GetValue("Sweep:MaxRecordsPerRun", 5000);
        foreach (var (name, env) in _registry.Options.Environments)
        {
            if (!env.OffloadEnabled)
            {
                continue;
            }

            var report = await _bulk.RunAsync(name, new BulkMigrationOptions { MaxRecords = max, MaxParallelism = 4 }, ct);
            _logger.LogInformation("Sweep {Env}: {Report}", name, report);
        }
    }
}
