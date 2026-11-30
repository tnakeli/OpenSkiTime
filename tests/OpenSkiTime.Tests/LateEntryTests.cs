using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class LateEntryTests
{
    private static readonly CompetitorValues s_athlete = new("Late", "Synthetic", 2001, "990001", "FIN", "Test", Gender.Female);

    [Fact]
    public async Task StorageFailureAfterStagingAnInsertionRollsBackEveryTable()
    {
        using var dir = new TemporaryDirectory();
        var path = dir.File("rollback.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        var original = await workspace.ReadTimingAsync(list.Id);
        var desk = await workspace.ReadCompetitorDeskAsync();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER RejectTestPoints BEFORE INSERT ON CompetitorFisPoints
            BEGIN SELECT RAISE(ABORT, 'Synthetic write failure'); END;
            """;
        await command.ExecuteNonQueryAsync();
        var edition = new FisPointsListInfo("TEST", "Synthetic edition", TimingRulesTests.Date, TimingRulesTests.Date);
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.AddLateCompetitorAsync(new(list.Id, desk.Revision, null,
            s_athlete, "", 8, 1, "Timer", "Omitted competitor", TimingRulesTests.At, "Minute 01", false,
            new("TEST", null, null, 72.25m, null, null), edition)));
        command.CommandText = "DROP TRIGGER RejectTestPoints;";
        await command.ExecuteNonQueryAsync();

        var after = await workspace.ReadTimingAsync(list.Id);
        var read = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(desk.Revision, read.Revision);
        Assert.Equal(desk.Competitors, read.Competitors);
        Assert.Equal(desk.Participations, read.Participations);
        Assert.Null(read.PointsList(edition.Code));
        Assert.Equal(JsonSerializer.Serialize(original.List.Plan), JsonSerializer.Serialize(after.List.Plan));
        Assert.Equal(ResultSourceFingerprint.Create(original), ResultSourceFingerprint.Create(after));
    }

    [Fact]
    public async Task ActiveInsertionPreservesTimingHistoryAndReplaysAfterTransfer()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("active.ost"), 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(10).Ticks + 1);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].StartKey is not null);
        var before = await workspace.ReadTimingAsync(list.Id);
        var revision = (await workspace.ReadStartListsAsync(list.Plan.CompetitionId)).SeriesRevision;
        var edition = new FisPointsListInfo("TEST", "Synthetic edition", TimingRulesTests.Date, TimingRulesTests.Date);
        var request = new AddLateCompetitor(list.Id, revision, null, s_athlete, "", 8, 2, "Timer", "Omitted competitor",
            TimingRulesTests.At, "Jury minute 01", false, new("TEST", null, null, 72.25m, null, null), edition);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(request with { Position = 1 }));
        await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.AddLateCompetitorAsync(request with { ExpectedRevision = revision - 1 }));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.AddLateCompetitorAsync(request, cancelled.Token));
        Assert.Equal(2, (await workspace.ReadCompetitorDeskAsync()).Competitors.Count);

        await timing.ArmAsync(null, 1);
        var finish = source.PulseAsync(1, TimeSpan.FromHours(10).Ticks + TimeSpan.FromSeconds(60).Ticks + 99).AsTask();
        var add = workspace.AddLateCompetitorAsync(request);
        await Task.WhenAll(finish, add);
        var saved = await add;
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.Finished);
        Assert.Equal(6000L, timing.Snapshot!.Results[0].Hundredths);
        Assert.Equal([1, 8, 2], timing.Snapshot.StartOrder);
        Assert.Equal([8, 2], RaceFlow.Waiting(timing.Snapshot).Select(x => x.Bib));
        var after = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(before.Audit[0], after.Audit[0]);
        Assert.Equal(before.Packets[0].Bytes, after.Packets.Single(x => x.Sequence == 1).Bytes);
        Assert.Equal([1L, 2L], after.Packets.Select(x => x.Sequence).Order());
        var change = Assert.Single(after.List.Plan.Changes!);
        Assert.Equal(("Jury minute 01", 72.25m, "TEST"), (change.LateEntry!.JuryReference, change.LateEntry.Entrant.Points, change.LateEntry.PointsSource!.Code));
        var desk = await workspace.ReadCompetitorDeskAsync();
        var added = Assert.Single(desk.Competitors, x => x.Values.FederationCode == "990001");
        Assert.Equal("LATE", added.Values.Surname);
        Assert.Equal(edition, desk.PointsList("TEST"));
        Assert.Equal(72.25m, desk.FisPointsOf(added.Id)!.Sl);
        Assert.Contains(desk.Participations, x => x.CompetitorId == added.Id && x.Participates);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.AddLateCompetitorAsync(request with { ExpectedRevision = saved.Revision, Bib = 9, Position = 4 }));

        await timing.ArmAsync(8, null);
        await source.PulseAsync(0, TimeSpan.FromHours(10).Ticks + TimeSpan.FromSeconds(70).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == 8).Status == TimingStatus.OnCourse);
        await timing.ArmAsync(null, 8);
        await source.PulseAsync(1, TimeSpan.FromHours(10).Ticks + TimeSpan.FromSeconds(126).Ticks + 12345);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == 8).Status == TimingStatus.Finished);
        await timing.CorrectStatusesAsync([2], TimingStatus.DNS, "Timer", "Did not start");
        await timing.StopAsync();
        var backup = dir.File("transfer.ost");
        await workspace.BackupAsync(backup);
        await workspace.OpenAsync(backup);
        await workspace.Timing!.SelectRunAsync(list.Id);
        var replay = workspace.Timing.Snapshot!;
        Assert.Equal([1, 8, 2], replay.StartOrder);
        Assert.Equal([6000L, 5600L, null], replay.Results.Select(x => x.Hundredths));
        var replayed = (await workspace.ReadTimingAsync(list.Id)).List;
        Assert.Equal(JsonSerializer.Serialize(saved.Value.Plan), JsonSerializer.Serialize(replayed.Plan));
        var second = FisStartOrder.SecondRun(replayed, replay.ToRunFinishes());
        Assert.Equal([1, 8], second.Entries.Select(x => x.Bib));
    }

    [Fact]
    public async Task InsertionAheadOfStartedBibInReorderedQueueIsRejected()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("reordered.ost"), 3);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        await timing.MoveWaitingAsync(1, 1, "Timer");
        await timing.MoveWaitingAsync(1, 1, "Timer");
        Assert.Equal([2, 3, 1], timing.Snapshot!.StartOrder);
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(10).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        var revision = (await workspace.ReadStartListsAsync(list.Plan.CompetitionId)).SeriesRevision;
        var request = new AddLateCompetitor(list.Id, revision, null, s_athlete, "", 8, 2, "Timer", "Omitted competitor",
            TimingRulesTests.At, "Jury minute 01", true);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(request));
        await workspace.AddLateCompetitorAsync(request with { Position = 4 });
        Assert.Equal([2, 3, 1, 8], timing.Snapshot!.StartOrder);
        await timing.StopAsync();
    }

    [Fact]
    public async Task PreparedRunNeedsAuditedRebuildAndLeavesItsOriginalRevisionIntact()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, dir.File("downstream.ost"), 2);
        var competition = first.Plan.CompetitionId;
        var revision = (await workspace.ReadStartListsAsync(competition)).SeriesRevision;
        var started = await workspace.MarkRunStartedAsync(first.Id, revision, "Timer", TimingRulesTests.At);
        var finishes = first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray();
        var prepared = await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(first, finishes), started.SeriesRevision,
            "Timer", "Order from reviewed results", TimingRulesTests.At));
        var oldSecond = prepared.Revisions.Single(x => x.Plan.RunNumber == 2);
        var reuse = await workspace.SaveDeskRowAsync(null, s_athlete, competition, false, null, prepared.SeriesRevision);
        var registered = await workspace.ReadCompetitorDeskAsync();
        var currentEdition = new FisPointsListInfo("CURRENT", "Current edition", new(2026, 9, 1), new(2026, 10, 1));
        var priorPoints = new CompetitorFisPoints("CURRENT", null, null, 80m, 50m, null);
        var withPoints = await workspace.ApplyDeskBatchAsync(new(registered.SeriesId, reuse.Revision,
            [new(reuse.Value.Id, reuse.Value.Values, [], priorPoints, true)], [], [currentEdition]));
        var otherEdition = currentEdition with { Code = "ARCHIVE", Name = "Archive edition" };
        var added = await workspace.AddLateCompetitorAsync(new(first.Id, withPoints.Revision, reuse.Value.Id, reuse.Value.Values,
            "", 3, 3, "Timer", "Omitted after registration", TimingRulesTests.At, "Jury 02", true,
            new("ARCHIVE", null, null, 90m, null, null), otherEdition));
        var desk = await workspace.ReadStartListsAsync(competition);
        Assert.True(desk.Revisions.Single(x => x.Id == oldSecond.Id).SourceNeedsRebuild);
        var registration = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(3, registration.Competitors.Count);
        Assert.Equal(priorPoints, registration.FisPointsOf(reuse.Value.Id));
        var late = Assert.Single(added.Value.Plan.Changes!).LateEntry!;
        Assert.Equal("ARCHIVE", late.PointsSource!.Code);
        Assert.Null(late.Entrant.Points);
        Assert.Equal(90m, late.OtherEditionPoints);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.MarkRunStartedAsync(oldSecond.Id, desk.SeriesRevision, "Timer", TimingRulesTests.At));
        var replacement = FisStartOrder.SecondRun(added.Value, [.. finishes, new(reuse.Value.Id, FinishStatus.Finished, 5800)]);
        var rebuilt = await workspace.SaveStartListAsync(new(replacement, added.Revision, "Timer", "Jury 02 rebuild", TimingRulesTests.At));
        Assert.Equal(JsonSerializer.Serialize(oldSecond.Plan), JsonSerializer.Serialize(rebuilt.Revisions.Single(x => x.Id == oldSecond.Id).Plan));
        var latest = rebuilt.Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;
        Assert.False(latest.SourceNeedsRebuild);
        Assert.Equal([2, 1, 3], latest.Plan.Entries.Select(x => x.Bib));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("ost-late-entry-").FullName;
        public string File(string name) => Path.Combine(_path, name);
        public void Dispose() => Directory.Delete(_path, true);
    }
}
