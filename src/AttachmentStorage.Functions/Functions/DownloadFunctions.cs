using System.Text.Json;
using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AttachmentStorage.Functions.Functions;

/// <summary>
/// Called only by the Dataverse plugin (function key kept in the plugin's secure configuration).
/// The plugin runs as the signed-in user and retrieves the note or attachment first, so Dataverse security
/// decides who can download. These endpoints never accept calls from browsers directly.
/// </summary>
public sealed class DownloadFunctions
{
    private readonly EnvironmentRegistry _registry;
    private readonly DownloadService _downloads;
    private readonly ILogger<DownloadFunctions> _logger;

    public DownloadFunctions(EnvironmentRegistry registry, DownloadService downloads, ILogger<DownloadFunctions> logger)
    {
        _registry = registry;
        _downloads = downloads;
        _logger = logger;
    }

    public sealed record DownloadRequest(Guid OrganizationId, Guid ObjectId, bool Original, Guid UserId);

    [Function("GetDownloadUrl")]
    public async Task<IActionResult> GetDownloadUrl(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "internal/download-url")] HttpRequest request,
        CancellationToken ct)
    {
        var body = await JsonSerializer.DeserializeAsync<DownloadRequest>(request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct);
        if (body is null || body.ObjectId == Guid.Empty)
        {
            return new BadRequestObjectResult("objectId is required");
        }

        try
        {
            var (env, _) = _registry.GetByOrganizationId(body.OrganizationId);
            var ticket = await _downloads.CreateTicketAsync(env, body.ObjectId, body.Original, ct);
            if (ticket is null)
            {
                return new NotFoundObjectResult("No stored file for this record.");
            }

            _logger.LogInformation("Download link for {Id} issued to user {User} in {Env}.", body.ObjectId, body.UserId, env);
            return new OkObjectResult(new
            {
                url = ticket.Url.ToString(),
                fileName = ticket.FileName,
                contentType = ticket.ContentType,
                expiresOn = ticket.ExpiresOn,
                compressed = ticket.Compressed,
            });
        }
        catch (UnknownEnvironmentException ex)
        {
            return new BadRequestObjectResult(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ObjectResult(ex.Message) { StatusCode = StatusCodes.Status403Forbidden };
        }
    }

    /// <summary>Returns the file bytes as base64, for the optional "rehydrate on retrieve" plugin step.</summary>
    [Function("GetContent")]
    public async Task<IActionResult> GetContent(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "internal/content")] HttpRequest request,
        CancellationToken ct)
    {
        var body = await JsonSerializer.DeserializeAsync<DownloadRequest>(request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct);
        if (body is null || body.ObjectId == Guid.Empty)
        {
            return new BadRequestObjectResult("objectId is required");
        }

        var (env, _) = _registry.GetByOrganizationId(body.OrganizationId);
        var content = await _downloads.GetContentAsync(env, body.ObjectId, ct);
        if (content is null)
        {
            return new NotFoundResult();
        }

        return new OkObjectResult(new
        {
            fileName = content.Value.Reference.FileName,
            contentType = content.Value.Reference.StoredMimeType,
            body = Convert.ToBase64String(content.Value.Content),
        });
    }
}
