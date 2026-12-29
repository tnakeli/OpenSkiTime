using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

/// <summary>Settings of <see cref="SeriesBackupService"/>.</summary>
public sealed record SeriesBackupOptions
{
    /// <summary>
    /// Folder that receives one sub-folder per series. When not set, the "Backups" folder in the user's local application
    /// data is used (<see cref="SeriesBackupService.DefaultDirectory"/>).
    /// </summary>
    public string? DestinationDirectory { get; init; }

    /// <summary>Number of tries for one backup when SQLite reports a busy database or a transient file error.</summary>
    public int MaxAttempts { get; init; } = 4;

    /// <summary>Wait before the second try. It doubles for every further try.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    internal void Validate()
    {
        if (MaxAttempts is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "Use between 1 and 10 attempts.");
        }
        if (RetryDelay < TimeSpan.Zero || RetryDelay > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(RetryDelay), RetryDelay, "The retry delay cannot be negative or longer than one minute.");
        }
        if (DestinationDirectory is not null && string.IsNullOrWhiteSpace(DestinationDirectory))
        {
            throw new ArgumentException("The backup folder cannot be blank.", nameof(DestinationDirectory));
        }
    }
}

/// <summary>A published, verified backup. <paramref name="Pruned"/> backups were removed by the retention policy and
/// <paramref name="KeptUnproven"/> were left because they could not be proven to be this service's own files.</summary>
public sealed record SeriesBackupResult(string Path, DateTimeOffset CreatedAt, int Pruned, int KeptUnproven);

/// <summary>
/// Online backup of one open series. It copies the file through SQLite's backup API (a consistent snapshot, also while
/// timing is captured), verifies the copy, publishes it atomically as a standalone .ost file and then applies the
/// retention policy. It works on the file path only: it never takes the capture ownership lease or the session's write
/// lock, so it cannot delay or block capture. Use one instance per open series; there is no coordination between instances.
/// </summary>
public sealed class SeriesBackupService : IAsyncDisposable
{
    internal const int NewestToKeep = 12;
    internal static readonly TimeSpan HourlyWindow = TimeSpan.FromHours(24);
    private const string OwnerSuffix = ".owner";
    private const string OwnerHeader = "openskitime-backup-owner/2";

    /// <summary>The default backup root: the "Backups" folder in the user's local application data.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime", "Backups");

    private sealed class Job
    {
        public TaskCompletionSource<SeriesBackupResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cts { get; } = new();
        public int Waiters { get; set; }
        public bool Abandoned { get; set; }
    }

    private readonly string _seriesFile;
    private readonly string _root;
    private readonly SeriesBackupOptions _options;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private Job? _running;
    private Job? _queued;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;

    // Test seams. They run inside the service's own code path and are null in production.
    internal Func<int, CancellationToken, Task>? AttemptHookForTesting { get; set; }
    internal Func<string, CancellationToken, Task>? BeforePublishHookForTesting { get; set; }
    internal Func<string, Task>? BeforeRetentionCheckHookForTesting { get; set; }
    internal Func<string, Task>? AfterRetentionCheckHookForTesting { get; set; }

