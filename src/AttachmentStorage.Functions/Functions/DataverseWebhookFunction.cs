using System.Text.Json;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Functions.Functions;

/// <summary>
/// Endpoint for the Dataverse webhook (Service Endpoint, contract = Webhook, auth = WebhookKey with the
/// function key). Register asynchronous steps for Create and Delete on annotation and activitymimeattachment.
/// The handler only validates and queues; the real work happens in ProcessAttachmentFunction so that the
/// webhook answers well within Dataverse's timeout and failures are retried by the queue.
/// </summary>
public sealed class DataverseWebhookFunction
{
    private readonly EnvironmentRegistry _registry;
    private readonly ILogger<DataverseWebhookFunction> _logger;

    public DataverseWebhookFunction(EnvironmentRegistry registry, ILogger<DataverseWebhookFunction> logger)
    {
        _registry = registry;
        _logger = logger;
    }

    [Function("DataverseWebhook")]
    public async Task<WebhookOutput> Run(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "dataverse/webhook")] HttpRequest request)
    {
        RemoteContext? context;
        try
        {
            context = await JsonSerializer.DeserializeAsync<RemoteContext>(request.Body, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Webhook body is not a RemoteExecutionContext.");
            return new WebhookOutput { Result = new BadRequestObjectResult("Invalid payload") };
        }

        if (context is null || context.PrimaryEntityId == Guid.Empty || !AttachmentTable.IsSupported(context.PrimaryEntityName ?? string.Empty))
        {
            return new WebhookOutput { Result = new OkObjectResult("ignored") };
        }

        string environment;
        try
        {
            environment = _registry.GetByOrganizationId(context.OrganizationId).Name;
        }
        catch (UnknownEnvironmentException ex)
        {
            _logger.LogError(ex, "Webhook from an unconfigured organization.");
            return new WebhookOutput { Result = new BadRequestObjectResult("Unknown organization") };
        }

        var message = context.MessageName ?? string.Empty;
        if (!message.Equals("Create", StringComparison.OrdinalIgnoreCase) && !message.Equals("Delete", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookOutput { Result = new OkObjectResult("ignored") };
        }

        var evt = new AttachmentEvent(environment, message, context.PrimaryEntityName!.ToLowerInvariant(), context.PrimaryEntityId);
        return new WebhookOutput
        {
            Result = new AcceptedResult(),
            Message = JsonSerializer.Serialize(evt),
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The few fields we need from Dataverse's RemoteExecutionContext JSON.</summary>
    public sealed class RemoteContext
    {
        public string? MessageName { get; set; }
        public string? PrimaryEntityName { get; set; }
        public Guid PrimaryEntityId { get; set; }
        public Guid OrganizationId { get; set; }
        public Guid InitiatingUserId { get; set; }
        public int Depth { get; set; }
    }

    public sealed class WebhookOutput
    {
        [HttpResult]
        public IActionResult Result { get; set; } = new OkResult();

        [QueueOutput(Queues.AttachmentEvents)]
        public string? Message { get; set; }
    }
}
