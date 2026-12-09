using System.Text;

namespace AttachmentStorage.Core.Storage;

/// <summary>
/// Blob paths are deliberately environment-neutral: {table}/{yyyy}/{MM}/{recordId}/{file name}.
/// No organization id or environment URL is in the path, so the same path stays valid when the
/// record is copied or migrated to another environment that points at the same storage alias.
/// </summary>
public static class BlobPathBuilder
{
    private const int MaxFileNameLength = 200;

    public static string Build(string tableLogicalName, Guid recordId, string fileName, DateTimeOffset createdOn) =>
        $"{tableLogicalName.ToLowerInvariant()}/{createdOn:yyyy}/{createdOn:MM}/{recordId:D}/{Sanitize(fileName)}";

    public static string Sanitize(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "file.bin";
        }

        var sb = new StringBuilder(fileName.Length);
        foreach (var c in fileName.Trim())
        {
            sb.Append(c is '/' or '\\' or '?' or '#' or '%' || char.IsControl(c) ? '_' : c);
        }

        var result = sb.ToString().TrimEnd('.', ' ');
        if (result.Length == 0)
        {
            return "file.bin";
        }

        if (result.Length > MaxFileNameLength)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 20)
            {
                ext = string.Empty;
            }

            result = result[..(MaxFileNameLength - ext.Length)] + ext;
        }

        return result;
    }
}
