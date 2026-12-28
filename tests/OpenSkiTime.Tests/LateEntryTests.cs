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
    public async Task MatchingOfflineEditionWithPenaltyRulesCanBeReusedDuringAuxiliaryOnlyCapture()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("auxiliary.ost"), 2);
        var desk = await workspace.ReadCompetitorDeskAsync();
        var date = TimingRulesTests.Date;
        var edition = new FisPointsListInfo(list.Plan.PointsList.Code, "Synthetic official edition",
            list.Plan.PointsList.ValidFrom, list.Plan.PointsList.ValidTo,
            new(2027, [new("FIS", 0, 20m, 999m)], [new("SL", Gender.Female, 730, 165m, 0m, [0m, 1m, 2m, 3m, 4m])]));
        var original = desk.Competitors[0];
        var batch = await workspace.ApplyDeskBatchAsync(new(desk.SeriesId, desk.Revision,
            [new(original.Id, original.Values, [], new(edition.Code, null, null, 1m, null, null), true)], [], [edition]));
        var auxiliary = workspace.Auxiliary!;
        var source = new SimulatorTimingSource();
        await auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.B, source, new("Test", "Synthetic B", date, Simulation: true), "Timer");
        Assert.False(workspace.Timing!.IsActive);
        var request = new AddLateCompetitor(list.Id, batch.Revision, null, s_athlete, "", 8, 3,
            "Timer", "Omitted competitor", TimingRulesTests.At, "Minute 01", false,
            new(edition.Code, null, null, 42.75m, null, null), edition);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(request with
        {
            PointsList = edition with { PenaltyRules = edition.PenaltyRules! with
            {
                Disciplines = [edition.PenaltyRules!.Disciplines[0] with { Adders = [0m, 1m, 2m, 3m, 5m] }]
            } }
        }));
        var saved = await workspace.AddLateCompetitorAsync(request);
        Assert.Equal([1, 2, 8], saved.Value.Plan.Entries.Select(x => x.Bib));
        var added = Assert.Single(saved.Value.Plan.Changes!).LateEntry!;
        Assert.Equal(42.75m, added.Entrant.Points);
        var registration = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(42.75m, registration.FisPointsOf(added.Entrant.CompetitorId)!.Sl);
        Assert.Equal([0m, 1m, 2m, 3m, 4m], registration.PointsList(edition.Code)!.PenaltyRules!.Disciplines[0].Adders);
        await source.PulseAsync(0, TimeSpan.FromHours(10).Ticks);
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        await auxiliary.StopAsync(AuxiliaryTimingRole.B);
        Assert.Single((await workspace.ReadAuxiliaryTimingAsync(list.Id)).Packets);
    }

    [Fact]
    public async Task ClubAllGenderListStillEnforcesTheCalendarEntryRestriction()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var date = TimingRulesTests.Date;
        var race = new CompetitionValues("Synthetic slalom", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0,
            Calendar: new(2027, "Test", "FIN", "FIS", "W"));
        var series = await workspace.CreateAsync(dir.File("calendar.ost"), new("Synthetic", "Test", "Club", date, date, "FIN", "2026/27"), [race]);
        var competition = Assert.Single(series.Competitions);
        var athlete = await workspace.SaveDeskRowAsync(null, s_athlete with { Surname = "Original", FederationCode = "990100" },
            competition.Id, true, null, series.Revision);
        var plan = FlexStartOrder.FirstRun(competition.Id, competition.Values, null,
            [new(athlete.Value.Id, athlete.Value.Values, null, "All")], PointsListSource.None, new(),
            new([new("All", ["All"], new(), new(), "fixture")]));
        var lists = await workspace.SaveStartListAsync(new(plan, athlete.Revision, "Timer", "Initial list", TimingRulesTests.At));
        var list = Assert.Single(lists.Revisions);
        var request = new AddLateCompetitor(list.Id, lists.SeriesRevision, null, s_athlete, "All", 2, 2,
            "Timer", "Late registration", TimingRulesTests.At, null, true);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(
            request with { Athlete = s_athlete with { Gender = Gender.Male } }));
        var saved = await workspace.AddLateCompetitorAsync(request);
        Assert.Equal([1, 2], saved.Value.Plan.Entries.Select(x => x.Bib));
        Assert.Equal(2, (await workspace.ReadCompetitorDeskAsync()).Competitors.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClubInsertionBeforeLaterDnsRequiresNoTimingEvidence(bool hasCorrectedTime)
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var date = TimingRulesTests.Date;
        var race = new CompetitionValues("Synthetic slalom", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0);
        var series = await workspace.CreateAsync(dir.File("blocks.ost"), new("Synthetic", "Test", "Club", date, date, "FIN", "2026/27"), [race]);
        var competition = Assert.Single(series.Competitions);
        var first = await workspace.SaveDeskRowAsync(null, s_athlete with { Surname = "First", FederationCode = "990100" },
            competition.Id, true, null, series.Revision);
        var second = await workspace.SaveDeskRowAsync(null, s_athlete with { Surname = "Second", FederationCode = "990101" },
            competition.Id, true, null, first.Revision);
        var plan = FlexStartOrder.FirstRun(competition.Id, competition.Values, null,
            [new(first.Value.Id, first.Value.Values, null, "U12"), new(second.Value.Id, second.Value.Values, null, "U14")],
            PointsListSource.None, new(),
            new([new("U12", ["U12"], new(), new(), "first"), new("U14", ["U14"], new(), new(), "second")]));
        var lists = await workspace.SaveStartListAsync(new(plan, second.Revision, "Timer", "Initial list", TimingRulesTests.At));
        var list = Assert.Single(lists.Revisions);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        if (hasCorrectedTime)
        {
            await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: second.Value.Id, Hundredths: 6000),
                "Timer", "Verified backup time");
        }
        await timing.CorrectStatusesAsync([2], TimingStatus.DNS, "Timer", "Absent");
        var audit = timing.Snapshot!.Audit;
        var revision = (await workspace.ReadAsync()).Revision;
        var request = new AddLateCompetitor(list.Id, revision, null, s_athlete, "U12", 3, 2,
            "Timer", "Late registration", TimingRulesTests.At, null, true);
        if (hasCorrectedTime)
        {
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(request));
            Assert.Equal(revision, (await workspace.ReadAsync()).Revision);
            Assert.Equal([1, 2], timing.Snapshot!.StartOrder);
            return;
        }
        await workspace.AddLateCompetitorAsync(request);

        var durable = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(audit, durable.Audit);
        var replay = TimingReplay.Restore(durable, new AlgeDecoderFactory());
        Assert.Equal([1, 3, 2], replay.StartOrder);
        Assert.Equal([1, 3], RaceFlow.Waiting(replay).Select(x => x.Bib));
        Assert.Equal(TimingStatus.DNS, replay.Results.Single(x => x.Bib == 2).Status);
    }

    [Theory]
    [InlineData(TimingStatus.DNS)]
    [InlineData(TimingStatus.NPS)]
    public async Task StoppedFisCaptureAllowsInsertionBeforeUnstartedClassification(TimingStatus status)
    {
        using var dir = new TemporaryDirectory();
        var decoders = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("stopped.ost"), 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(10).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        await timing.CorrectStatusesAsync([2], status, "Timer", "Jury classification");
        await timing.StopAsync();
        var before = await workspace.ReadTimingAsync(list.Id);
        var revision = (await workspace.ReadAsync()).Revision;
        var request = new AddLateCompetitor(list.Id, revision, null, s_athlete, "", 8, 2,
            "Timer", "Omitted competitor", TimingRulesTests.At, "Minute 01", true);

        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.AddLateCompetitorAsync(request with { Position = 1 }));
        await workspace.AddLateCompetitorAsync(request);

        var durable = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(before.Audit, durable.Audit);
        Assert.Equal(Assert.Single(before.Packets).Bytes, Assert.Single(durable.Packets).Bytes);
        var replay = TimingReplay.Restore(durable, decoders);
        Assert.Equal([1, 8, 2], replay.StartOrder);
        Assert.Equal([8], RaceFlow.Waiting(replay).Select(x => x.Bib));
        Assert.Equal(status, replay.Results.Single(x => x.Bib == 2).Status);
        Assert.Equal(timing.Snapshot!.Results.Select(x => (x.Bib, x.Status, x.StartKey)),
            replay.Results.Select(x => (x.Bib, x.Status, x.StartKey)));
    }

    [Fact]
    public async Task UndoReplaysAQueueDecisionThatPredatesTheLateBib()
    {
        using var dir = new TemporaryDirectory();
        var decoders = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(decoders), decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("undo.ost"), 3);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.MoveWaitingAsync(1, 1, "Timer");
        await timing.MoveWaitingAsync(1, 1, "Timer");
        var firstMoves = timing.Snapshot!.Audit.ToArray();
        var revision = (await workspace.ReadAsync()).Revision;
        await workspace.AddLateCompetitorAsync(new(list.Id, revision, null, s_athlete, "", 8, 4,
            "Timer", "Omitted competitor", TimingRulesTests.At, "Minute 01", true));
        await timing.MoveWaitingAsync(8, -1, "Timer");
        Assert.Equal([2, 3, 8, 1], timing.Snapshot!.StartOrder);
        await timing.UndoAsync(timing.Snapshot.Audit[^1].Id, "Timer", "Restore previous queue");
        Assert.Equal([2, 3, 1, 8], timing.Snapshot!.StartOrder);
        await timing.UndoAsync(firstMoves[^1].Id, "Timer", "Restore earlier queue");
        Assert.Equal([2, 1, 3, 8], timing.Snapshot!.StartOrder);
        var durable = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(firstMoves, durable.Audit.Take(2));
        Assert.Equal(firstMoves[^1].Id, durable.Audit[^1].ReversesId);
        Assert.Equal([2, 1, 3, 8], TimingReplay.Restore(durable, new AlgeDecoderFactory()).StartOrder);
    }

    [Fact]
    public async Task ConcurrentForerunnerAndLateEntrySavesSerializeAndTheStaleEditCanBeRetried()
    {
        using var dir = new TemporaryDirectory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, dir.File("concurrent.ost"), 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var revision = (await workspace.ReadAsync()).Revision;
        var request = new AddLateCompetitor(list.Id, revision, null, s_athlete, "", 8, 3,
            "Timer", "Omitted competitor", TimingRulesTests.At, "Minute 01", true);
        var information = RaceInformation.Empty(list.Plan.Competition);
        information = information with { Runs = information.Runs.Select(x => x.Number == 1
            ? x with { Forerunners = [new("A", new("Synthetic", "Forerunner", "FIN"))] } : x).ToArray() };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task SaveForerunner(long expected) => workspace.SaveRaceInformationWithForerunnersAsync(list.Plan.CompetitionId,
            information, expected, TimingRulesTests.At, list.Id, [new("A", "Synthetic", "Forerunner", "FIN")], timeout.Token);
        async Task<bool> TrySave(Task save)
        {
            try { await save; return true; }
            catch (SeriesConflictException) { return false; }
        }
        var added = Task.Run(() => TrySave(workspace.AddLateCompetitorAsync(request, timeout.Token)), timeout.Token);
        var forerunner = Task.Run(() => TrySave(SaveForerunner(revision)), timeout.Token);
        var outcomes = await Task.WhenAll(added, forerunner);
        Assert.NotEqual(outcomes[0], outcomes[1]);
        var next = (await workspace.ReadAsync(timeout.Token)).Revision;
        if (!await added) { await workspace.AddLateCompetitorAsync(request with { ExpectedRevision = next }, timeout.Token); }
        if (!await forerunner) { await SaveForerunner(next); }
        Assert.Equal([1, 2, 8], timing.Snapshot!.StartOrder);
        Assert.Equal("A", Assert.Single(timing.Snapshot.Forerunners).ForerunnerLetter);
    }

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
        var decoders = new AlgeDecoderFactory();
        var reading = await workspace.ReadRaceViewAsync(competition, RaceParts.Timing, decoders);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            reading.RankingAsync(reading.Runs.Single(x => x.List.Id == oldSecond.Id), decoders));
        var registration = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(3, registration.Competitors.Count);
        Assert.Equal(priorPoints, registration.FisPointsOf(reuse.Value.Id));
        var late = Assert.Single(added.Value.Plan.Changes!).LateEntry!;
        Assert.Equal("ARCHIVE", late.PointsSource!.Code);
        Assert.Null(late.Entrant.Points);
        Assert.Equal(90m, late.OtherEditionPoints);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.MarkRunStartedAsync(oldSecond.Id, desk.SeriesRevision, "Timer", TimingRulesTests.At));
        await workspace.Timing!.SelectRunAsync(oldSecond.Id);
        var blocked = await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.Timing.CorrectStatusesAsync([oldSecond.Plan.Entries[0].Bib], TimingStatus.DNS, "Timer", "Did not start"));
        Assert.Contains("Recreate", blocked.Message, StringComparison.Ordinal);
        var captureBlocked = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.Timing.StartAsync(
            new SimulatorTimingSource(), new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer"));
        Assert.Contains("Recreate", captureBlocked.Message, StringComparison.Ordinal);
        var untouched = await workspace.ReadTimingAsync(oldSecond.Id);
        Assert.Empty(untouched.Audit);
        Assert.Empty(untouched.Sessions);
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
