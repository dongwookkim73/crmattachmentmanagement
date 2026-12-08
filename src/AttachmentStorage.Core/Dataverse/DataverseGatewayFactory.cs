using System.Collections.Concurrent;
using AttachmentStorage.Core.Configuration;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;

namespace AttachmentStorage.Core.Dataverse;

public interface IDataverseGatewayFactory
{
    IDataverseGateway Get(string environmentName);
}

/// <summary>
/// Creates one ServiceClient per environment, authenticated with a managed identity
/// (DefaultAzureCredential, so a developer's az login works locally).
/// The identity must exist as an application user in each Dataverse environment.
/// </summary>
public sealed class DataverseGatewayFactory : IDataverseGatewayFactory, IDisposable
{
    private readonly EnvironmentRegistry _registry;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<string, (ServiceClient Client, DataverseGateway Gateway)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public DataverseGatewayFactory(EnvironmentRegistry registry, ILoggerFactory loggerFactory)
    {
        _registry = registry;
        _loggerFactory = loggerFactory;
    }

    public IDataverseGateway Get(string environmentName) =>
        _cache.GetOrAdd(environmentName, name =>
        {
            var (_, env) = _registry.GetByName(name);
            var credential = CredentialFactory.Create(env.ManagedIdentityClientId);
            var resource = new Uri(env.Url).GetLeftPart(UriPartial.Authority);
            var client = new ServiceClient(
                new Uri(env.Url),
                async _ => (await credential.GetTokenAsync(new TokenRequestContext(new[] { $"{resource}/.default" }), default)).Token,
                useUniqueInstance: true,
                logger: _loggerFactory.CreateLogger<ServiceClient>());

            if (!client.IsReady)
            {
                throw new InvalidOperationException($"Could not connect to Dataverse environment '{name}': {client.LastError}");
            }

            var gateway = new DataverseGateway(client, env.OrganizationId, _loggerFactory.CreateLogger<DataverseGateway>());
            return (client, gateway);
        }).Gateway;

    public void Dispose()
    {
        foreach (var entry in _cache.Values)
        {
            entry.Client.Dispose();
        }
    }
}

public static class CredentialFactory
{
    public static TokenCredential Create(string? managedIdentityClientId) =>
        string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new DefaultAzureCredential()
            : new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = managedIdentityClientId });
}
