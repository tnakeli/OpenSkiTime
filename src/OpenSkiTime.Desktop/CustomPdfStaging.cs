using System.Diagnostics;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

/// <summary>
/// Writes embedded custom PDFs to a private temporary folder so the live worker process can read and verify them as files (the
/// IPC pipe never carries PDF bytes) and the operator's PDF reader can open them. Files are named by their SHA-256, replaced
/// atomically and removed when the application closes. The folder holds copies only; the series file stays the single source.
/// </summary>
internal sealed class CustomPdfStaging : IDisposable
{
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _staged = new(StringComparer.Ordinal);
    public CustomPdfStaging(string? root = null)
        => _root = root ?? Path.Combine(Path.GetTempPath(), "OpenSkiTime-CustomPdfs-" + Guid.NewGuid().ToString("N"));
    public string Root => _root;

    /// <summary>
    /// The staged copy of a PDF for the live worker: <c>{sha256}.pdf</c>. The bytes are read from the series only when no copy of the
    /// right size exists yet, so an unchanged PDF costs no database read on later offers.
    /// </summary>
    public Task<string> StageForLiveAsync(CustomPdfInfo info, Func<Task<byte[]>> readBytes, CancellationToken ct = default)
        => StageAsync(Path.Combine(_root, "live"), info.Sha256 + ".pdf", info, readBytes, ct);

    /// <summary>A copy named like the operator's original file, for the default PDF reader.</summary>
    public Task<string> StageForOpenAsync(CustomPdfInfo info, Func<Task<byte[]>> readBytes, CancellationToken ct = default)
        => StageAsync(Path.Combine(_root, "open", info.Sha256[..16]), CustomPdfRules.SanitizeFileName(info.OriginalFileName), info, readBytes, ct);

    private async Task<string> StageAsync(string directory, string name, CustomPdfInfo info, Func<Task<byte[]>> readBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(readBytes);
        await _gate.WaitAsync(ct);
        try
        {
            var path = Path.Combine(directory, name);
            if (_staged.Contains(path) && File.Exists(path) && new FileInfo(path).Length == info.Length) { return path; }
            var bytes = await readBytes();
            // The bytes were verified against the stored hash by the store; verify again that they are the version this offer names.
            if (CustomPdfRules.Sha256(bytes) != info.Sha256) { throw new IOException("The embedded PDF changed while it was being prepared."); }
            Directory.CreateDirectory(directory);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await stream.WriteAsync(bytes, ct);
                    await stream.FlushAsync(ct);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Cleaned with the folder. */ } }
            _staged.Add(path);
            return path;
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); } }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Custom PDF staging cleanup failed: {0}", ex.GetType().Name); }
        _gate.Dispose();
    }
}
