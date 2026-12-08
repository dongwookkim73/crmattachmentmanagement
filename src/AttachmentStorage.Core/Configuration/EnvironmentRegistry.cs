using Microsoft.Extensions.Options;

namespace AttachmentStorage.Core.Configuration;

/// <summary>Resolves environment and storage settings by organization id, name or URL.</summary>
public sealed class EnvironmentRegistry
{
    private readonly AttachmentStorageOptions _options;

    public EnvironmentRegistry(IOptions<AttachmentStorageOptions> options)
    {
        _options = options.Value;
    }

    public AttachmentStorageOptions Options => _options;

    public (string Name, EnvironmentOptions Env) GetByOrganizationId(Guid organizationId)
    {
        foreach (var (name, env) in _options.Environments)
        {
            if (env.OrganizationId == organizationId)
            {
                return (name, env);
            }
        }

        throw new UnknownEnvironmentException($"No environment is configured for organization {organizationId}.");
    }

    public (string Name, EnvironmentOptions Env) GetByName(string name)
    {
        if (_options.Environments.TryGetValue(name, out var env))
        {
            return (name, env);
        }

        throw new UnknownEnvironmentException($"No environment named '{name}' is configured.");
    }

    public StorageTargetOptions GetStorage(string alias)
    {
        if (_options.StorageAccounts.TryGetValue(alias, out var target))
        {
            return target;
        }

        throw new UnknownEnvironmentException($"No storage account is configured for alias '{alias}'.");
    }

    /// <summary>Checks that an environment is allowed to read blobs under the given alias.</summary>
    public bool CanRead(EnvironmentOptions env, string alias) =>
        string.Equals(env.StorageAlias, alias, StringComparison.OrdinalIgnoreCase)
        || env.ReadableStorageAliases.Any(a => string.Equals(a, alias, StringComparison.OrdinalIgnoreCase));
}

public sealed class UnknownEnvironmentException(string message) : Exception(message);
