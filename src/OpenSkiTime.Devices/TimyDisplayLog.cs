using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace OpenSkiTime.Devices;

// The USB reader never opens a file or waits for the logger. If the disk cannot
// keep up, discard diagnostics only. A capture has no dependency on this log.
public sealed class TimyDisplayLog(string? directory = null, TimeProvider? clock = null,
    long maximumBytes = 64 * 1024 * 1024, int partBytes = 1024 * 1024)
{
    private const long SizeLimit = 64 * 1024 * 1024;
    internal static TimyDisplayLog Shared { get; } = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Channel<(DateTimeOffset At, TimeOnly Time, Guid Device)> _queue =
        Channel.CreateBounded<(DateTimeOffset, TimeOnly, Guid)>(new BoundedChannelOptions(4096) { SingleReader = true });
    private Task? _writer;
    private readonly object _gate = new();

    internal void Record(DateTimeOffset at, TimeOnly time, Guid device)
    {
        if (!_queue.Writer.TryWrite((at, time, device))) { return; }
        if (_writer is null)
        {
            lock (_gate) { _writer ??= Task.Run(WriteAsync); }
        }
    }

    internal Task CompleteAsync()
    {
        _queue.Writer.TryComplete();
        return _writer ?? Task.CompletedTask;
    }

    private async Task WriteAsync()
    {
        while (await _queue.Reader.WaitToReadAsync()) { await WriteBurstAsync(); }
    }

    private async Task WriteBurstAsync()
    {
        FileStream? output = null;
        var nextCleanup = DateTimeOffset.MinValue;
        var retry = DateTimeOffset.MinValue;
        using var idle = new CancellationTokenSource();
        try
        {
            await foreach (var (at, time, device) in _queue.Reader.ReadAllAsync(idle.Token))
            {
                idle.CancelAfter(TimeSpan.FromMinutes(1));
                var now = _clock.GetUtcNow();
                if (now < retry || at < now.AddDays(-14)) { continue; }
                try
                {
                    var folder = directory ?? DefaultDirectory();
                    var line = Encoding.ASCII.GetBytes(FormattableString.Invariant($"{at.UtcDateTime:O} {device:N} {time:HH:mm:ss.f}\n"));
                    if (output is null || output.Position + line.Length > partBytes || now >= nextCleanup)
                    {
                        output?.Dispose();
                        output = null;
                        Directory.CreateDirectory(folder);
                        // Reserve a whole part under a cross-process lock. Another
                        // active writer can keep appending until its own part is full.
                        using var rotation = new FileStream(Path.Combine(folder, "timy-rotation.lock"),
                            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        Trim(folder, now, maximumBytes - partBytes, partBytes);
                        var path = Path.Combine(folder, $"timy-{Guid.NewGuid():N}.log");
                        output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        nextCleanup = now.AddHours(1);
                    }
                    output.Write(line);
                    output.Flush();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    try { output?.Dispose(); } catch (IOException) { }
                    output = null;
                    retry = now.AddMinutes(1);
                }
            }
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested) { }
        finally { output?.Dispose(); }
    }

    private static string DefaultDirectory()
    {
        var root = Environment.GetEnvironmentVariable("OPENSKITIME_LOCAL_DATA");
        return Path.Combine(string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime") : root,
            "diagnostics");
    }

    private static IEnumerable<FileInfo> Parts(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles("timy-*.log")
            .Where(x => x.Name.Length == 41 && Guid.TryParseExact(x.Name.AsSpan(5, 32), "N", out _)
                && (x.Attributes & FileAttributes.ReparsePoint) == 0);

    public static void Prune(string directory, DateTimeOffset now)
    {
        try { Trim(directory, now, SizeLimit); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Trim(string directory, DateTimeOffset now, long budget, int reservation = 0)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { throw new IOException("Linked diagnostics folder."); }
        var files = Parts(directory).OrderBy(x => x.LastWriteTimeUtc).ToArray();
        var total = files.Sum(file => Math.Max(file.Length, reservation));
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc >= now.UtcDateTime.AddDays(-14) && total <= budget) { break; }
            var length = Math.Max(file.Length, reservation);
            try { file.Delete(); total -= length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another window may still be writing this part. Keep counting its bytes.
            }
        }
        if (total > budget) { throw new IOException("No space for another Timy diagnostic part."); }
    }

    // Only re-emit complete, typed fields. A file dropped in the diagnostics
    // directory cannot put arbitrary text or device identifiers in an export.
    public static (string Text, bool Incomplete) Read(string directory, DateTimeOffset from, DateTimeOffset until, DateTimeOffset now, CancellationToken ct = default)
    {
        var oldest = now.AddDays(-14);
        var result = new StringBuilder();
        var incomplete = false;
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { return ("", true); }
            var budget = SizeLimit;
            const int maxParts = 1024;
            var parts = Parts(directory).Take(maxParts + 1).OrderByDescending(x => x.LastWriteTimeUtc).ToArray();
            incomplete = parts.Length > maxParts;
            foreach (var file in parts.Take(maxParts))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    // Bound each read by the size of the opened file, even while another
                    // process appends to it or rotates the directory entry.
                    var length = input.Length;
                    if (length > 1024 * 1024 || length > budget) { incomplete = true; continue; }
                    budget -= length;
                    var bytes = new byte[(int)length];
                    input.ReadExactly(bytes);
                    using var reader = new StringReader(Encoding.ASCII.GetString(bytes));
                    while (reader.ReadLine() is { } line)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (line.Length != 72 || line.Split(' ') is not [var date, var code, var time]
                            || !DateTime.TryParseExact(date, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc)
                            || utc.Kind != DateTimeKind.Utc || !Guid.TryParseExact(code, "N", out var device)
                            || !TimeOnly.TryParseExact(time, "HH:mm:ss.f", CultureInfo.InvariantCulture, DateTimeStyles.None, out var display))
                        { incomplete = true; continue; }
                        if (utc >= oldest && utc >= from && utc <= until)
                        { result.AppendLine(FormattableString.Invariant($"{utc:O} {device:N} {display:HH:mm:ss.f}")); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
        return (result.ToString(), incomplete);
    }
}
