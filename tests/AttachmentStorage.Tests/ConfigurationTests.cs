using AttachmentStorage.Core.Configuration;
using AttachmentStorage.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AttachmentStorage.Tests;

public class ConfigurationTests
{
    [Fact]
    public void Function_app_settings_bind_to_options()
    {
        // Function app settings arrive as AttachmentStorage__Environments__prod__Url etc. (":" after binding).
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AttachmentStorage:StorageAccounts:primary:BlobServiceUri"] = "https://acct.blob.core.windows.net",
            ["AttachmentStorage:Environments:prod:OrganizationId"] = "aaaaaaaa-0000-0000-0000-000000000001",
            ["AttachmentStorage:Environments:prod:Url"] = "https://prod.crm5.dynamics.com",
            ["AttachmentStorage:Environments:uat:OrganizationId"] = "bbbbbbbb-0000-0000-0000-000000000002",
            ["AttachmentStorage:Environments:uat:StorageAlias"] = "primary",
            ["AttachmentStorage:Environments:uat:DeletePolicy"] = "Retain",
            ["AttachmentStorage:Environments:uat:ReadableStorageAliases:0"] = "legacy",
            ["AttachmentStorage:Compression:KeepOriginal"] = "true",
        }).Build();

        var options = config.GetSection(AttachmentStorageOptions.SectionName).Get<AttachmentStorageOptions>()!;
        var registry = new EnvironmentRegistry(Options.Create(options));

        Assert.Equal("prod", registry.GetByOrganizationId(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001")).Name);
        var (_, uat) = registry.GetByName("UAT");
        Assert.Equal(DeletePolicy.Retain, uat.DeletePolicy);
        Assert.True(registry.CanRead(uat, "legacy"));
        Assert.True(registry.CanRead(uat, "PRIMARY"));
        Assert.False(registry.CanRead(uat, "other"));
        Assert.True(options.Compression.KeepOriginal);
        Assert.Throws<UnknownEnvironmentException>(() => registry.GetByOrganizationId(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("a/b\\c?.pdf", "a_b_c_.pdf")]
    [InlineData("  ", "file.bin")]
    [InlineData("견적서 2026.xlsx", "견적서 2026.xlsx")]
    public void File_names_are_made_safe(string input, string expected) =>
        Assert.Equal(expected, BlobPathBuilder.Sanitize(input));

    [Fact]
    public void Blob_path_has_no_environment_in_it()
    {
        var id = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        var path = BlobPathBuilder.Build("annotation", id, "x.pdf", new DateTimeOffset(2026, 3, 5, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal("annotation/2026/03/12345678-1234-1234-1234-123456789abc/x.pdf", path);
    }

    [Fact]
    public void Long_file_names_keep_their_extension()
    {
        var name = new string('a', 300) + ".docx";
        var safe = BlobPathBuilder.Sanitize(name);
        Assert.True(safe.Length <= 200);
        Assert.EndsWith(".docx", safe);
    }

    [Fact]
    public void Content_disposition_handles_unicode()
    {
        var header = AzureBlobStore.ContentDispositionHeader("견적서.pdf");
        Assert.StartsWith("attachment; filename=\"___.pdf\"", header);
        Assert.Contains("filename*=UTF-8''%EA%B2%AC", header);
    }
}
