using System.Collections.Concurrent;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;
using Xunit;
using static OpenSkiTime.Tests.BackupFixture;

namespace OpenSkiTime.Tests;

public sealed class AutomaticSeriesBackupTests : IDisposable
{
    private readonly BackupFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task UnchangedSeriesSkipsPeriodicCopiesAndNeverBecomesOverdue()
    {
        var path = _folder.PathFor("untouched.ost");
        await SeedAsync(path);
        var clock = new BackupClock();
        var statuses = new ConcurrentQueue<AutomaticBackupStatus>();
        var requests = 0;
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            statuses.Enqueue, (_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.CompletedTask;
            });
        await Within(backup.Ready);
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5));
        await Within(backup.FinishAsync());

        Assert.Equal(1, requests); // the close boundary only
        Assert.All(statuses, status => Assert.False(status.IsStale));
        Assert.Equal(T0.AddMinutes(15), backup.Status.LastSuccess);
    }

    [Fact]
    public async Task RawCommitSchedulesAtFiveMinutesAndBecomesOverdueTenMinutesAfterDetection()
    {
        var path = _folder.PathFor("timing.ost");
        var list = await SeedAsync(path);
        var (session, store, capture) = await BeginCaptureAsync(path, list.Id);
        await using var opened = session;
        await using var captureScope = new EndCaptureOnDispose(store, capture);
        var clock = new BackupClock();
        var statuses = Channel.CreateUnbounded<AutomaticBackupStatus>();
        var attempts = new ConcurrentQueue<string>();
        var validFolder = _folder.Backups;
        var badFolder = _folder.PathFor("unusable");
        File.WriteAllText(badFolder, "This path is a file.");
        using var backup = new AutomaticSeriesBackup(path, new(true, badFolder), false, clock,
            status => statuses.Writer.TryWrite(status), async (destination, ct) =>
            {
                attempts.Enqueue(destination);
                await using var service = new SeriesBackupService(path, new()
                { DestinationDirectory = destination, MaxAttempts = 1 }, clock);
                await service.RequestBackupAsync(ct);
            });

        await Within(backup.Ready);
        await Within(store.AppendRawAsync(TimingRulesTests.Packet(capture, 1, "malformed\r")));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(attempts);
        clock.Advance(TimeSpan.FromMinutes(1));
        var failed = await UntilAsync(statuses.Reader, status => status.Error is not null);
        Assert.Null(failed.LastSuccess);
        Assert.False(failed.IsStale);
        Assert.Equal(badFolder, Assert.Single(attempts));

        clock.Advance(TimeSpan.FromMinutes(10));
        var stale = await UntilAsync(statuses.Reader, status => status.IsStale);
        Assert.NotNull(stale.Error);
        backup.UpdateSettings(new(true, validFolder));
        var recovered = await UntilAsync(statuses.Reader, status => status.LastSuccess is not null);
        Assert.Equal(T0.AddMinutes(15), recovered.LastSuccess);
        Assert.False(recovered.IsStale);
        Assert.Null(recovered.Error);

        var restored = Assert.Single(Backups(validFolder));
        await using var copy = await new SqliteSeriesFileStore().OpenAsync(restored);
        var replay = await ((ITimingStore)copy).ReadTimingAsync(list.Id);
        Assert.Single(replay.Packets);
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5));
        await Within(backup.FinishAsync());
        Assert.Equal(2, attempts.Count(destination => destination == validFolder)); // recovery and close only
    }

    [Fact]
    public async Task FirstEnableFailureRetriesAndBecomesOverdueUntilBackupSucceeds()
    {
        var path = _folder.PathFor("disabled.ost");
        await SeedAsync(path);
        var clock = new BackupClock();
        var statuses = Channel.CreateUnbounded<AutomaticBackupStatus>();
        var retries = Channel.CreateUnbounded<string>();
        var invalidFolder = _folder.PathFor("invalid");
        using var backup = new AutomaticSeriesBackup(path, new(false, _folder.Backups), false, clock,
            status => statuses.Writer.TryWrite(status), (destination, _) =>
            {
                retries.Writer.TryWrite(destination);
                if (destination == invalidFolder) { throw new IOException("Synthetic copy failure"); }
                return Task.CompletedTask;
            });
        await Within(backup.Ready);
        clock.Advance(TimeSpan.FromMinutes(10));
        await ExecuteAsync(path, "UPDATE Series SET Location = 'Changed while disabled'");
        backup.UpdateSettings(new(true, invalidFolder));
        var failed = await UntilAsync(statuses.Reader, status => status.Error is not null);
        Assert.Equal(invalidFolder, await Within(retries.Reader.ReadAsync().AsTask()));
        Assert.False(failed.IsStale);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(invalidFolder, await Within(retries.Reader.ReadAsync().AsTask()));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(backup.Status.IsStale);
        clock.Advance(TimeSpan.FromMinutes(1));
        var overdue = await UntilAsync(statuses.Reader, status => status.IsStale);
        Assert.NotNull(overdue.Error);
        Assert.Null(overdue.LastSuccess);

        backup.UpdateSettings(new(true, _folder.Backups));
        var saved = await UntilAsync(statuses.Reader, status => status.LastSuccess.HasValue);
        Assert.Equal(T0.AddMinutes(20), saved.LastSuccess);
        Assert.Null(saved.Error);
        Assert.False(saved.IsStale);
        await Within(backup.FinishAsync());
        Assert.False(backup.Status.IsStale);
    }

    [Fact]
    public async Task FailedInitialObservationDoesNotAdoptLaterCommitsAsTheBaseline()
    {
        var path = _folder.PathFor("unavailable.ost");
        var clock = new BackupClock();
        var statuses = Channel.CreateUnbounded<AutomaticBackupStatus>();
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            status => statuses.Writer.TryWrite(status));
        await Within(backup.Ready);
        await UntilAsync(statuses.Reader, status => status.Error is not null);
        await SeedAsync(path);
        await ExecuteAsync(path, "UPDATE Series SET Location = 'Committed after failed observation'");

        clock.Advance(TimeSpan.FromMinutes(5));
        var saved = await UntilAsync(statuses.Reader, status => status.LastSuccess.HasValue);
        Assert.Equal(T0.AddMinutes(5), saved.LastSuccess);
        Assert.Null(saved.Error);
        var copyPath = Assert.Single(Backups(_folder.Backups));
        await using var restored = await new SqliteSeriesFileStore().OpenAsync(copyPath);
        Assert.Equal("Committed after failed observation", (await restored.ReadAsync()).Values.Location);
        await Within(backup.FinishAsync());
    }

    [Fact]
    public async Task DisablingBackupsReleasesTheObserverAndCheckpointsCommittedChanges()
    {
        var path = _folder.PathFor("disable-after-edit.ost");
        await SeedAsync(path);
        var clock = new BackupClock();
        var statuses = Channel.CreateUnbounded<AutomaticBackupStatus>();
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            status => statuses.Writer.TryWrite(status), (_, _) => throw new IOException("Synthetic copy failure"));
        await Within(backup.Ready);
        await ExecuteAsync(path, "UPDATE Series SET Location = 'Committed before disabling'");
        backup.RequestBoundary();
        await UntilAsync(statuses.Reader, status => status.Error is not null);
        backup.UpdateSettings(new(false, _folder.Backups));
        await UntilAsync(statuses.Reader, status => status.Error is null);

        Assert.False(File.Exists(path + "-wal"));
        Assert.False(File.Exists(path + "-shm"));
        var portable = _folder.PathFor("portable.ost");
        File.Copy(path, portable);
        await using var restored = await new SqliteSeriesFileStore().OpenAsync(portable);
        Assert.Equal("Committed before disabling", (await restored.ReadAsync()).Values.Location);
        await Within(backup.FinishAsync());
    }

    [Fact]
    public async Task OverdueDeadlineStartsWithTheFirstDetectedChangeAfterAnIdlePeriod()
    {
        var path = _folder.PathFor("stale-deadline.ost");
        await SeedAsync(path);
        var clock = new BackupClock();
        var statuses = Channel.CreateUnbounded<AutomaticBackupStatus>();
        var attempts = 0;
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            status => statuses.Writer.TryWrite(status), (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) > 1) { throw new IOException("Synthetic copy failure"); }
                return Task.CompletedTask;
            });
        await Within(backup.Ready);
        clock.Advance(TimeSpan.FromMinutes(12));
        backup.RequestBoundary();
        var saved = await UntilAsync(statuses.Reader, status => status.LastSuccess.HasValue);
        Assert.Equal(T0.AddMinutes(12), saved.LastSuccess);
        clock.Advance(TimeSpan.FromMinutes(11));
        await ExecuteAsync(path, "UPDATE Series SET Location = 'Changed course'");

        backup.RequestBoundary();
        var failed = await UntilAsync(statuses.Reader, status => status.Error is not null);
        Assert.False(failed.IsStale);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.False(backup.Status.IsStale);
        clock.Advance(TimeSpan.FromMinutes(1));
        var overdue = await UntilAsync(statuses.Reader, status => status.IsStale);
        Assert.Equal(T0.AddMinutes(12), overdue.LastSuccess);
        await Within(backup.FinishAsync());
    }

    [Fact]
    public async Task OverlappingBoundariesAndCloseShareOneFollowUpWhileCaptureContinues()
    {
        var path = _folder.PathFor("boundaries.ost");
        var list = await SeedAsync(path);
        var (session, store, capture) = await BeginCaptureAsync(path, list.Id);
        await using var opened = session;
        await using var captureScope = new EndCaptureOnDispose(store, capture);
        var clock = new BackupClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = 0;
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            _ => { }, async (_, ct) =>
            {
                if (Interlocked.Increment(ref copies) == 1)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
            });
        await Within(backup.Ready);

        backup.RequestBoundary(); // run transition
        await Within(started.Task);
        await Within(store.AppendRawAsync(TimingRulesTests.Packet(capture, 1, "malformed\r")));
        backup.RequestBoundary(); // results approval
        backup.RequestBoundary(); // timing report approval
        var finished = backup.FinishAsync(); // series close
        Assert.False(finished.IsCompleted);
        Assert.Equal(1, copies);
        release.SetResult();
        await Within(finished);

        Assert.Equal(2, copies);
        Assert.Single((await store.ReadTimingAsync(list.Id)).Packets);
    }

    [Fact]
    public async Task CloseStopsWaitingAtItsDeadlineAndCancelsPendingCopies()
    {
        var path = _folder.PathFor("deadline.ost");
        await SeedAsync(path);
        var clock = new BackupClock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copies = 0;
        using var backup = new AutomaticSeriesBackup(path, new(true, _folder.Backups), false, clock,
            _ => { }, async (_, ct) =>
            {
                Interlocked.Increment(ref copies);
                using var observed = ct.Register(() => canceled.TrySetResult());
                started.TrySetResult();
                await release.Task;
            });
        await Within(backup.Ready);
        backup.RequestBoundary();
        await Within(started.Task);

        try
        {
            var finished = backup.FinishAsync();
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.False(finished.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Within(finished);
            await Within(canceled.Task);
            Assert.Equal(1, copies);
        }
        finally { release.TrySetResult(); }
    }

    private static async Task<AutomaticBackupStatus> UntilAsync(ChannelReader<AutomaticBackupStatus> reader,
        Func<AutomaticBackupStatus, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (true)
        {
            var status = await reader.ReadAsync(timeout.Token);
            if (predicate(status)) { return status; }
        }
    }

    private sealed class BackupClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ClockTimer> _timers = [];
        private long _ticks;

        public override DateTimeOffset GetUtcNow() => T0.AddTicks(GetTimestamp());
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ClockTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            ClockTimer[] due;
            lock (_gate)
            {
                var now = Interlocked.Add(ref _ticks, by.Ticks);
                due = _timers.Where(timer => timer.Due <= now).ToArray();
                foreach (var timer in due)
                {
                    if (timer.Period == Timeout.InfiniteTimeSpan) { _timers.Remove(timer); }
                    else { timer.Due = now + timer.Period.Ticks; }
                }
            }
            foreach (var timer in due) { timer.Fire(); }
        }

        private sealed class ClockTimer(BackupClock owner, Action callback) : ITimer
        {
            public long Due { get; set; }
            public TimeSpan Period { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    owner._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = owner.GetTimestamp() + dueTime.Ticks;
                        Period = period;
                        owner._timers.Add(this);
                    }
                }
                return true;
            }

            public void Fire() => callback();
            public void Dispose() { lock (owner._gate) { owner._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
