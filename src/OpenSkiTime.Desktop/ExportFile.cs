using System.Security.Cryptography;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Exports are written beside the destination and then moved over it: a full disk or a removed USB stick leaves the
// previous file or none, never a truncated file that looks complete (an approved XML sent to FIS, a printed start list).
internal static class ExportFile
{
    private static readonly UTF8Encoding s_utf8 = new(false);

    public static Task WriteAsync(string path, byte[] bytes) => WriteCoreAsync(path, bytes, overwrite: true, null);

    // A null previous file means the operator selected a new name. Never overwrite a file that appears later.
    public static Task WriteCategoryRulesAsync(string path, byte[] bytes, byte[]? previous)
        => Task.Run(() => WriteCoreAsync(path, bytes, overwrite: false, previous));

    private static async Task WriteCoreAsync(string path, byte[] bytes, bool overwrite, byte[]? previous)
    {
        var full = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                created = true;
                await file.WriteAsync(bytes);
                if (!overwrite) { file.Flush(flushToDisk: true); }
            }
            if (overwrite) { File.Move(temporary, full, overwrite: true); }
            else if (!CategoryRuleFile.TryPublish(temporary, full, previous is null ? null : Convert.ToHexString(SHA256.HashData(previous))))
            { throw new DomainValidationException("The destination file changed or is in use. Check it and try saving again."); }
        }
        catch
        {
            try { if (created) { File.Delete(temporary); } }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // Same bytes as File.WriteAllTextAsync: UTF-8 without a byte order mark.
    public static Task WriteTextAsync(string path, string text) => WriteAsync(path, s_utf8.GetBytes(text));
}
