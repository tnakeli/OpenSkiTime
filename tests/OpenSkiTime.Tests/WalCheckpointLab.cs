using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace OpenSkiTime.Tests;

/// <summary>
/// Synthetic SQLite WAL laboratory for the WAL checkpoint investigation (docs/sqlite-wal-checkpoint-investigation.md).
/// It reproduces the connection settings of <c>SqliteSeriesFileStore.NewContextAsync</c> (no pooling, 5 s busy timeout,
/// WAL, synchronous=FULL, foreign keys) on a small raw-packet table. It never touches production code or race data.
/// </summary>
internal sealed class WalCheckpointLab : IDisposable
{
    public const int PageSize = 4096;
    private readonly string _folder;

    public WalCheckpointLab(string? parent = null)
    {
        _folder = Path.Combine(parent ?? Path.GetTempPath(), "ost-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        DatabasePath = Path.Combine(_folder, "lab.ost");
        using var connection = Open();
        Execute(connection, "CREATE TABLE RawPackets (Id INTEGER PRIMARY KEY, Channel TEXT NOT NULL, Payload BLOB NOT NULL)");
    }

    public string DatabasePath { get; }

    public string WalPath => DatabasePath + "-wal";

    /// <summary>Size of the -wal file in bytes, or 0 when it does not exist.</summary>
    public long WalBytes() { var file = new FileInfo(WalPath); return file.Exists ? file.Length : 0; }

    /// <summary>Opens a connection exactly like the production store does (pooling off, WAL, FULL, foreign keys).</summary>
    public SqliteConnection Open(int busyTimeoutSeconds = 5)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true,
            Pooling = false, DefaultTimeout = busyTimeoutSeconds,
        }.ToString());
        connection.Open();
        Execute(connection, "PRAGMA journal_mode=WAL");
        Execute(connection, "PRAGMA synchronous=FULL");
        Execute(connection, "PRAGMA foreign_keys=ON");
        Execute(connection, "PRAGMA trusted_schema=OFF");
        return connection;
    }

    /// <summary>
    /// Opens a read-only connection like <c>SqliteAuditTrailReader</c> (no pragmas, cannot write or checkpoint). When it is the
    /// last connection to close, SQLite cannot checkpoint or delete the WAL, so the <c>-wal</c> file stays behind.
    /// </summary>
    public SqliteConnection OpenReadOnly()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
        }.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>One acknowledged capture write: its own connection and transaction, like a TimingStore append.</summary>
    public void AppendPackets(string channel, int count, TimeSpan commitDelay = default)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < count; i++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO RawPackets (Channel, Payload) VALUES ($c, $p)";
            command.Parameters.AddWithValue("$c", channel);
            command.Parameters.AddWithValue("$p", new byte[1024]);
            command.ExecuteNonQuery();
        }

        // Simulated slow storage: the flush of the commit takes longer while the write lock is held.
        if (commitDelay > TimeSpan.Zero) { Thread.Sleep(commitDelay); }
        transaction.Commit();
    }

    public static long CountPackets(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM RawPackets";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Runs <c>PRAGMA wal_checkpoint(mode)</c>; busy is true when the checkpoint was blocked.</summary>
    public static CheckpointResult Checkpoint(SqliteConnection connection, string mode)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA wal_checkpoint({mode})";
        try
        {
            using var reader = command.ExecuteReader();
            reader.Read();
            return new(reader.GetInt32(0) != 0, reader.GetInt32(1), reader.GetInt32(2), null);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return new(true, -1, -1, ex.SqliteErrorCode);
        }
    }

    public static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <param name="Busy">The checkpoint was blocked (SQLITE_BUSY reported) or threw SQLITE_BUSY/LOCKED.</param>
/// <param name="LogFrames">Frames in the WAL when the checkpoint ended, -1 when it threw.</param>
/// <param name="CheckpointedFrames">Frames moved into the database file, -1 when it threw.</param>
/// <param name="ErrorCode">SQLite error code when the pragma threw.</param>
internal readonly record struct CheckpointResult(bool Busy, int LogFrames, int CheckpointedFrames, int? ErrorCode)
{
    public bool Complete => !Busy && LogFrames == CheckpointedFrames;

    public int RemainingFrames => LogFrames < 0 ? 0 : LogFrames - CheckpointedFrames;
}

internal sealed class WalBenchmarkScenario
{
    public required string Name { get; init; }
    public required TimeSpan Duration { get; init; }
    public TimeSpan? PassiveInterval { get; init; }
    public TimeSpan CommitDelay { get; init; }
    public TimeSpan WriteInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan ReaderInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ReaderHold { get; init; } = TimeSpan.FromSeconds(2);
}

