using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

public sealed record AutomaticBackupSettings(bool Enabled, string Directory);

public sealed record AutomaticBackupStatus(DateTimeOffset? LastSuccess, bool IsStale, string? Error);

/// <summary>Schedules verified backups for a single open file, independently of its write and capture sessions.</summary>
public sealed class AutomaticSeriesBackup : IDisposable
{
    private static readonly TimeSpan s_interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_staleAfter = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(3);

    private enum Signal { Started, Periodic, StaleCheck, Boundary, Settings, Finished, Close }
    private sealed record CopyRequest(long? Version, int ObservationSession, string Directory);
    private sealed record Attempt(DateTimeOffset? Success, string? Error);

    private readonly TimeProvider _clock;
    private readonly Channel<Signal> _signals = Channel.CreateUnbounded<Signal>(new() { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;
    private AutomaticBackupSettings _settings;
    private AutomaticBackupStatus _status = new(null, false, null);
    private int _disposed;

    public AutomaticSeriesBackup(string filePath, AutomaticBackupSettings settings, bool newlyCreated,
        TimeProvider clock, Action<AutomaticBackupStatus> notify)
        : this(filePath, settings, newlyCreated, clock, notify, null) { }

    internal AutomaticSeriesBackup(string filePath, AutomaticBackupSettings settings, bool newlyCreated,
        TimeProvider clock, Action<AutomaticBackupStatus> notify,
        Func<string, CancellationToken, Task>? copy)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(notify);
        _clock = clock;
        _settings = settings;
        _loop = Task.Run(() => RunAsync(filePath, newlyCreated, notify, copy));
    }

    public Task Ready => _ready.Task;
    public AutomaticBackupStatus Status => Volatile.Read(ref _status);

    public void RequestBoundary()
    {
        if (Volatile.Read(ref _settings).Enabled) { _signals.Writer.TryWrite(Signal.Boundary); }
    }

    public void UpdateSettings(AutomaticBackupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _settings, settings);
        _signals.Writer.TryWrite(Signal.Settings);
    }

