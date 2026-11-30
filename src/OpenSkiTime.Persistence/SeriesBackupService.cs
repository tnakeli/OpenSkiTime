using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

/// <summary>Where and how often a series is backed up. <see cref="DestinationRoot"/> null selects the local application data Backups folder.</summary>
public sealed record SeriesBackupOptions(string? DestinationRoot = null, int MaxAttempts = 5, TimeSpan? RetryDelay = null)
{
    public const int NewestKept = 12;
    public const int HourlyWindowHours = 24;
    public TimeSpan Delay => RetryDelay ?? TimeSpan.FromMilliseconds(250);
}

public sealed record SeriesBackupResult(string Path, DateTimeOffset At, int Attempts, IReadOnlyList<string> Pruned);

/// <summary>
/// Deterministic backup retention. Of one series' backups it keeps the union of the 12 newest and, for the last 24 hours, the
/// newest backup of each UTC hour. The newest backup is therefore always kept.
/// </summary>
public static class SeriesBackupRetention
{
    /// <summary>Returns the backups to delete. Backups with equal times count as older the earlier they appear in the list.</summary>
    public static IReadOnlyList<T> Prune<T>(IReadOnlyList<T> backups, Func<T, DateTimeOffset> at, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(backups); ArgumentNullException.ThrowIfNull(at);
        // Newest first; the sort is stable, so reverse first to make later list entries win a tie.
        var ordered = backups.Reverse().OrderByDescending(at).ToArray();
        var keep = new HashSet<int>(Enumerable.Range(0, Math.Min(SeriesBackupOptions.NewestKept, ordered.Length)));
        var hours = new HashSet<long>();
        var since = now.AddHours(-SeriesBackupOptions.HourlyWindowHours);
        for (var i = 0; i < ordered.Length; i++)
        {
            var time = at(ordered[i]).ToUniversalTime();
            if (time <= since || time > now) { continue; }
            if (hours.Add(time.Ticks / TimeSpan.TicksPerHour)) { keep.Add(i); }
        }
        return ordered.Where((_, i) => !keep.Contains(i)).ToArray();
    }
}

/// <summary>
/// Publishes verified standalone copies of one series file through SQLite's backup API, one at a time on a single background job.
/// It reads the file through its own read-only connection: it takes neither the capture ownership lease nor the session write
/// lock, so timing capture never waits for a backup. Files are named "{SeriesId:N}_{UTC yyyyMMddTHHmmssfff}Z.ost" in one folder
/// per series; retention deletes only files with exactly that name for this series whose ".owner" marker matches that exact file, so manual
/// backups (even ones named like a service backup) and unrelated files are never overwritten or deleted.
/// </summary>
public sealed partial class SeriesBackupService : IAsyncDisposable
{
    public delegate Task CopyAsync(string source, string destination, CancellationToken ct);
    public delegate Task<Guid> ReadIdAsync(string source, CancellationToken ct);

    private sealed class Pending { public readonly TaskCompletionSource<SeriesBackupResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously); }

    private readonly ISeriesFileSession _session;
    private readonly SeriesBackupOptions _options;
    private readonly TimeProvider _time;
    private readonly CopyAsync _copy;
    private readonly ReadIdAsync _readId;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Pending? _queued;
    private Task _job = Task.CompletedTask;
    private bool _running, _disposed;
    private Guid _expectedId; // set by the single job for the copy in flight

    public SeriesBackupService(ISeriesFileSession session, SeriesBackupOptions? options = null, TimeProvider? time = null)
        : this(session, options, time, null) { }

    // The copy seam lets tests inject busy, full and locked destinations; production always verifies the temporary copy.
    internal SeriesBackupService(ISeriesFileSession session, SeriesBackupOptions? options, TimeProvider? time, CopyAsync? copy, ReadIdAsync? readId = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _options = options ?? new();
        if (_options.MaxAttempts < 1) { throw new ArgumentOutOfRangeException(nameof(options), "At least one attempt is required."); }
        _time = time ?? TimeProvider.System;
        _copy = copy ?? CopyVerifiedAsync;
        _readId = readId ?? SqliteSeriesFileStore.ReadSeriesIdAsync;
    }

    // The snapshot's own Series.Id must be the series named in the backup path, whatever happened to the file since the lookup.
    private Task CopyVerifiedAsync(string from, string to, CancellationToken ct)
    {
        var expected = _expectedId;
        return SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true, beforePublish: async (temporary, token) =>
        {
            if (await SqliteSeriesFileStore.ReadSeriesIdAsync(temporary, token) != expected)
            {
                throw new SeriesFileException("The series file changed while it was being backed up. No backup was published; try again.");
            }
        });
    }

    public SeriesBackupResult? LastResult { get; private set; }

    public static string DefaultRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) { throw new SeriesFileException("The local application data folder is unavailable. Choose a backup folder."); }
        return Path.Combine(local, "OpenSkiTime", "Backups");
    }

    /// <summary>
    /// Requests a backup of the committed data as of now or later. Requests made while a backup runs share one follow-up
    /// backup. Cancelling <paramref name="ct"/> stops only this caller's wait; disposing the service cancels the job.
    /// </summary>
    public Task<SeriesBackupResult> RequestAsync(CancellationToken ct = default)
    {
        Pending pending;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            pending = _queued ??= new Pending();
            if (!_running) { _running = true; _job = Task.Run(RunAsync, CancellationToken.None); }
        }
        return pending.Done.Task.WaitAsync(ct);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            Pending pending;
            lock (_gate)
            {
                if (_queued is null) { _running = false; return; }
                pending = _queued; _queued = null;
            }
            try
            {
                var result = await BackupWithRetriesAsync(_stop.Token);
                LastResult = result;
                pending.Done.TrySetResult(result);
            }
            catch (OperationCanceledException) { pending.Done.TrySetCanceled(); }
