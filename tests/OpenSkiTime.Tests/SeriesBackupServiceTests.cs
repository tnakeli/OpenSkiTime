using System.Diagnostics;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// The online backup service must publish verified standalone copies while timing capture keeps running, and must never
// acknowledge a failed copy, replace a file or delete a previous valid backup.
public sealed class SeriesBackupServiceTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ost-bk", Guid.NewGuid().ToString("N")[..6]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private string PathFor(string name) { Directory.CreateDirectory(_root); return Path.Combine(_root, name); }
    private string Destination() { var path = PathFor("b" + Guid.NewGuid().ToString("N")[..4]); Directory.CreateDirectory(path); return path; }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly DateTimeOffset Noon = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static SeriesBackupOptions Options(string destination, int attempts = 3, int delayMs = 2)
        => new(destination, attempts, TimeSpan.FromMilliseconds(delayMs));

    private sealed record Seeded(string Path, Guid ListId, Guid SeriesId);

    // A series with one start list and one saved timing correction (an audit row); the workspace is closed again.
    private async Task<Seeded> SeedAsync(string name)
    {
        var path = PathFor(name);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: timing.Snapshot!.Results[0].CompetitorId, Hundredths: 6001),
            "Synthetic timer", "Synthetic verified time");
        var series = await workspace.ReadAsync();
        await workspace.CloseAsync();
        return new(path, list.Id, series.Id);
    }

    private static RawTimingPacket Packet(Guid session, long sequence)
        => new(session, sequence, Noon.AddSeconds(sequence), "alge-ascii/v1", "Synthetic", "1", [(byte)sequence, 13, 10, 255]);

    // A live capture on an open session. Disposing ends the capture first, so a failing test shows its own error.
    private sealed class Live(ISeriesFileSession session, ITimingStore store, CaptureSession capture) : IAsyncDisposable
    {
        public ISeriesFileSession Session { get; } = session;
        public ITimingStore Store { get; } = store;
        public CaptureSession Capture { get; } = capture;
        public async ValueTask DisposeAsync()
        {
            try { await Store.EndCaptureAsync(Capture.Id, TimingRulesTests.At); }
            catch (SeriesFileException) { } // already ended
            await Session.DisposeAsync();
        }
    }

    private static async Task<Live> CaptureAsync(Seeded seed)
    {
        var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var store = (ITimingStore)session;
        var capture = await store.BeginCaptureAsync(seed.ListId, new("Synthetic", "test", TimingRulesTests.Date),
            "Synthetic operator", TimingRulesTests.At);
        return new(session, store, capture);
    }

    private static async Task<TimingReplayData> ReadBackupAsync(string path, Guid listId)
    {
        await using var opened = await new SqliteSeriesFileStore().OpenAsync(path);
        return await ((ITimingStore)opened).ReadTimingAsync(listId);
    }

    private static void AssertNoSidecars(string path)
    {
        Assert.False(File.Exists(path + "-wal"));
        Assert.False(File.Exists(path + "-shm"));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public async Task BackupIsStandaloneVerifiedAndHoldsDataRawPacketsAndAudit()
    {
        var seed = await SeedAsync("race.ost");
        await using var live = await CaptureAsync(seed);
        var (session, store, capture) = (live.Session, live.Store, live.Capture);
        for (var i = 1; i <= 3; i++) { await store.AppendRawAsync(Packet(capture.Id, i)); }
        var destination = Destination();
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(session, Options(destination), time);

        var result = await service.RequestAsync();

        Assert.Equal(Path.Combine(destination, seed.SeriesId.ToString("N"), $"{seed.SeriesId:N}_20260115T120000000Z.ost"), result.Path);
        Assert.Equal(1, result.Attempts);
        AssertNoSidecars(result.Path);
        var replay = await ReadBackupAsync(result.Path, seed.ListId);
        Assert.Equal(3, replay.Packets.Count);
        Assert.Equal([1L, 2, 3], replay.Packets.Select(x => x.Sequence));
        Assert.Equal([(byte)2, 13, 10, 255], replay.Packets[1].Bytes);
        Assert.Single(replay.Audit);
        Assert.Equal("Synthetic timer", replay.Audit[0].Operator);
        await using var reopened = await new SqliteSeriesFileStore().OpenAsync(result.Path);
        Assert.Equal(seed.SeriesId, (await reopened.ReadAsync()).Id);
        AssertNoSidecars(result.Path);
        // The source keeps capturing normally after the backup.
        await store.AppendRawAsync(Packet(capture.Id, 4));
    }

    [Fact]
    public async Task CaptureStaysDurableAndSnapshotsStayConsistentWhileBackupsRun()
    {
        var seed = await SeedAsync("live.ost");
        await using var live = await CaptureAsync(seed);
        var (session, store, capture) = (live.Session, live.Store, live.Capture);
        var destination = Destination();
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(session, Options(destination, 40, 25), time);
        var acknowledged = 0L;
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 150; i++) { await store.AppendRawAsync(Packet(capture.Id, i)); Interlocked.Exchange(ref acknowledged, i); }
        });
        var backups = new List<(string Path, long Before)>();
        while (!writer.IsCompleted)
        {
            var before = Interlocked.Read(ref acknowledged);
            time.Advance(TimeSpan.FromSeconds(1));
            backups.Add(((await service.RequestAsync()).Path, before));
        }
        await writer;
        time.Advance(TimeSpan.FromSeconds(1));
        var last = await service.RequestAsync();

        Assert.NotEmpty(backups);
        foreach (var (path, before) in backups.Where(x => File.Exists(x.Path)))
        {
            var packets = (await ReadBackupAsync(path, seed.ListId)).Packets;
            // Every packet acknowledged before the request is in the snapshot, and the snapshot is a gapless prefix.
            Assert.True(packets.Count >= before, $"{packets.Count} < {before}");
            Assert.Equal(Enumerable.Range(1, packets.Count).Select(x => (long)x), packets.Select(x => x.Sequence));
        }
        Assert.Equal(150, (await ReadBackupAsync(last.Path, seed.ListId)).Packets.Count);
        Assert.Equal(150, (await ((ITimingStore)session).ReadTimingAsync(seed.ListId)).Packets.Count);
    }

    [Fact]
    public async Task BackupHoldsNeitherCaptureOwnershipNorWriteLockWhileCopying()
    {
        var seed = await SeedAsync("unlocked.ost");
        await using var live = await CaptureAsync(seed);
        var (session, store, capture) = (live.Session, live.Store, live.Capture);
        var inCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new SeriesBackupService(session, Options(Destination()), new ManualTime(Noon), async (_, to, ct) =>
        {
            inCopy.SetResult();
            await release.Task.WaitAsync(ct);
            await File.WriteAllTextAsync(to, "x", ct);
        });
        var request = service.RequestAsync();
        await inCopy.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While the backup is in its I/O phase, capture, reading and the end of capture all complete.
        var work = Task.Run(async () =>
        {
            await store.AppendRawAsync(Packet(capture.Id, 1));
            Assert.Single((await ((ITimingStore)session).ReadTimingAsync(seed.ListId)).Packets);
            await store.EndCaptureAsync(capture.Id, TimingRulesTests.At);
        });
        await work.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(request.IsCompleted);
        release.SetResult();
        await request;
    }

    [Fact]
    public async Task ConcurrentRequestsCoalesceIntoOneFollowUpBackup()
    {
        var seed = await SeedAsync("coalesce.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var copies = 0;
        var inCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(session, Options(Destination()), time, async (from, to, ct) =>
        {
            if (Interlocked.Increment(ref copies) == 1) { inCopy.SetResult(); await release.Task.WaitAsync(ct); }
            await SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true);
        });

        var first = service.RequestAsync();
        await inCopy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(1));
        var followers = Enumerable.Range(0, 5).Select(_ => service.RequestAsync()).ToArray();
        release.SetResult();
        var firstResult = await first;
        var results = await Task.WhenAll(followers);

        Assert.Equal(2, copies);
        Assert.All(results, r => Assert.Equal(results[0].Path, r.Path));
        Assert.NotEqual(firstResult.Path, results[0].Path);
        Assert.Equal(2, Directory.EnumerateFiles(Path.GetDirectoryName(firstResult.Path)!, "*.ost").Count());
        // Idle again: a later request starts a new job.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotEqual(results[0].Path, (await service.RequestAsync()).Path);
        Assert.Equal(3, copies);
    }

    [Fact]
    public async Task CancellingARequestStopsOnlyThatWaitAndDisposingCancelsTheJobWithoutPublishing()
    {
        var seed = await SeedAsync("cancel.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var inCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var destination = Destination();
        var service = new SeriesBackupService(session, Options(destination), new ManualTime(Noon), async (_, _, ct) =>
        {
            inCopy.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        using var cancel = new CancellationTokenSource();
        var impatient = service.RequestAsync(cancel.Token);
        var patient = service.RequestAsync();
        await inCopy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        Assert.False(patient.IsCompleted);

        await service.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient);
        Assert.DoesNotContain(Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories), x => x.EndsWith(".ost", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.RequestAsync());
    }

    [Fact]
    public async Task FailedCopiesAreNeverAcknowledgedAndKeepEarlierValidBackups()
    {
        var seed = await SeedAsync("failing.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var destination = Destination();
        var time = new ManualTime(Noon);
        var failure = (Exception?)null;
        var calls = 0;
        await using var service = new SeriesBackupService(session, Options(destination, 3), time, (from, to, ct) =>
        {
            Interlocked.Increment(ref calls);
            return failure is { } ex ? Task.FromException(ex) : SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true);
        });
        var good = await service.RequestAsync();
        var before = File.ReadAllBytes(good.Path);
        calls = 0;

        foreach (var error in new Exception[] { new IOException("There is not enough space on the disk."),
            new IOException("The process cannot access the file because it is being used by another process."),
            new UnauthorizedAccessException("Access denied.") })
        {
            failure = error; calls = 0;
            time.Advance(TimeSpan.FromHours(30)); // even when the older backup would fall out of retention
            await Assert.ThrowsAsync<SeriesFileException>(() => service.RequestAsync());
            Assert.Equal(error is IOException ? 3 : 1, calls); // I/O failures retry up to the bound; permission errors do not
            Assert.Equal([good.Path, good.Path + ".owner"], Directory.EnumerateFiles(Path.GetDirectoryName(good.Path)!).Order());
            Assert.Equal(before, File.ReadAllBytes(good.Path));
        }
        Assert.Same(good, service.LastResult);
    }

    [Fact]
    public async Task MissingOrUnusableDestinationFailsWithoutCreatingFiles()
    {
        var seed = await SeedAsync("destination.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var missing = PathFor("not-created");
        await using (var service = new SeriesBackupService(session, Options(missing), new ManualTime(Noon)))
        {
            await Assert.ThrowsAsync<SeriesFileException>(() => service.RequestAsync());
        }
        Assert.False(Directory.Exists(missing));

        var file = PathFor("a-file");
        await File.WriteAllTextAsync(file, "not a folder");
        await using (var service = new SeriesBackupService(session, Options(file), new ManualTime(Noon)))
        {
            await Assert.ThrowsAsync<SeriesFileException>(() => service.RequestAsync());
        }
        Assert.Equal("not a folder", await File.ReadAllTextAsync(file));

        // A series folder name taken by a file (a locked-down destination) fails too.
        var blocked = Destination();
        await File.WriteAllTextAsync(Path.Combine(blocked, seed.SeriesId.ToString("N")), "occupied");
        await using (var service = new SeriesBackupService(session, Options(blocked), new ManualTime(Noon)))
        {
            await Assert.ThrowsAsync<SeriesFileException>(() => service.RequestAsync());
        }
    }

    [Fact]
    public async Task BusyDatabaseIsRetriedWithinTheBoundAndOtherFailuresAreNot()
    {
        var seed = await SeedAsync("busy.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var calls = 0;
        var busyUntil = 2;
        await using var service = new SeriesBackupService(session, Options(Destination(), 3), new ManualTime(Noon), (from, to, ct) =>
            ++calls <= busyUntil ? Task.FromException(new SqliteException("database is locked", 5))
                : SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true));

        var result = await service.RequestAsync();
        Assert.Equal(3, result.Attempts);
        Assert.Equal(3, calls);

        calls = 0; busyUntil = int.MaxValue;
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => service.RequestAsync());
        Assert.Equal(3, calls);
        Assert.Contains("busy", error.Message, StringComparison.OrdinalIgnoreCase);

        // A damaged copy is reported at once and never published.
        await using var verifying = new SeriesBackupService(session, Options(Destination(), 3), new ManualTime(Noon), (_, _, _) =>
        { calls++; throw new SeriesFileException("The event series database failed its integrity check."); });
        calls = 0;
        await Assert.ThrowsAsync<SeriesFileException>(() => verifying.RequestAsync());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NeverOverwritesExistingFilesAndRetentionLeavesManualAndOtherSeriesFilesAlone()
    {
        var seed = await SeedAsync("names.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var destination = Destination();
        var folder = Path.Combine(destination, seed.SeriesId.ToString("N"));
        Directory.CreateDirectory(folder);
        // Occupy the exact name the next backup would use, and add files retention must not touch.
        var occupied = Path.Combine(folder, $"{seed.SeriesId:N}_20260115T120000000Z.ost");
        var manual = Path.Combine(folder, "manual-before-race.ost");
        var foreign = Path.Combine(folder, $"{Guid.NewGuid():N}_20200101T000000000Z.ost");
        var sibling = Path.Combine(destination, "other-series-copy.ost");
        foreach (var file in new[] { occupied, manual, foreign, sibling }) { await File.WriteAllTextAsync(file, "keep " + Path.GetFileName(file)); }
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(session, Options(destination), time);

        var first = await service.RequestAsync();
        Assert.EndsWith("_20260115T120000000Z-2.ost", first.Path, StringComparison.Ordinal);
        Assert.Equal("keep " + Path.GetFileName(occupied), await File.ReadAllTextAsync(occupied));

        // Many later backups rotate this series' own files only.
        for (var i = 0; i < 40; i++) { time.Advance(TimeSpan.FromHours(2)); await service.RequestAsync(); }
        foreach (var file in new[] { manual, foreign, sibling }) { Assert.Equal("keep " + Path.GetFileName(file), await File.ReadAllTextAsync(file)); }
        var own = Directory.EnumerateFiles(folder, $"{seed.SeriesId:N}_*.ost").Select(Path.GetFileName).Order().ToArray();
        Assert.Equal(13, own.Length); // 12 kept plus the manual file named like a backup
        Assert.Contains(Path.GetFileName(service.LastResult!.Path), own);
        Assert.Contains(Path.GetFileName(occupied), own); // a manual file named like a backup is never pruned
    }

    [Fact]
    public async Task ABackupIsNeverPrunedAfterTheClockMovesBackward()
    {
        var seed = await SeedAsync("skew.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var destination = Destination();
        var time = new ManualTime(Noon.AddDays(2));
        await using var service = new SeriesBackupService(session, Options(destination), time);
        for (var i = 0; i < 14; i++) { time.Advance(TimeSpan.FromMinutes(1)); await service.RequestAsync(); }

        time.Advance(TimeSpan.FromDays(-2)); // the clock is corrected: all twelve+ existing backups are now in the future
        var result = await service.RequestAsync();

        Assert.True(File.Exists(result.Path));
        Assert.DoesNotContain(result.Path, result.Pruned);
        await using var reopened = await new SqliteSeriesFileStore().OpenAsync(result.Path);
        Assert.Equal(seed.SeriesId, (await reopened.ReadAsync()).Id);
    }

    [Fact]
    public async Task RetentionNeverDeletesTheSourceFile()
    {
        var seed = await SeedAsync("source.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var folder = Path.Combine(Destination(), seed.SeriesId.ToString("N"));
        Directory.CreateDirectory(folder);
        // A live series file stored in the backup folder under a backup-like name, marked as owned, must still survive.
        var live = Path.Combine(folder, $"{seed.SeriesId:N}_20200101T000000000Z.ost");
        File.Copy(seed.Path, live);
        var info = new FileInfo(live); // a marker that matches the file exactly
        await File.WriteAllTextAsync(live + ".owner", FormattableString.Invariant($"{info.Length}|{info.CreationTimeUtc.Ticks}|{info.LastWriteTimeUtc.Ticks}"));
        await using var inFolder = await new SqliteSeriesFileStore().OpenAsync(live);
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(inFolder, Options(Path.GetDirectoryName(folder)!), time);
        for (var i = 0; i < 14; i++) { time.Advance(TimeSpan.FromDays(2)); await service.RequestAsync(); }
        Assert.True(File.Exists(live));
    }

    [Fact]
    public async Task FailureAfterPublicationNeitherRetriesNorFailsTheRequest()
    {
        var seed = await SeedAsync("post.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var destination = Destination();
        var calls = 0;
        await using var service = new SeriesBackupService(session, Options(destination, 3), new ManualTime(Noon), (from, to, ct) =>
        {
            calls++;
            Directory.CreateDirectory(to + ".owner"); // the ownership marker cannot be written
            return SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true);
        });

        var result = await service.RequestAsync();

        Assert.Equal(1, calls);
        Assert.True(File.Exists(result.Path));
        Assert.Empty(result.Pruned);
    }

    [Fact]
    public async Task ProductionCopyPublishesNothingWhenCancelledOrWhenTheDestinationIsGone()
    {
        var seed = await SeedAsync("production.ost");
        var target = Path.Combine(Destination(), "copy.ost");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, target, cancelled.Token, verify: true, online: true));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!));

        var gone = Path.Combine(PathFor("vanished"), "missing", "copy.ost");
        await Assert.ThrowsAnyAsync<Exception>(() => SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, gone, CancellationToken.None, verify: true, online: true));
        Assert.False(File.Exists(gone));
    }

    [Fact]
    public async Task AManualFileRestoredUnderADeletedBackupsNameSurvivesRotationDespiteTheStaleMarker()
    {
        var seed = await SeedAsync("stale.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var time = new ManualTime(Noon);
        await using var service = new SeriesBackupService(session, Options(Destination()), time);
        var first = await service.RequestAsync();
        var marker = await File.ReadAllTextAsync(first.Path + ".owner");
        Assert.NotEmpty(marker);

        // The operator deletes the backup, keeps its marker and later restores a manual copy under the same name.
        File.Delete(first.Path);
        await File.WriteAllTextAsync(first.Path, "manual copy of an older race");
        for (var i = 0; i < 20; i++) { time.Advance(TimeSpan.FromDays(2)); await service.RequestAsync(); }

        Assert.Equal("manual copy of an older race", await File.ReadAllTextAsync(first.Path));
        Assert.DoesNotContain(first.Path, service.LastResult!.Pruned);
    }

    [Fact]
    public async Task ReplacedSourceFileIsBackedUpUnderItsOwnSeriesNotTheCachedOne()
    {
        var one = await SeedAsync("first.ost");
        var two = await SeedAsync("second.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(one.Path);
        var destination = Destination();
        await using var service = new SeriesBackupService(session, Options(destination), new ManualTime(Noon));
        var before = await service.RequestAsync();
        Assert.Contains(one.SeriesId.ToString("N"), before.Path, StringComparison.Ordinal);

        File.Copy(two.Path, one.Path, overwrite: true); // a restore replaces the file under the same path
        var after = await service.RequestAsync();

        Assert.Equal(Path.Combine(destination, two.SeriesId.ToString("N")), Path.GetDirectoryName(after.Path));
        Assert.Single(Directory.GetFiles(Path.Combine(destination, one.SeriesId.ToString("N")), "*.ost"));
    }

    [Fact]
    public async Task SnapshotOfAnotherSeriesIsNeverPublished()
    {
        var seed = await SeedAsync("mismatch.ost");
        var folder = Destination();
        var target = Path.Combine(folder, "copy.ost");
        await Assert.ThrowsAsync<SeriesFileException>(() => SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, target, CancellationToken.None, verify: true, online: true,
            beforePublish: async (temporary, ct) =>
            {
                if (await SqliteSeriesFileStore.ReadSeriesIdAsync(temporary, ct) != Guid.NewGuid()) { throw new SeriesFileException("other series"); }
            }));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task BusyOrTransientFirstIdentityReadIsRetried()
    {
        var seed = await SeedAsync("identity.ost");
        await using var session = await new SqliteSeriesFileStore().OpenAsync(seed.Path);
        var reads = 0;
        await using var service = new SeriesBackupService(session, Options(Destination(), 3), new ManualTime(Noon), null,
            (path, ct) => ++reads switch
            {
                1 => Task.FromException<Guid>(new SqliteException("database is locked", 5)),
                2 => Task.FromException<Guid>(new IOException("transient")),
                _ => SqliteSeriesFileStore.ReadSeriesIdAsync(path, ct),
            });

        var result = await service.RequestAsync();

        Assert.Equal(3, result.Attempts);
        Assert.True(File.Exists(result.Path));
    }

    [Fact]
    public async Task ProductionCopyToALockedDestinationOrFailingStoragePublishesNothingAndKeepsEarlierBackups()
    {
        var seed = await SeedAsync("locked.ost");
        var folder = Destination();
        var earlier = Path.Combine(folder, "earlier.ost");
        await SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, earlier, CancellationToken.None, verify: true, online: true);
        var before = await File.ReadAllBytesAsync(earlier);

        // A destination name held open by another process cannot be published over.
        var locked = Path.Combine(folder, "locked.ost");
        await using (new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, locked, CancellationToken.None, verify: true, online: true));
        }

        // Storage fails after the temporary copy exists (as a full disk does when the copy is finalised).
        var full = Path.Combine(folder, "full.ost");
        await Assert.ThrowsAsync<IOException>(() => SqliteSeriesFileStore.CopyDatabaseAsync(seed.Path, full, CancellationToken.None, verify: true, online: true,
            beforePublish: (temporary, _) =>
            {
                Assert.True(new FileInfo(temporary).Length > 0);
                throw new IOException("There is not enough space on the disk.");
            }));

        Assert.False(File.Exists(full));
        Assert.Equal([earlier, locked], Directory.EnumerateFiles(folder).Order());
        Assert.Equal(before, await File.ReadAllBytesAsync(earlier));
    }

    [Fact]
    public async Task EachSeriesGetsItsOwnFolderAndRetention()
    {
        var one = await SeedAsync("one.ost");
        var two = await SeedAsync("two.ost");
        await using var a = await new SqliteSeriesFileStore().OpenAsync(one.Path);
        await using var b = await new SqliteSeriesFileStore().OpenAsync(two.Path);
        var destination = Destination();
        var time = new ManualTime(Noon);
        await using var first = new SeriesBackupService(a, Options(destination), time);
        await using var second = new SeriesBackupService(b, Options(destination), time);
        for (var i = 0; i < 14; i++) { time.Advance(TimeSpan.FromMinutes(1)); await first.RequestAsync(); }
        var other = await second.RequestAsync();

        Assert.NotEqual(one.SeriesId, two.SeriesId);
        Assert.Equal(12, Directory.GetFiles(Path.Combine(destination, one.SeriesId.ToString("N")), "*.ost").Length);
        Assert.Equal([other.Path], Directory.GetFiles(Path.Combine(destination, two.SeriesId.ToString("N")), "*.ost"));
    }

    [Fact]
    public void DefaultDestinationIsTheLocalApplicationDataBackupsFolder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime", "Backups");
        Assert.Equal(expected, SeriesBackupService.DefaultRoot());
    }

    private static DateTimeOffset[] Hourly(int count, DateTimeOffset newest) => Enumerable.Range(0, count).Select(i => newest.AddHours(-i)).ToArray();
    private static DateTimeOffset[] Prune(DateTimeOffset[] backups, DateTimeOffset now) => SeriesBackupRetention.Prune(backups, x => x, now).ToArray();

    [Fact]
    public void RetentionKeepsTheUnionOfTheTwelveNewestAndOnePerHourForTwentyFourHours()
    {
        // Thirty hourly backups: the last 24 hours (hours -23..0) are kept, the older six pruned.
        var hourly = Hourly(30, Noon);
        var pruned = Prune(hourly, Noon);
        Assert.Equal(hourly.Skip(24), pruned.OrderByDescending(x => x));

        // Backups every five minutes: the 12 newest cover an hour; each earlier hour keeps its newest one.
        var dense = Enumerable.Range(0, 24 * 12).Select(i => Noon.AddMinutes(-5 * i)).ToArray();
        var kept = dense.Except(Prune(dense, Noon)).ToArray();
        Assert.Contains(Noon, kept);
        Assert.Equal(dense.Take(12), kept.Take(12));
        var olderHours = kept.Skip(12).Select(x => x.Ticks / TimeSpan.TicksPerHour).ToArray();
        Assert.Equal(olderHours.Length, olderHours.Distinct().Count());
        Assert.Equal(35, kept.Length); // 12 newest plus the newest of each of the 23 older hourly buckets in the window
    }

    [Fact]
    public void RetentionEdgeCases()
    {
        Assert.Empty(Prune([], Noon));
        Assert.Empty(Prune([Noon], Noon));
        // Twelve or fewer are all kept, however old.
        var old = Enumerable.Range(0, 12).Select(i => Noon.AddDays(-100).AddMinutes(i)).ToArray();
        Assert.Empty(Prune(old, Noon));
        // Thirteen old backups outside the window: exactly the oldest is pruned.
        var thirteen = Enumerable.Range(0, 13).Select(i => Noon.AddDays(-100).AddMinutes(i)).ToArray();
        Assert.Equal([thirteen[0]], Prune(thirteen, Noon));
        // The newest is kept even when everything else is old.
        var allOld = Enumerable.Range(0, 20).Select(i => Noon.AddDays(-30).AddHours(i)).ToArray();
        Assert.DoesNotContain(allOld.Max(), Prune(allOld, Noon));
        // The 24-hour window is exclusive at its start: a backup exactly 24 hours old is outside, one second newer inside.
        var recent = Enumerable.Range(0, 12).Select(i => Noon.AddMinutes(-i)).ToArray();
        var boundary = recent.Append(Noon.AddHours(-24)).Append(Noon.AddHours(-24).AddSeconds(1)).ToArray();
        Assert.Equal([Noon.AddHours(-24)], Prune(boundary, Noon));
        // Two backups in one hour: only the newer survives outside the 12 newest.
        var hour = Noon.AddHours(-20);
        var same = Hourly(14, Noon).Concat([hour, hour.AddMinutes(30)]).ToArray();
        var result = Prune(same, Noon);
        Assert.Equal([hour], result);
        // Future-dated names (clock moved back) never count towards the hourly window but never delete the newest valid copy.
        var skewed = Hourly(14, Noon).Append(Noon.AddHours(5)).ToArray();
        Assert.DoesNotContain(Noon.AddHours(5), Prune(skewed, Noon));
        // A tie keeps the later list entry.
        var tie = Enumerable.Range(0, 13).Select(_ => Noon.AddDays(-50)).ToArray();
        Assert.Single(SeriesBackupRetention.Prune(Enumerable.Range(0, 13).ToArray(), _ => Noon.AddDays(-50), Noon), 0);
        Assert.Single(Prune(tie, Noon));
    }

    [Fact]
    public void OnlyExactBackupNamesOfTheSameSeriesAreRecognised()
    {
        var id = Guid.NewGuid();
        Assert.True(SeriesBackupService.TryParseName($"{id:N}_20260115T120000123Z.ost", id, out var at, out var sequence));
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 12, 0, 0, 123, TimeSpan.Zero), at);
        Assert.Equal(1, sequence);
        Assert.True(SeriesBackupService.TryParseName($"{id:N}_20260115T120000123Z-7.ost", id, out _, out sequence));
        Assert.Equal(7, sequence);
        foreach (var name in new[] { "manual.ost", $"{id:N}_20260115T120000123Z.ost.bak", $"{id:N}_20260115T120000123Z.tmp", $".{id:N}_20260115T120000123Z.ost",
            $"{id:N}_20261345T120000123Z.ost", $"{Guid.NewGuid():N}_20260115T120000123Z.ost", $"x{id:N}_20260115T120000123Z.ost" })
        { Assert.False(SeriesBackupService.TryParseName(name, id, out _, out _), name); }
    }

    // Reports capture acknowledgement latency with and without online backups. It asserts durability and that backups happened,
    // not a latency bound: any regression is reported as measured.
    [Fact]
    public async Task MeasuresCaptureAcknowledgementLatencyWithAndWithoutConcurrentBackups()
    {
        var seed = await SeedAsync("latency.ost");
        await using var live = await CaptureAsync(seed);
        var (session, store, capture) = (live.Session, live.Store, live.Capture);
        var payload = new byte[2048];
        long next = 0;
        // A realistic history makes each backup copy real data.
        for (var i = 0; i < 600; i++) { next++; await store.AppendRawAsync(Packet(capture.Id, next) with { Bytes = payload }); }

        var acks = new List<(long Start, long End)>(); // timed acknowledgements, on the Stopwatch clock
        async Task<double[]> MeasureAsync(int count)
        {
            var times = new double[count];
            for (var i = 0; i < count; i++)
            {
                next++;
                var started = Stopwatch.GetTimestamp();
                await store.AppendRawAsync(Packet(capture.Id, next) with { Bytes = payload });
                times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                acks.Add((started, Stopwatch.GetTimestamp()));
            }
            return times;
        }

        await MeasureAsync(50); // warm-up
        var baseline = await MeasureAsync(300);
        acks.Clear();
        var destination = Destination();
        var copies = new List<(long Start, long End)>(); // the real SQLite copy intervals, on the same clock
        var firstCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new SeriesBackupService(session, Options(destination, 40, 25), null, async (from, to, ct) =>
        {
            var started = Stopwatch.GetTimestamp();
            firstCopy.TrySetResult();
            try { await SqliteSeriesFileStore.CopyDatabaseAsync(from, to, ct, verify: true, online: true); }
            finally { lock (copies) { copies.Add((started, Stopwatch.GetTimestamp())); } }
        });
        var completed = 0;
        using var stop = new CancellationTokenSource();
        var backups = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested) { await service.RequestAsync(); Interlocked.Increment(ref completed); }
        });
        await firstCopy.Task; // measure only once a backup is copying
        double[] during;
        try { during = await MeasureAsync(300); }
        finally { await stop.CancelAsync(); }
        await backups;
        var final = await service.RequestAsync();
        (long Start, long End)[] copySnapshot;
        lock (copies) { copySnapshot = [.. copies]; }
        var overlapping = acks.Count(a => copySnapshot.Any(c => a.Start < c.End && c.Start < a.End));

        output.WriteLine($"Capture acknowledgement latency, {baseline.Length} packets of {payload.Length} bytes, {completed} online backups completed concurrently.");
        output.WriteLine($"  baseline : {Describe(baseline)}");
        output.WriteLine($"  backups  : {Describe(during)}");
        output.WriteLine($"  {overlapping} of {acks.Count} timed acknowledgements overlapped one of {copySnapshot.Length} copy intervals.");
        output.WriteLine(FormattableString.Invariant($"  median change {Percentile(during, 50) - Percentile(baseline, 50):+0.00;-0.00} ms, p95 change {Percentile(during, 95) - Percentile(baseline, 95):+0.00;-0.00} ms, max change {during.Max() - baseline.Max():+0.00;-0.00} ms"));
        Assert.True(completed >= 1, "At least one backup should have completed while capture was running.");
        Assert.True(overlapping >= 1, "At least one measured acknowledgement should overlap an online copy.");
        Assert.Equal(next, (await ReadBackupAsync(final.Path, seed.ListId)).Packets.Count);
        Assert.Equal(next, (await ((ITimingStore)session).ReadTimingAsync(seed.ListId)).Packets.Count);
    }

    private static double Percentile(double[] values, int percent)
    {
        var sorted = values.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(percent / 100.0 * sorted.Length) - 1)];
    }

    private static string Describe(double[] values)
        => FormattableString.Invariant($"median {Percentile(values, 50):0.00} ms, p95 {Percentile(values, 95):0.00} ms, p99 {Percentile(values, 99):0.00} ms, max {values.Max():0.00} ms");
}
