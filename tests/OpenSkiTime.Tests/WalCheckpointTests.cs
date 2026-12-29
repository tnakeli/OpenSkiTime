using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace OpenSkiTime.Tests;

/// <summary>
/// Fast deterministic WAL checkpoint behavior used by docs/sqlite-wal-checkpoint-investigation.md. Each test writes a
/// few thousand synthetic rows and does not depend on timing or a wall-clock cadence.
/// </summary>
public class WalCheckpointTests
{
    private const int AutoCheckpointPages = 1000;
    private readonly ITestOutputHelper _output;

    public WalCheckpointTests(ITestOutputHelper output) => _output = output;

    private static long FramesOf(long bytes) => bytes / (WalCheckpointLab.PageSize + 24);

    [Fact]
    public void DefaultAutoCheckpointIsOneThousandPagesAndStaysUnchanged()
    {
        using var lab = new WalCheckpointLab();
        using var connection = lab.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_autocheckpoint";
        Assert.Equal(1000L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void WalGrowsPastTheAutoCheckpointThresholdWhileAnOverlappingConnectionHoldsASnapshot()
    {
        long control;
        using (var lab = new WalCheckpointLab())
        {
            using var idle = lab.Open(); // keeps the WAL file from being removed at the last close
            for (var i = 0; i < 100; i++) { lab.AppendPackets("A", 60); }
            control = lab.WalBytes();
        }

        long overlapped;
        using (var lab = new WalCheckpointLab())
        {
            lab.AppendPackets("A", 1);
            using var reader = lab.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            Assert.Equal(1, WalCheckpointLab.CountPackets(reader));
            for (var i = 0; i < 100; i++) { lab.AppendPackets("A", 60); }
            overlapped = lab.WalBytes();
            Assert.Equal(1, WalCheckpointLab.CountPackets(reader));
        }

        _output.WriteLine($"control WAL {control / 1024} KiB, with overlapping reader {overlapped / 1024} KiB");
        // Without a reader, automatic checkpoints keep restarting the WAL near the threshold. The reader pins the old
        // snapshot, so the checkpoint cannot pass it and the WAL keeps growing past the threshold.
        Assert.True(FramesOf(overlapped) > AutoCheckpointPages + 200, $"overlapped WAL had {FramesOf(overlapped)} frames");
        Assert.True(overlapped > control, $"control {control} overlapped {overlapped}");
    }

    [Fact]
    public void PassiveCheckpointIsIncompleteWhileAReaderSnapshotIsOpenAndWritesContinue()
    {
        using var lab = new WalCheckpointLab();
        lab.AppendPackets("A", 1);
        using var reader = lab.Open();
        var snapshot = reader.BeginTransaction(deferred: true);
        WalCheckpointLab.CountPackets(reader);
        // Writes from both channels land after the reader's snapshot.
        for (var i = 0; i < 20; i++) { lab.AppendPackets(i % 2 == 0 ? "A" : "B", 5); }

        // A writer on a separate connection holds an open (uncommitted) transaction while PASSIVE runs.
        using var writer = lab.Open();
        var openWrite = writer.BeginTransaction();
        for (var i = 0; i < 5; i++) { WalCheckpointLab.Execute(writer, "INSERT INTO RawPackets (Channel, Payload) VALUES ('B', zeroblob(1024))"); }

        using var checkpointer = lab.Open();
        var incomplete = WalCheckpointLab.Checkpoint(checkpointer, "PASSIVE");
        _output.WriteLine($"with reader and open writer: log {incomplete.LogFrames}, checkpointed {incomplete.CheckpointedFrames}, busy {incomplete.Busy}");
        Assert.False(incomplete.Busy); // PASSIVE neither waits for nor blocks the open writer
        Assert.True(incomplete.LogFrames > 0);
        Assert.True(incomplete.CheckpointedFrames < incomplete.LogFrames);
        Assert.False(incomplete.Complete);

        // The writer commits and adds frames; the reader still pins its snapshot, so PASSIVE stays incomplete.
        openWrite.Commit();
        openWrite.Dispose();
        var afterCommit = WalCheckpointLab.Checkpoint(checkpointer, "PASSIVE");
        Assert.False(afterCommit.Complete);

        // A further acknowledged write still succeeds while the snapshot is pinned and adds frames.
        lab.AppendPackets("B", 5);
        Assert.True(WalCheckpointLab.Checkpoint(checkpointer, "PASSIVE").LogFrames > afterCommit.LogFrames);

        snapshot.Rollback();
        snapshot.Dispose();
        var complete = WalCheckpointLab.Checkpoint(checkpointer, "PASSIVE");
        _output.WriteLine($"after reader: log {complete.LogFrames}, checkpointed {complete.CheckpointedFrames}, busy {complete.Busy}");
        Assert.True(complete.Complete);
        Assert.Equal(1 + 20 * 5 + 5 + 5, WalCheckpointLab.CountPackets(checkpointer));
    }

    [Fact]
    public void PassiveCheckpointCompletesWithoutReadersAndDoesNotShrinkTheWalFile()
    {
        using var lab = new WalCheckpointLab();
        using var holder = lab.Open();
        for (var i = 0; i < 30; i++) { lab.AppendPackets("A", 20); }
        var before = lab.WalBytes();
        var result = WalCheckpointLab.Checkpoint(holder, "PASSIVE");
        Assert.True(result.Complete);
        Assert.True(result.LogFrames > 0);
        // PASSIVE moves frames into the database but leaves the file length; only a restart or TRUNCATE reclaims it.
        Assert.True(lab.WalBytes() >= before);
    }

    [Fact]
    public void TruncateCheckpointIsBlockedByAReaderSnapshotAndEmptiesTheWalOnceNothingConflicts()
    {
        using var lab = new WalCheckpointLab();
        lab.AppendPackets("A", 1);
        using var reader = lab.Open(busyTimeoutSeconds: 0);
        var snapshot = reader.BeginTransaction(deferred: true);
        WalCheckpointLab.CountPackets(reader);
        for (var i = 0; i < 10; i++) { lab.AppendPackets("A", 10); }

        using var checkpointer = lab.Open(busyTimeoutSeconds: 0);
        var blocked = WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE");
        Assert.True(blocked.Busy);
        Assert.True(lab.WalBytes() > 0);

        snapshot.Rollback();
        snapshot.Dispose();
        var done = WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE");
        Assert.False(done.Busy);
        Assert.Equal(0, lab.WalBytes());
        Assert.Equal(101, WalCheckpointLab.CountPackets(checkpointer));
    }

    [Fact]
    public void TruncateAfterSafeCloseOfReaderAndWriterHandlesEmptiesTheWal()
    {
        using var lab = new WalCheckpointLab();
        using var checkpointer = lab.Open(busyTimeoutSeconds: 0); // the only connection left after the safe close
        var reader = lab.Open(busyTimeoutSeconds: 0);
        var snapshot = reader.BeginTransaction(deferred: true);
        WalCheckpointLab.CountPackets(reader);
        for (var i = 0; i < 5; i++) { lab.AppendPackets("A", 10); }
        var writer = lab.Open(busyTimeoutSeconds: 0);
        var open = writer.BeginTransaction();
        for (var i = 0; i < 5; i++) { WalCheckpointLab.Execute(writer, "INSERT INTO RawPackets (Channel, Payload) VALUES ('B', zeroblob(1024))"); }
        Assert.True(WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE").Busy);

        // Safe close: the reader snapshot ends and the writer commits; then both handles are closed, not just idle.
        snapshot.Rollback(); snapshot.Dispose(); reader.Dispose();
        open.Commit(); open.Dispose(); writer.Dispose();

        // The checkpointer connection is still open, so the close of the others did not remove the WAL.
        var before = lab.WalBytes();
        Assert.True(before > 0);
        var done = WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE");
        _output.WriteLine($"WAL before TRUNCATE after safe close {before / 1024} KiB, busy {done.Busy}, after {lab.WalBytes()} bytes");
        Assert.False(done.Busy);
        Assert.Equal(0, lab.WalBytes());
        Assert.Equal(55, WalCheckpointLab.CountPackets(checkpointer));
    }

    [Fact]
    public void WalSurvivesWhenAReadOnlyAuditConnectionClosesLast()
    {
        using var lab = new WalCheckpointLab();
        long whileReaderOpen;
        using (var audit = lab.OpenReadOnly())
        {
            WalCheckpointLab.CountPackets(audit); // the first read joins the WAL; an unused connection holds no lock
            for (var i = 0; i < 5; i++) { lab.AppendPackets("A", 10); }
            Assert.Equal(50, WalCheckpointLab.CountPackets(audit));
            // The write connections have all closed, but the audit reader is still open, so the WAL cannot be removed yet.
            whileReaderOpen = lab.WalBytes();
            Assert.True(whileReaderOpen > 0);
        }

        // A read-only connection cannot checkpoint or delete the WAL when it closes last, so the file stays behind.
        var afterClose = lab.WalBytes();
        _output.WriteLine($"WAL while audit reader open {whileReaderOpen / 1024} KiB, after it closed last {afterClose / 1024} KiB");
        Assert.True(afterClose > 0);

        // The next read-write open and close performs the cleanup.
        lab.Open().Dispose();
        Assert.False(File.Exists(lab.WalPath));
    }

    [Fact]
    public void TruncateCheckpointIsBlockedByAnOpenWriteTransaction()
    {
        using var lab = new WalCheckpointLab();
        lab.AppendPackets("A", 10);
        using var writer = lab.Open(busyTimeoutSeconds: 0);
        var open = writer.BeginTransaction();
        WalCheckpointLab.Execute(writer, "INSERT INTO RawPackets (Channel, Payload) VALUES ('B', zeroblob(10))");

        using var checkpointer = lab.Open(busyTimeoutSeconds: 0);
        Assert.True(WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE").Busy);
        open.Commit();
        open.Dispose();
        Assert.False(WalCheckpointLab.Checkpoint(checkpointer, "TRUNCATE").Busy);
        Assert.Equal(0, lab.WalBytes());
    }

    [Fact]
    public void ClosingTheLastShortLivedConnectionCheckpointsAndRemovesTheWal()
    {
        using var lab = new WalCheckpointLab();
        for (var i = 0; i < 20; i++) { lab.AppendPackets("A", 10); }
        // Every production connection is opened with Pooling = false, so each close is a real sqlite3_close. The last
        // read-write close (a read-only close does not, see WalSurvivesWhenAReadOnlyAuditConnectionClosesLast) checkpoints the WAL into the database and deletes the -wal file.
        Assert.False(File.Exists(lab.WalPath));
        using var verify = lab.Open();
        Assert.Equal(200, WalCheckpointLab.CountPackets(verify));
    }

    [Fact]
    public void WalRemainsWhileAnyOtherConnectionStaysOpen()
    {
        using var lab = new WalCheckpointLab();
        using var other = lab.Open();
        for (var i = 0; i < 20; i++) { lab.AppendPackets("A", 10); }
        Assert.True(File.Exists(lab.WalPath));
        Assert.True(lab.WalBytes() > 0);
    }

    [Fact]
    public void CopyingTheDatabaseFileWhileOpenLosesRowsThatLiveOnlyInTheWal()
    {
        // Why copying an open .ost is not safe: committed rows can live only in the -wal file.
        using var lab = new WalCheckpointLab();
        using var holder = lab.Open();
        lab.AppendPackets("A", 5);
        Assert.True(lab.WalBytes() > 0);
        var copy = Path.Combine(Path.GetDirectoryName(lab.DatabasePath)!, "copy.ost");
        File.Copy(lab.DatabasePath, copy);
        long rows;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = copy, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            connection.Open();
            rows = WalCheckpointLab.CountPackets(connection);
        }
        catch (SqliteException) { rows = -1; }

        Assert.True(rows < 5, $"the copy contained {rows} of 5 committed rows");
    }
}

/// <summary>
/// The long-running benchmark. It is skipped unless <c>OPENSKITIME_WAL_BENCHMARK=1</c> so default test runs stay fast.
/// Options: <c>OPENSKITIME_WAL_BENCHMARK_SECONDS</c> (duration per scenario, default 90),
/// <c>OPENSKITIME_WAL_BENCHMARK_INTERVAL</c> (PASSIVE cadence in seconds, default 30),
/// <c>OPENSKITIME_WAL_BENCHMARK_SLOW_MS</c> (simulated extra commit latency, default 40),
/// <c>OPENSKITIME_WAL_BENCHMARK_DIR</c> (existing folder on the storage to measure, for example a USB drive) and
/// <c>OPENSKITIME_WAL_BENCHMARK_REPORT</c> (file that receives the Markdown table).
/// </summary>
[Collection<IsolatedDatabaseTests>]
public class WalCheckpointBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public WalCheckpointBenchmarkTests(ITestOutputHelper output) => _output = output;

    private static int Setting(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

    [Fact]
    public void BaselineVersusPassiveEvery30SecondsOnFastAndSlowStorage()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OPENSKITIME_WAL_BENCHMARK") == "1",
            "Set OPENSKITIME_WAL_BENCHMARK=1 to run the WAL checkpoint benchmark (several minutes).");
        var duration = TimeSpan.FromSeconds(Setting("OPENSKITIME_WAL_BENCHMARK_SECONDS", 90));
        var interval = TimeSpan.FromSeconds(Setting("OPENSKITIME_WAL_BENCHMARK_INTERVAL", 30));
        var slow = TimeSpan.FromMilliseconds(Setting("OPENSKITIME_WAL_BENCHMARK_SLOW_MS", 40));
        var folder = Environment.GetEnvironmentVariable("OPENSKITIME_WAL_BENCHMARK_DIR");
        if (!string.IsNullOrWhiteSpace(folder)) { Assert.True(Directory.Exists(folder), "OPENSKITIME_WAL_BENCHMARK_DIR must exist."); }
        else { folder = null; }

        WalBenchmarkScenario[] scenarios =
        [
            new() { Name = "baseline", Duration = duration },
            new() { Name = "passive-30s", Duration = duration, PassiveInterval = interval },
            new() { Name = "baseline-slow", Duration = duration, CommitDelay = slow },
            new() { Name = "passive-30s-slow", Duration = duration, PassiveInterval = interval, CommitDelay = slow },
            new() { Name = "baseline-longread", Duration = duration, ReaderInterval = TimeSpan.FromSeconds(1), ReaderHold = TimeSpan.FromSeconds(12) },
            new() { Name = "passive-30s-longread", Duration = duration, PassiveInterval = interval, ReaderInterval = TimeSpan.FromSeconds(1), ReaderHold = TimeSpan.FromSeconds(12) },
        ];
        // Each baseline/PASSIVE pair runs back to back, and the order alternates between pairs so that a drifting VM does
        // not always favor the same side.
        var results = new List<WalBenchmarkResult>();
        for (var i = 0; i < scenarios.Length; i += 2)
        {
            var pair = i / 2 % 2 == 0 ? new[] { scenarios[i], scenarios[i + 1] } : new[] { scenarios[i + 1], scenarios[i] };
            results.AddRange(pair.Select(x => WalBenchmark.Run(x, folder)));
        }

        var table = new StringBuilder()
            .AppendLine("| Scenario | Acked | Ack p50 ms | Ack p99 ms | Ack max ms | Acks >250 ms | BUSY errors | WAL max KiB | WAL mean KiB | PASSIVE runs | Incomplete | Frames left | PASSIVE BUSY |")
            .AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            table.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {r.Name} | {r.Acknowledged} | {r.AckP50Ms:F1} | {r.AckP99Ms:F1} | {r.AckMaxMs:F1} | {r.Slow250Ms} | {r.BusyErrors} | {r.WalMaxBytes / 1024} | {r.WalMeanBytes / 1024} | {r.PassiveRuns} | {r.PassiveIncomplete} | {r.PassiveRemainingFrames} | {r.PassiveBusyErrors} |"));
        }

        _output.WriteLine(table.ToString());
        Console.WriteLine(table.ToString());
        var report = Environment.GetEnvironmentVariable("OPENSKITIME_WAL_BENCHMARK_REPORT");
        if (!string.IsNullOrWhiteSpace(report)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!); File.WriteAllText(report, table.ToString()); }

        foreach (var r in results)
        {
            // Every acknowledged write is durable, and none is lost or duplicated.
            Assert.Equal(r.Acknowledged, r.RowsInDatabase);
            Assert.True(r.Acknowledged > 0);
        }
    }
}