    public async Task FinishAsync()
    {
        _signals.Writer.TryWrite(Signal.Close);
        try { await _loop.WaitAsync(s_closeTimeout, _clock).ConfigureAwait(false); }
        catch (TimeoutException) { Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        // Cancellation callbacks and SQLite disposal belong to the background worker.
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await _loop.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }

    private async Task RunAsync(string path, bool newlyCreated, Action<AutomaticBackupStatus> notify,
        Func<string, CancellationToken, Task>? copy)
    {
        var ct = _stop.Token;
        string? observationError = null;
        SqliteConnection? observer = null;
        var needsWalCleanup = false;
        long? backedUpVersion = null;
        long? dirtySince = null;
        var observationSession = 0;
        DateTimeOffset? lastSuccess = null;
        string? failure = null;
        (CopyRequest Request, Task<Attempt> Completion)? inFlight = null;
        var followUp = false;
        var closing = false;

        async Task<long?> ReadVersionAsync()
        {
            try
            {
                observer ??= await SeriesBackupService.OpenReadOnlyAsync(path, ct).ConfigureAwait(false);
                needsWalCleanup = true;
                // data_version is meaningful only across reads on this same connection. It changes for committed
                // writes from other connections, including raw input and audit rows outside the series revision.
                await using var command = observer.CreateCommand();
                command.CommandText = "PRAGMA data_version";
                var version = (long?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                observationError = null;
                return version;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                observationError = "Could not check the series for changes. Check access to the event file.";
                return null;
            }
        }

        async Task ReleaseObserverAsync()
        {
            if (observer is not null)
            {
                await observer.DisposeAsync().ConfigureAwait(false);
                observer = null;
            }
            if (!needsWalCleanup || inFlight is not null) { return; }
            needsWalCleanup = false;
            // SQLite may leave the WAL behind when the last connection was read-only.
            // Open and close a read-write connection after all our readers have finished.
            try
            {
                if (!File.Exists(path + "-wal") && !File.Exists(path + "-shm")) { return; }
                await using var connection = new SqliteConnection(
                    SqliteSeriesFileStore.ConnectionString(path, SqliteOpenMode.ReadWrite));
                await connection.OpenAsync().ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA schema_version";
                await command.ExecuteScalarAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                // Leave SQLite's files intact for recovery if the database is unavailable.
            }
        }

        try
        {
            var wasEnabled = Volatile.Read(ref _settings).Enabled;
            var version = wasEnabled ? await ReadVersionAsync().ConfigureAwait(false) : null;
            var pendingBackup = wasEnabled && version is null;
            if (!newlyCreated) { backedUpVersion = version; }
            using var timer = _clock.CreateTimer(_ => _signals.Writer.TryWrite(Signal.Periodic), null, s_interval, s_interval);
            using var staleTimer = _clock.CreateTimer(_ => _signals.Writer.TryWrite(Signal.StaleCheck), null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var signal = Signal.Started;
            while (!ct.IsCancellationRequested)
            {
                var settings = Volatile.Read(ref _settings);
                if (settings.Enabled && !wasEnabled)
                {
                    // Version counters from different connections cannot be compared.
                    version = await ReadVersionAsync().ConfigureAwait(false);
                    backedUpVersion = version;
                    pendingBackup = true;
                    observationSession++;
                }
                else if (signal != Signal.Started && settings.Enabled
                    && await ReadVersionAsync().ConfigureAwait(false) is { } observed)
                {
                    version = observed;
                }
                wasEnabled = settings.Enabled;
                if (signal == Signal.Close) { closing = true; }
                if (signal == Signal.Finished && inFlight is { } finished)
                {
                    var result = await finished.Completion.ConfigureAwait(false);
                    inFlight = null;
                    failure = result.Error;
                    if (result.Success is { } success)
                    {
                        lastSuccess = success;
                        dirtySince = null;
                        // A commit during copying must still count as dirty, even if the snapshot happened to include it.
                        if (settings.Enabled && finished.Request.Directory == settings.Directory
                            && finished.Request.ObservationSession == observationSession)
                        {
                            backedUpVersion = finished.Request.Version;
                            pendingBackup = finished.Request.Version is null;
                        }
                    }
                }

                // While the observer was closed, committed changes could not be ruled out.
                var dirty = pendingBackup || (newlyCreated && lastSuccess is null)
                    || (version is not null && version != backedUpVersion);
                if (settings.Enabled && dirty)
                {
                    if (dirtySince is null)
                    {
                        dirtySince = _clock.GetTimestamp();
                        staleTimer.Change(s_staleAfter, Timeout.InfiniteTimeSpan);
                    }
                }
                else
                {
                    dirtySince = null;
                    staleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                var requested = signal == Signal.Close || (!closing && signal switch
                {
                    Signal.Boundary => true,
                    Signal.Periodic => dirty,
                    Signal.Settings => dirty || failure is not null,
                    _ => false
                });
                if (settings.Enabled)
                {
                    var request = new CopyRequest(version, observationSession, settings.Directory);
                    if (inFlight is null && (requested || followUp))
                    {
                        followUp = false;
                        needsWalCleanup = true;
                        inFlight = (request, Task.Run(() => CopyAsync(path, request.Directory, copy, ct)));
                    }
                    else if (inFlight is { } running && requested
                        && (signal is Signal.Boundary or Signal.Close || request != running.Request))
                    {
                        followUp = true;
                    }
                }
                else
                {
                    followUp = false;
                    await ReleaseObserverAsync().ConfigureAwait(false);
                }

                var status = new AutomaticBackupStatus(lastSuccess,
                    dirtySince is { } since && _clock.GetElapsedTime(since) >= s_staleAfter,
                    settings.Enabled ? failure ?? observationError : null);
                if (status != Status)
                {
                    Volatile.Write(ref _status, status);
                    notify(status);
                }

                _ready.TrySetResult();
                if (closing && inFlight is null) { break; }
                signal = await _signals.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            _ready.TrySetResult();
            _signals.Writer.TryComplete();
            await ReleaseObserverAsync().ConfigureAwait(false);
            if (inFlight is { } running)
            {
                await running.Completion.ConfigureAwait(false);
                inFlight = null;
                await ReleaseObserverAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<Attempt> CopyAsync(string path, string directory,
        Func<string, CancellationToken, Task>? copy, CancellationToken ct)
    {
        try
        {
            if (copy is null)
            {
                await using var service = new SeriesBackupService(path, new() { DestinationDirectory = directory }, _clock);
                await service.RequestBackupAsync(ct).ConfigureAwait(false);
            }
            else { await copy(directory, ct).ConfigureAwait(false); }
            return new(_clock.GetUtcNow(), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(null, null); }
        catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(null, "Automatic backup failed. Check the backup folder, permissions and free space.");
        }
        finally { _signals.Writer.TryWrite(Signal.Finished); }
    }
}
