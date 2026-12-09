using System.Text.Json;
using AttachmentStorage.Core.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Functions.Functions;

/// <summary>Works through queued Dataverse events. Failures are retried 5 times, then go to the poison queue.</summary>
public sealed class ProcessAttachmentFunction
{
    private readonly AttachmentOffloader _offloader;
    private readonly AttachmentDeletionService _deletion;
    private readonly ILogger<ProcessAttachmentFunction> _logger;

    public ProcessAttachmentFunction(AttachmentOffloader offloader, AttachmentDeletionService deletion, ILogger<ProcessAttachmentFunction> logger)
    {
        _offloader = offloader;
        _deletion = deletion;
        _logger = logger;
    }

    [Function("ProcessAttachment")]
    public async Task Run([QueueTrigger(Queues.AttachmentEvents)] string message, CancellationToken ct)
    {
        var evt = JsonSerializer.Deserialize<AttachmentEvent>(message)
            ?? throw new InvalidOperationException("Empty queue message.");

        if (evt.Message.Equals("Delete", StringComparison.OrdinalIgnoreCase))
        {
            var affected = await _deletion.HandleDeletedAsync(evt.Environment, evt.RecordId, ct);
            _logger.LogInformation("Delete of {Table} {Id} in {Env}: {Count} blob(s) handled.", evt.Table, evt.RecordId, evt.Environment, affected);
            return;
        }

        var result = await _offloader.OffloadAsync(evt.Environment, evt.Table, evt.RecordId, ct);
        _logger.LogInformation("Create of {Table} {Id} in {Env}: {Status} {Note}", evt.Table, evt.RecordId, evt.Environment, result.Status, result.Note);
    }
}
