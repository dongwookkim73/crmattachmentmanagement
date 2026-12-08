using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Dataverse;
using AttachmentStorage.Core.Imaging;
using AttachmentStorage.Core.Services;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AttachmentStorage.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAttachmentStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AttachmentStorageOptions>(configuration.GetSection(AttachmentStorageOptions.SectionName));
        services.AddSingleton<EnvironmentRegistry>();
        services.AddSingleton<IDataverseGatewayFactory, DataverseGatewayFactory>();
        services.AddSingleton<IBlobStore>(sp => new AzureBlobStore(
            sp.GetRequiredService<EnvironmentRegistry>(),
            CredentialFactory.Create(configuration[$"{AttachmentStorageOptions.SectionName}:StorageManagedIdentityClientId"])));
        services.AddSingleton<IImageCompressor>(sp => new ImageCompressor(sp.GetRequiredService<IOptions<AttachmentStorageOptions>>().Value.Compression));
        services.AddSingleton<AttachmentOffloader>();
        services.AddSingleton<AttachmentDeletionService>();
        services.AddSingleton<DownloadService>();
        services.AddSingleton<RelinkService>();
        services.AddSingleton<BulkMigrationService>();
        return services;
    }
}