internal sealed record WalBenchmarkResult(string Name, int Acknowledged, long RowsInDatabase, double AckP50Ms, double AckP99Ms,
    double AckMaxMs, int Slow250Ms, int BusyErrors, long WalMaxBytes, long WalMeanBytes, long WalFinalBytes,
    int PassiveRuns, int PassiveIncomplete, long PassiveRemainingFrames, int PassiveBusyErrors);

internal static class WalBenchmark
{
    /// <summary>
    /// Two capture channels (A and B) append one packet per tick through short-lived connections that serialize on a
    /// write gate like <c>TimingStore._write</c>; an overlapping reader holds a read snapshot like a nested read
    /// connection; an optional task runs PASSIVE checkpoints on its own connection at a fixed interval.
    /// </summary>
    public static WalBenchmarkResult Run(WalBenchmarkScenario scenario, string? folder)
    {
        using var lab = new WalCheckpointLab(folder);
        using var gate = new SemaphoreSlim(1, 1);
        using var cancel = new CancellationTokenSource(scenario.Duration);
        var token = cancel.Token;
        var latencies = new List<double>();
        var walSamples = new List<long>();
        var busyErrors = 0;
        var passiveRuns = 0;
        var passiveIncomplete = 0;
        var passiveBusy = 0;
        long passiveRemaining = 0;

        Task Writer(string channel) => Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    gate.Wait();
                    try { lab.AppendPackets(channel, 1, scenario.CommitDelay); }
                    finally { gate.Release(); }
                    watch.Stop();
                    lock (latencies) { latencies.Add(watch.Elapsed.TotalMilliseconds); }
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) { Interlocked.Increment(ref busyErrors); }
                token.WaitHandle.WaitOne(scenario.WriteInterval);
            }
        });

        var reader = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                token.WaitHandle.WaitOne(scenario.ReaderInterval);
                if (token.IsCancellationRequested) { break; }
                // Models an independent audit reader (SqliteAuditTrailReader): read-only, so its close never cleans up the WAL.
                using var connection = lab.OpenReadOnly();
                using var snapshot = connection.BeginTransaction(deferred: true);
                WalCheckpointLab.CountPackets(connection);
                token.WaitHandle.WaitOne(scenario.ReaderHold);
            }
        });

        var checkpointer = Task.Run(() =>
        {
            if (scenario.PassiveInterval is not { } interval) { return; }
            while (!token.IsCancellationRequested)
            {
                token.WaitHandle.WaitOne(interval);
                if (token.IsCancellationRequested) { break; }
                CheckpointResult result;
                try
                {
                    using var connection = lab.Open();
                    result = WalCheckpointLab.Checkpoint(connection, "PASSIVE");
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    // BUSY/LOCKED while setting up the checkpoint connection counts as a busy attempt, not a crash.
                    result = new(true, -1, -1, ex.SqliteErrorCode);
                }

                Interlocked.Increment(ref passiveRuns);
                if (result.Busy) { Interlocked.Increment(ref passiveBusy); } // returned Busy flag or thrown BUSY/LOCKED
                else if (!result.Complete)
                {
                    // Incomplete with known frame counts, e.g. frames pinned by a reader snapshot.
                    Interlocked.Increment(ref passiveIncomplete);
                    Interlocked.Add(ref passiveRemaining, result.RemainingFrames);
                }
            }
        });

        var sampler = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                walSamples.Add(lab.WalBytes());
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
        });

        Task.WaitAll(Writer("A"), Writer("B"), reader, checkpointer, sampler);
        var final = lab.WalBytes();
        long rows;
        using (var connection = lab.Open()) { rows = WalCheckpointLab.CountPackets(connection); }
        latencies.Sort();
        double Percentile(double p) => latencies.Count == 0 ? 0 : latencies[Math.Min(latencies.Count - 1, (int)Math.Ceiling(p * latencies.Count) - 1)];
        return new(scenario.Name, latencies.Count, rows, Percentile(0.5), Percentile(0.99), latencies.Count == 0 ? 0 : latencies[^1],
            latencies.Count(x => x > 250), busyErrors, walSamples.Count == 0 ? 0 : walSamples.Max(),
            walSamples.Count == 0 ? 0 : (long)walSamples.Average(), final, passiveRuns, passiveIncomplete, passiveRemaining, passiveBusy);
    }
}
