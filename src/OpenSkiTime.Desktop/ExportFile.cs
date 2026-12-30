using System.Text;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Exports are written beside the destination and then moved over it: a full disk or a removed USB stick leaves the
// previous file or none, never a truncated file that looks complete (an approved XML sent to FIS, a printed start list).
internal static class ExportFile
{
    private static readonly UTF8Encoding s_utf8 = new(false);

    public static Task WriteAsync(string path, byte[] bytes) => WriteCoreAsync(path, bytes, overwrite: true, null);

    // A null previous file means the operator selected a new name. Never overwrite a file that appears later.
    public static Task WriteReviewedAsync(string path, byte[] bytes, byte[]? previous)
        => WriteCoreAsync(path, bytes, overwrite: false, previous);

    private static async Task WriteCoreAsync(string path, byte[] bytes, bool overwrite, byte[]? previous)
    {
        var full = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes);
            if (previous is null) { File.Move(temporary, full, overwrite); }
            else
            {
                await using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    8192, useAsync: true);
                var current = new byte[previous.Length];
                if (file.Length == current.Length) { await file.ReadExactlyAsync(current); }
                if (file.Length != current.Length || !current.AsSpan().SequenceEqual(previous))
                { throw new DomainValidationException("The destination file changed. Check its contents before saving again."); }
                File.Replace(temporary, full, null);
            }
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // Same bytes as File.WriteAllTextAsync: UTF-8 without a byte order mark.
    public static Task WriteTextAsync(string path, string text) => WriteAsync(path, s_utf8.GetBytes(text));
}
