using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

// A write transaction must validate against the snapshot it mutates. A timing read on a second connection takes its own
// snapshot and sees what a concurrent writer committed after the outer transaction began; the context-scoped read does not.
public sealed class NestedTimingReadSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-nested-read", Guid.NewGuid().ToString("N"));
    public NestedTimingReadSnapshotTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static SeriesWorkspace Workspace() => new(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());

    private static async Task CommitCaptureFromAnotherConnectionAsync(SeriesWorkspace workspace, Guid listId)
    {
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(listId);
        var source = new LineSource([" 0001 C0 12:00:01.0000\r"]);
        await timing.StartAsync(source, new("Timy 2/3 · USB", "Synthetic", TimingRulesTests.Date), "Operator");
        await source.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await TimingStorageTests.UntilAsync(() => timing.Pending == 0);
        await timing.StopAsync();
    }

    [Fact]
    public async Task ContextScopedReadStaysOnTheTransactionSnapshotWhileASecondConnectionSeesALaterCommit()
    {
        var path = Path.Combine(_root, "snapshot.ost");
        await using var workspace = Workspace();
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        await using var outer = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using var transaction = ((SqliteConnection)outer.Database.GetDbConnection()).BeginTransaction(deferred: true); // a read snapshot: a write transaction would hold the writer lock
        await outer.Database.UseTransactionAsync(transaction);
        // The first read fixes the snapshot of a deferred transaction.
        Assert.Single(await outer.StartLists.AsNoTracking().ToArrayAsync());
        Assert.Empty((await SqliteSeriesFileSession.ReadTimingAsync(outer, list.Id, CancellationToken.None)).Packets);

        await CommitCaptureFromAnotherConnectionAsync(workspace, list.Id); // another writer commits capture data after the snapshot

        var nested = await workspace.ReadTimingAsync(list.Id); // what a second-connection read now returns
        var scoped = await SqliteSeriesFileSession.ReadTimingAsync(outer, list.Id, CancellationToken.None);
        Assert.Single(nested.Packets);
        Assert.Single(nested.Sessions);
        Assert.Empty(scoped.Packets); // same snapshot as the outer transaction's own validation
        Assert.Empty(scoped.Sessions);
        Assert.Empty((await SqliteSeriesFileSession.ReadAuxiliaryTimingAsync(outer, list.Id, CancellationToken.None)).Sessions);
        await transaction.RollbackAsync();
        await using var fresh = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        Assert.Single((await SqliteSeriesFileSession.ReadTimingAsync(fresh, list.Id, CancellationToken.None)).Sessions); // a new snapshot sees it
    }

    [Fact]
    public async Task AWriteTransactionHoldsTheWriterLockSoNoOtherWriterCanCommitBetweenItsReadsAndItsCommit()
    {
        var path = Path.Combine(_root, "writer-lock.ost");
        await using var workspace = Workspace();
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        await using var outer = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using var transaction = await outer.Database.BeginTransactionAsync(); // the transaction every desk and timing write uses

        await using var other = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
        await other.OpenAsync();
        await using var command = other.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE";
        var busy = await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(5, busy.SqliteErrorCode); // SQLITE_BUSY: a concurrent writer cannot commit under the outer transaction
        Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Sessions); // readers still see the last commit (WAL)
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task ContextScopedReadSeesTheOuterTransactionsOwnUncommittedChangesWithoutOverwritingTrackedRows()
    {
        var path = Path.Combine(_root, "own-changes.ost");
        await using var workspace = Workspace();
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        await using var outer = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using var transaction = await outer.Database.BeginTransactionAsync();
        var tracked = await outer.StartLists.SingleAsync(x => x.Id == list.Id);
        tracked.StartedAt = TimingRulesTests.At; tracked.StartedBy = "Tracked change";
        await outer.SaveChangesAsync(); // uncommitted: a second connection cannot see it

        var scoped = await SqliteSeriesFileSession.ReadTimingAsync(outer, list.Id, CancellationToken.None);

        Assert.Equal(TimingRulesTests.At, scoped.List.StartedAt); // sees the outer transaction's own change
        Assert.Null((await workspace.ReadTimingAsync(list.Id)).List.StartedAt); // a second connection would not
        Assert.Equal("Tracked change", tracked.StartedBy); // the tracked row was not replaced or reset by the read
        Assert.Equal(EntityState.Unchanged, outer.Entry(tracked).State);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task ContextScopedReadsAttachNoEntitiesAndKeepUnsavedTrackedChangesIntact()
    {
        var path = Path.Combine(_root, "no-tracking.ost");
        await using var workspace = Workspace();
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);

        await using var clean = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        await SqliteSeriesFileSession.ReadTimingAsync(clean, list.Id, CancellationToken.None);
        await SqliteSeriesFileSession.ReadAuxiliaryTimingAsync(clean, list.Id, CancellationToken.None);
        Assert.Empty(clean.ChangeTracker.Entries()); // a tracking query would attach lists, entries or captures

        await using var outer = await SqliteSeriesFileStore.NewContextAsync(path, SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using var transaction = await outer.Database.BeginTransactionAsync();
        var tracked = await outer.StartLists.SingleAsync(x => x.Id == list.Id);
        tracked.StartedAt = TimingRulesTests.At; tracked.StartedBy = "Unsaved change"; // pending, not saved
        Assert.Single(outer.ChangeTracker.Entries());

        await SqliteSeriesFileSession.ReadTimingAsync(outer, list.Id, CancellationToken.None);
        await SqliteSeriesFileSession.ReadAuxiliaryTimingAsync(outer, list.Id, CancellationToken.None);

        Assert.Single(outer.ChangeTracker.Entries()); // nothing else attached
        Assert.Equal(EntityState.Modified, outer.Entry(tracked).State);
        Assert.Equal("Unsaved change", tracked.StartedBy);
        Assert.Equal(TimingRulesTests.At, tracked.StartedAt);
        await transaction.RollbackAsync();
    }

    private sealed class LineSource(string[] lines) : ITimingSource
    {
        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            foreach (var line in lines) { await receive(new("alge-ascii/v1", "Synthetic", "1", Encoding.ASCII.GetBytes(line))); }
            Delivered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
