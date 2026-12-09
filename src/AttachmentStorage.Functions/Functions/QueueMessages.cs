namespace AttachmentStorage.Functions.Functions;

public static class Queues
{
    public const string AttachmentEvents = "attachment-events";
}

/// <summary>What the webhook puts on the queue: one Dataverse event for one record.</summary>
public sealed record AttachmentEvent(string Environment, string Message, string Table, Guid RecordId);