#pragma warning disable CA1031 // The single job must survive any failure and report it to every waiting request.
            catch (Exception ex) { pending.Done.TrySetException(ex); }
#pragma warning restore CA1031
        }
    }

    private async Task<SeriesBackupResult> BackupWithRetriesAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await BackupOnceAsync(attempt, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && IsTransient(ex) && attempt < _options.MaxAttempts)
            { await Task.Delay(_options.Delay, _time, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            { throw SqliteSeriesFileStore.FileError(ex); }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => true,
        DirectoryNotFoundException => false,
        IOException => true,
        _ => false,
    };

    private async Task<SeriesBackupResult> BackupOnceAsync(int attempt, CancellationToken ct)
    {
        // Read on every attempt through a read-only connection: busy errors keep their SQLite code and a replaced file is noticed.
        var id = _expectedId = await _readId(_session.FilePath, ct);
        var folder = PrepareFolder(id);
        var at = _time.GetUtcNow();
        var path = FreePath(folder, id, at);
        await _copy(_session.FilePath, path, ct); // verified, then published without replacing any file
        // Publication ends the copy: nothing below may fail the request or make it retry (which would publish a second copy).
        return new(path, at, attempt, FinishPublication(folder, id, path, at));
    }

    // Marks the new file as the service's own and applies retention. An error leaves extra files behind; it never undoes the backup.
    private List<string> FinishPublication(string folder, Guid id, string path, DateTimeOffset at)
    {
        try
        {
            File.WriteAllText(OwnerMarker(path), Fingerprint(path));
            var now = _time.GetUtcNow();
            return Prune(folder, id, now < at ? at : now, path, _session.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // Retention deletes only files with this marker, which only the service writes after a verified publication.
    private static string OwnerMarker(string backupPath) => backupPath + ".owner";

    // The marker names the exact file the service published (size and file times), so a manual file later restored under the
    // same name, or a marker left behind by a deleted backup, never makes retention treat that file as the service's own.
    private static string Fingerprint(string path)
    {
        var info = new FileInfo(path);
        return string.Create(CultureInfo.InvariantCulture, $"{info.Length}|{info.CreationTimeUtc.Ticks}|{info.LastWriteTimeUtc.Ticks}");
    }

    private static bool IsOwned(string path)
    {
        try { return File.ReadAllText(OwnerMarker(path)) == Fingerprint(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string PrepareFolder(Guid id)
    {
        var root = _options.DestinationRoot;
        if (root is null) { root = DefaultRoot(); }
        else if (!Directory.Exists(root)) { throw new SeriesFileException("Choose an existing folder for backups."); }
        var folder = Path.Combine(Path.GetFullPath(root), id.ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string FreePath(string folder, Guid id, DateTimeOffset at)
    {
        var name = $"{id:N}_{at.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture)}Z";
        var candidate = Path.Combine(folder, name + ".ost");
        for (var i = 2; File.Exists(candidate) || File.Exists(OwnerMarker(candidate)); i++) { candidate = Path.Combine(folder, $"{name}-{i}.ost"); }
        return candidate;
    }

    [GeneratedRegex(@"^(?<id>[0-9a-f]{32})_(?<at>\d{8}T\d{9})Z(-(?<n>\d{1,6}))?\.ost$")]
    private static partial Regex NamePattern();

    internal static bool TryParseName(string fileName, Guid id, out DateTimeOffset at, out int sequence)
    {
        at = default; sequence = 1;
        var match = NamePattern().Match(fileName);
        if (!match.Success || match.Groups["id"].Value != id.ToString("N")) { return false; }
        if (match.Groups["n"].Success) { sequence = int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture); }
        if (!DateTime.TryParseExact(match.Groups["at"].Value, "yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) { return false; }
        at = new DateTimeOffset(parsed, TimeSpan.Zero);
        return true;
    }

    // Runs only after the new backup is verified and published. A file that cannot be deleted stays; it never fails the backup.
    private static List<string> Prune(string folder, Guid id, DateTimeOffset now, string justPublished, string sourcePath)
    {
        var protectedPaths = new[] { justPublished, sourcePath }.Select(Path.GetFullPath).ToArray();
        var backups = new List<(string Path, DateTimeOffset At, int Sequence)>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.ost"))
        {
            if (TryParseName(Path.GetFileName(file), id, out var at, out var sequence) && IsOwned(file)) { backups.Add((file, at, sequence)); }
        }
        var ordered = backups.OrderBy(x => x.Sequence).ToArray(); // of one millisecond, the higher suffix is newer
        var pruned = new List<string>();
        foreach (var backup in SeriesBackupRetention.Prune(ordered, x => x.At, now))
        {
            if (protectedPaths.Contains(Path.GetFullPath(backup.Path), StringComparer.OrdinalIgnoreCase)) { continue; }
            try { File.Delete(backup.Path); File.Delete(OwnerMarker(backup.Path)); pruned.Add(backup.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return pruned;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) { return; }
            _disposed = true;
            _queued?.Done.TrySetCanceled(); _queued = null;
        }
        await _stop.CancelAsync();
        try { await _job; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