    public SeriesBackupService(string seriesFilePath, SeriesBackupOptions? options = null, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesFilePath);
        _options = options ?? new SeriesBackupOptions();
        _options.Validate();
        _seriesFile = Path.GetFullPath(seriesFilePath);
        _root = Path.GetFullPath(_options.DestinationDirectory ?? DefaultDirectory);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Asks for a backup. Requests that arrive while a backup runs share one follow-up backup, so many requests never
    /// start more than two copies. The task completes after the copy was verified and published, and fails when it was not.
    /// </summary>
    public Task<SeriesBackupResult> RequestBackupAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) { return Task.FromCanceled<SeriesBackupResult>(ct); }
        Job job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running is null)
            {
                job = _running = new Job();
                _worker = Task.Run(() => RunAsync(job), CancellationToken.None);
            }
            else if (_queued is { Abandoned: false } queued) { job = queued; }
            else { job = _queued = new Job(); }
            job.Waiters++;
        }
        return WaitAsync(job, ct);
    }

    private async Task<SeriesBackupResult> WaitAsync(Job job, CancellationToken ct)
    {
        try { return await job.Completion.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Release(job);
            throw;
        }
    }

    // A caller stopped waiting. The job is cancelled only when nobody is waiting for it any more.
    private void Release(Job job)
    {
        lock (_gate)
        {
            if (job.Completion.Task.IsCompleted || --job.Waiters > 0) { return; }
            job.Abandoned = true;
            if (ReferenceEquals(_queued, job))
            {
                _queued = null;
                job.Completion.TrySetCanceled();
                return;
            }
        }
        job.Cts.Cancel();
    }

    private async Task RunAsync(Job first)
    {
        var job = first;
        while (true)
        {
            await ExecuteAsync(job).ConfigureAwait(false);
            lock (_gate)
            {
                if (_queued is null || _disposed)
                {
                    _running = null;
                    return;
                }
                job = _running = _queued;
                _queued = null;
            }
        }
    }

    private async Task ExecuteAsync(Job job)
    {
        try
        {
            var result = await BackupWithRetriesAsync(job.Cts.Token).ConfigureAwait(false);
            job.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException) when (job.Cts.IsCancellationRequested)
        {
            job.Completion.TrySetCanceled(job.Cts.Token);
        }
#pragma warning disable CA1031 // Every failure of the job is reported to its callers.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            job.Completion.TrySetException(ex);
            // Nobody may be waiting any more (all callers cancelled): read the failure so it is never unobserved.
            _ = job.Completion.Task.Exception;
        }
    }

    private async Task<SeriesBackupResult> BackupWithRetriesAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await AttemptAsync(attempt, ct).ConfigureAwait(false); }
            catch (Exception ex) when (IsTransient(ex) && attempt < _options.MaxAttempts && !ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromTicks(_options.RetryDelay.Ticks << Math.Min(attempt - 1, 6));
                if (delay > TimeSpan.Zero) { await Task.Delay(delay, ct).ConfigureAwait(false); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                throw SqliteSeriesFileStore.FileError(ex is SqliteException sql ? new SqliteException(sql.Message, sql.SqliteErrorCode & 0xFF) : ex);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex is IOException
        || ex is SqliteException { SqliteErrorCode: var code } && (code & 0xFF) is 5 or 6 or 10 or 13 or 14; // extended codes such as 261 (busy recovery) count by their primary code

    private async Task<SeriesBackupResult> AttemptAsync(int attempt, CancellationToken ct)
    {
        if (AttemptHookForTesting is { } hook) { await hook(attempt, ct).ConfigureAwait(false); }
        if (!File.Exists(_seriesFile)) { throw new SeriesFileException("The event series file does not exist."); }

        var seriesId = await ReadSeriesIdAsync(_seriesFile, ct).ConfigureAwait(false);
        var directory = Path.Combine(_root, seriesId.ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);

        var createdAt = FreeTimestamp(directory, seriesId, _clock.GetUtcNow(), out var destination);
        OwnerRecord? owner = null;
        OwnedFileHandle? held = null;
        try
        {
            await SqliteSeriesFileStore.CopyDatabaseAsync(_seriesFile, destination, ct, verify: false, async (temporary, token) =>
            {
                if (BeforePublishHookForTesting is { } before) { await before(temporary, token).ConfigureAwait(false); }
                owner = await VerifyCopyAsync(temporary, seriesId, token).ConfigureAwait(false);
                // The verified file instance stays open (with delete sharing) while it is moved into place, so the
                // published file can be proven to be this very instance.
                held = OwnedFileHandle.Open(temporary);
            }, scrubRemovedPdfs: true).ConfigureAwait(false);

            // The ownership record is written only after the copy is published, never before: a failed or raced
            // publication leaves no record next to a file this service did not create.
            if (owner is not null && held is { Identity: { } identity } && held.IsStillAt(destination))
            {
                await TryWriteOwnerAsync(destination + OwnerSuffix, owner with { Identity = identity }, ct).ConfigureAwait(false);
            }
        }
        finally { held?.Dispose(); }

        var (pruned, unproven) = await PruneAsync(directory, seriesId, destination, ct).ConfigureAwait(false);
        return new SeriesBackupResult(destination, createdAt, pruned, unproven);
    }

    // A backup without a record (no usable file identity, record not writable) is kept forever: only never deleting is safe.
    private static async Task TryWriteOwnerAsync(string ownerPath, OwnerRecord owner, CancellationToken ct)
    {
        try { await WriteOwnerAsync(ownerPath, owner, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // The copy is published only when it is the current schema, opens like any series file, is a single file and
    // belongs to the series that was asked for.
    private static async Task<OwnerRecord> VerifyCopyAsync(string temporary, Guid seriesId, CancellationToken ct)
    {
        var version = await SqliteSeriesFileStore.VerifyFormatAsync(temporary, ct).ConfigureAwait(false);
        if (version != SeriesMigrations.Current)
        {
            throw new SeriesFileException("The backup copy does not have the current file format, so it was not saved.");
        }

        await using (await new SqliteSeriesFileStore().OpenAsync(temporary, temporary: true, ct).ConfigureAwait(false)) { }
        await SqliteSeriesFileStore.CompactAsync(temporary, ct).ConfigureAwait(false);
        if (File.Exists(temporary + "-wal") || File.Exists(temporary + "-shm"))
        {
            throw new SeriesFileException("The backup copy still has write-ahead log files, so it was not saved.");
        }
        await SqliteSeriesFileStore.VerifyFormatAsync(temporary, ct).ConfigureAwait(false);
        if (await ReadSeriesIdAsync(temporary, ct).ConfigureAwait(false) != seriesId)
        {
            throw new SeriesFileException("The backup copy belongs to a different series, so it was not saved.");
        }

        await using var stream = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return new OwnerRecord(Convert.ToHexString(hash), stream.Length, seriesId);
    }

    internal static async Task<Guid> ReadSeriesIdAsync(string path, CancellationToken ct)
    {
        await using var connection = await OpenReadOnlyAsync(path, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*), min(Id) FROM Series";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.GetInt64(0) != 1
            || reader.IsDBNull(1) || !Guid.TryParse(reader.GetString(1), out var id) || id == Guid.Empty)
        {
            throw new SeriesFileException("The event series file has no valid series identity.");
        }
        return id;
    }

    internal static async Task<SqliteConnection> OpenReadOnlyAsync(string path, CancellationToken ct)
    {
        var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(path, SqliteOpenMode.ReadOnly));
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var untrusted = connection.CreateCommand();
            untrusted.CommandText = "PRAGMA trusted_schema=OFF";
            await untrusted.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ---- File names -------------------------------------------------------------------------------------------------

    // "<series id, 32 hex digits>-<yyyyMMdd>-<HHmmssfff>.ost", UTC. Only these names are ever considered for retention.
    internal static string FileName(Guid seriesId, DateTimeOffset utc)
        => $"{seriesId.ToString("N", CultureInfo.InvariantCulture)}-{utc.UtcDateTime.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}.ost";

    private static DateTimeOffset FreeTimestamp(string directory, Guid seriesId, DateTimeOffset now, out string path)
    {
        // Whole milliseconds, because that is what the name holds. A taken name moves to the next free millisecond:
        // a backup never replaces another file.
        var at = new DateTimeOffset(now.UtcDateTime.Ticks - now.UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        while (true)
        {
            path = Path.Combine(directory, FileName(seriesId, at));
            if (!File.Exists(path) && !Directory.Exists(path) && !File.Exists(path + OwnerSuffix)) { return at; }
            at = at.AddMilliseconds(1);
        }
    }

    internal static bool TryParseFileName(string fileName, Guid seriesId, out DateTimeOffset utc)
    {
        utc = default;
        var parts = Path.GetFileNameWithoutExtension(fileName).Split('-');
        if (!string.Equals(Path.GetExtension(fileName), ".ost", StringComparison.Ordinal) || parts.Length != 3
            || parts[0].Length != 32 || parts[1].Length != 8 || parts[2].Length != 9
            || !parts[0].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || !parts[1].All(IsAsciiDigit) || !parts[2].All(IsAsciiDigit)
            || !Guid.TryParseExact(parts[0], "N", out var id) || id != seriesId
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var date)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var time))
        {
            return false;
        }
        try
        {
            var day = new DateTime(date / 10000, date / 100 % 100, date % 100, 0, 0, 0, DateTimeKind.Utc);
            var of = new TimeSpan(0, time / 10000000, time / 100000 % 100, time / 1000 % 100, time % 1000);
            if (time / 10000000 > 23 || time / 100000 % 100 > 59 || time / 1000 % 100 > 59) { return false; }
            utc = new DateTimeOffset(day + of, TimeSpan.Zero);
            return string.Equals(FileName(seriesId, utc), fileName, StringComparison.Ordinal);
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    // ---- Ownership records ------------------------------------------------------------------------------------------

    internal sealed record OwnerRecord(string Sha256, long Length, Guid SeriesId, string? Identity = null);

    private static string OwnerText(OwnerRecord owner)
        => $"{OwnerHeader}\nseries={owner.SeriesId:N}\nlength={owner.Length.ToString(CultureInfo.InvariantCulture)}\nsha256={owner.Sha256}\nidentity={owner.Identity}\n";

    private static async Task WriteOwnerAsync(string ownerPath, OwnerRecord owner, CancellationToken ct)
    {
        var temporary = $"{ownerPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, OwnerText(owner), new UTF8Encoding(false), ct).ConfigureAwait(false);
            File.Move(temporary, ownerPath);
        }
        finally { TryDeleteOwnFile(temporary); }
    }

    internal static OwnerRecord? ParseOwner(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length != 6 || lines[0] != OwnerHeader || lines[5].Length != 0 || !lines[4].StartsWith("identity=", StringComparison.Ordinal)
            || !lines[1].StartsWith("series=", StringComparison.Ordinal) || !lines[2].StartsWith("length=", StringComparison.Ordinal)
            || !lines[3].StartsWith("sha256=", StringComparison.Ordinal)
            || !Guid.TryParseExact(lines[1][7..], "N", out var id)
            || !long.TryParse(lines[2][7..], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || lines[3][7..] is not { Length: 64 } sha || !sha.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
        {
            return null;
        }
        return lines[4][9..] is { Length: 26 } identity && IsIdentityText(identity) ? new OwnerRecord(sha, length, id, identity) : null;
    }

    private static bool IsIdentityText(string text) => text.Length == 26 && text[8] == '-' && text[17] == '-'
        && text.Where((c, i) => i is not (8 or 17)).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static OwnerRecord? ReadOwner(string backupPath)
    {
        try { return ParseOwner(File.ReadAllText(backupPath + OwnerSuffix, Encoding.UTF8)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryDeleteOwnFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- Retention --------------------------------------------------------------------------------------------------

    internal sealed record Candidate(string Path, DateTimeOffset At);

    /// <summary>
    /// The backups to keep: the 12 newest, plus the newest backup of every hour that starts within the last 24 hours.
    /// The newest backup is always kept.
    /// </summary>
    internal static HashSet<string> SelectKept(IReadOnlyList<Candidate> candidates, DateTimeOffset now)
    {
        var ordered = candidates.OrderByDescending(x => x.At).ThenByDescending(x => x.Path, StringComparer.Ordinal).ToList();
        var kept = new HashSet<string>(ordered.Take(NewestToKeep).Select(x => x.Path), StringComparer.Ordinal);
        var windowStart = now - HourlyWindow;
        foreach (var hour in ordered.Where(x => x.At > windowStart).GroupBy(x => x.At.UtcTicks / TimeSpan.TicksPerHour))
        {
            kept.Add(hour.First().Path);
        }
        return kept;
    }

    private async Task<(int Pruned, int Unproven)> PruneAsync(string directory, Guid seriesId, string published, CancellationToken ct)
    {
        List<Candidate> owned;
        int stale;
        try
        {
            owned = [];
            stale = 0;
            foreach (var path in Directory.EnumerateFiles(directory, "*.ost"))
            {
                var name = Path.GetFileName(path);
                if (!TryParseFileName(name, seriesId, out var at)
                    || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                    || ReadOwner(path) is not { } owner || owner.SeriesId != seriesId)
                {
                    continue; // manual backups and every other file are never touched
                }
                if (!IsOwnInstance(path, owner))
                {
                    stale++; // a stale record: kept, and it takes no retention slot
                    continue;
                }
                owned.Add(new Candidate(path, at));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (0, 0); }

        // Prune only around a backup that is really there: never when the new copy cannot be found again.
        if (!owned.Any(x => string.Equals(x.Path, published, StringComparison.OrdinalIgnoreCase))) { return (0, 0); }
        var kept = SelectKept(owned, _clock.GetUtcNow());
        kept.Add(owned.First(x => string.Equals(x.Path, published, StringComparison.OrdinalIgnoreCase)).Path); // the backup of this request is never pruned, whatever the clock says
        int pruned = 0, unproven = stale;
        foreach (var candidate in owned.Where(x => !kept.Contains(x.Path)))
        {
            ct.ThrowIfCancellationRequested();
            if (await DeleteOwnedAsync(candidate.Path, ct).ConfigureAwait(false)) { pruned++; } else { unproven++; }
        }
        return (pruned, unproven);
    }

    // Cheap proof for ranking: the file is the instance (identity) and size that were recorded at publication. Deletion
    // additionally checks the content.
    private static bool IsOwnInstance(string path, OwnerRecord owner)
    {
        try
        {
            using var handle = OwnedFileHandle.Open(path);
            return handle is { Identity: { } identity } && string.Equals(identity, owner.Identity, StringComparison.Ordinal)
                && handle.Length == owner.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Deletes a backup only when this service can prove it created exactly this file. The file is opened once, with
    // delete sharing, and everything below acts on that open handle: its content must match the recorded length and
    // SHA-256, the path must still lead to the same file, and the deletion is requested through the handle. A file
    // swapped in under the same name is therefore never deleted. Whenever something cannot be proven the file stays.
    private async Task<bool> DeleteOwnedAsync(string path, CancellationToken ct)
    {
        try
        {
            if (BeforeRetentionCheckHookForTesting is { } before) { await before(path).ConfigureAwait(false); }
            using var handle = OwnedFileHandle.Open(path);
            if (handle is null) { return false; }
            if (ReadOwner(path) is not { } owner || handle.Length != owner.Length || handle.Identity is not { } identity
                || !string.Equals(identity, owner.Identity, StringComparison.Ordinal)) { return false; }
            if (!string.Equals(handle.Sha256Hex(ct), owner.Sha256, StringComparison.Ordinal)) { return false; }

            if (AfterRetentionCheckHookForTesting is { } after) { await after(path).ConfigureAwait(false); }
            if (!handle.IsStillAt(path) || !handle.MarkForDeletion()) { return false; }
            handle.Dispose(); // the file disappears when the last handle closes
            DeleteOwnerFile(path, owner);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The ownership record goes with its backup. It is deleted by the same rules: only when it still says what was written.
    private static void DeleteOwnerFile(string backupPath, OwnerRecord owner)
    {
        var ownerPath = backupPath + OwnerSuffix;
        try
        {
            using var handle = OwnedFileHandle.Open(ownerPath);
            if (handle is null) { return; }
            if (handle.ReadText() == OwnerText(owner) && handle.IsStillAt(ownerPath)) { handle.MarkForDeletion(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Job? running, queued;
        lock (_gate)
        {
            if (_disposed) { return; }
            _disposed = true;
            (running, queued) = (_running, _queued);
            _queued = null;
        }
        queued?.Completion.TrySetCanceled();
        if (running is not null)
        {
            running.Cts.Cancel();
        }
        await _worker.ConfigureAwait(false);
    }
}
