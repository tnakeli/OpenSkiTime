using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// A start-order Move records the Jury decision (reference, operator, reason, time). Moves saved before it was recorded
// still replay and keep their fingerprints; new moves without it are refused in the domain and in the store.
public sealed class JuryMoveTests : IDisposable
{
    private static readonly CompetitionValues s_race = new("Synthetic Slalom", "SL1", new(2026, 9, 27), Discipline.Slalom, RaceType.Fis, 2, 0, "1234");
    private static readonly PointsListSource s_points = new("TEST", new(2026, 9, 1), new(2026, 10, 1));
    private static readonly DateTimeOffset s_at = new(2026, 9, 26, 18, 0, 0, TimeSpan.Zero);
    private static readonly JuryDecision s_jury = new("Jury decision 4/2026", "Jury secretary", new(2026, 9, 26, 17, 30, 0, TimeSpan.FromHours(2)));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-jury-move", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private string PathFor(string name) { Directory.CreateDirectory(_root); return Path.Combine(_root, name); }

    private static DrawEntrant[] Entrants(int count) => Enumerable.Range(1, count).Select(i => new DrawEntrant(
        new Guid(i, 0, 0, new byte[8]), new($"TEST{i}", "Athlete", 2000, $"{100000 + i}", "FIN", "Synthetic", Gender.Female), i)).ToArray();
    private static StartListPlan Draw() => FisStartOrder.FirstRun(Guid.NewGuid(), s_race, Gender.Female, Entrants(4), s_points, new(), "jury-seed");
    private static StartListChange Move(StartListPlan plan, JuryDecision? jury, string reason = "Late at the gate")
        => new(StartListChangeKind.Move, reason, plan.Entries[0].Entrant.CompetitorId, 3, Jury: jury);

    [Fact]
    public void NewMoveNeedsReferenceOperatorReasonAndTimeAndKeepsThemTrimmed()
    {
        var plan = Draw();
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, Move(plan, null)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, Move(plan, s_jury, " ")));
        foreach (var bad in new[] { s_jury with { Reference = " " }, s_jury with { Operator = "" }, s_jury with { At = default },
            s_jury with { Reference = new string('x', 201) } })
        { Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, Move(plan, bad))); }
        // A legacy-style move still replays through Apply, but a Jury decision on any other kind is refused.
        Assert.Single(FisStartOrder.Apply(plan, Move(plan, null)).Changes!);
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan,
            new(StartListChangeKind.AssignBibs, "Bibs", FirstBib: 1, Jury: s_jury)));

        var moved = FisStartOrder.ApplyNewMove(plan, Move(plan, s_jury with { Reference = " Jury decision 4/2026 ", Operator = " Jury secretary " }, " Late "));
        var change = Assert.Single(moved.Changes!);
        Assert.Equal("Late", change.Reason);
        Assert.Equal(s_jury, change.Jury);
        Assert.Equal(plan.Entries[0].Entrant.CompetitorId, moved.Entries[2].Entrant.CompetitorId);
    }

    [Fact]
    public void ExistingMoveRejectionsStayTheSameWithJuryMetadata()
    {
        var plan = Draw();
        var id = plan.Entries[0].Entrant.CompetitorId;
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, new(StartListChangeKind.Move, "x", id, 5, Jury: s_jury)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, new(StartListChangeKind.Move, "x", id, 0, Jury: s_jury)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, new(StartListChangeKind.Move, "x", Guid.NewGuid(), 2, Jury: s_jury)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, new(StartListChangeKind.Move, "x", id, 2, FirstBib: 9, Jury: s_jury)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, new(StartListChangeKind.Move, "x", id, 2, SkippedBibs: [3], Jury: s_jury)));
    }

    [Fact]
    public void LegacyMoveSerializesWithoutJuryAndRunTwoReplayKeepsTheDecision()
    {
        var first = TimingRulesTests.List(4);
        var finishes = first.Plan.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 6000 + e.Bib * 100)).ToArray();
        var later = FisStartOrder.SecondRun(first, finishes);
        var legacy = FisStartOrder.Apply(later, Move(later, null));
        Assert.DoesNotContain("Jury", JsonSerializer.Serialize(legacy), StringComparison.Ordinal);
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(FisStartOrder.WithChanges(later, legacy.Changes)));

        var decided = FisStartOrder.ApplyNewMove(later, Move(later, s_jury));
        var replay = LaterRunSource.ReplayMoves(FisStartOrder.SecondRun(first, finishes), decided);
        Assert.False(replay.HasUnreplayable);
        Assert.Equal(s_jury, Assert.Single(replay.Replayed).Jury);
        Assert.Equal(JsonSerializer.Serialize(decided), JsonSerializer.Serialize(replay.Plan));
    }

    [Fact]
    public void TimingShowsTheJuryReferenceOfTheMovedStarterOnly()
    {
        var first = TimingRulesTests.List(4);
        var moved = FisStartOrder.ApplyNewMove(first.Plan, Move(first.Plan, s_jury));
        var snapshot = TimingEngine.Replay(first with { Plan = moved }, [], [], 1, 2);
        Assert.Equal(s_jury.Reference, snapshot.Results.Single(x => x.CompetitorId == moved.Entries[2].Entrant.CompetitorId).JuryReference);
        Assert.Equal(3, snapshot.Results.Count(x => x.JuryReference is null));
        var plain = TimingEngine.Replay(first, [], [], 1, 2);
        Assert.All(plain.Results, x => Assert.Null(x.JuryReference));
    }

    private async Task<(SeriesWorkspace Workspace, StartListPlan Plan, StartListDesk Desk)> SeedAsync(string name)
    {
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await workspace.CreateAsync(PathFor(name), new("Synthetic", "Test", "Test", s_race.Date, s_race.Date, "FIN", "2026/27"));
        series = await workspace.SaveCompetitionAsync(null, s_race, series.Revision);
        var competitionId = series.Competitions[0].Id;
        var entrants = new List<DrawEntrant>();
        var revision = series.Revision;
        foreach (var entrant in Entrants(4))
        {
            var saved = await workspace.SaveDeskRowAsync(null, entrant.Athlete, competitionId, true, null, revision);
            revision = saved.Revision;
            entrants.Add(entrant with { CompetitorId = saved.Value.Id });
        }
        var plan = FisStartOrder.FirstRun(competitionId, s_race, Gender.Female, entrants, s_points, new(), "jury-store-seed");
        var desk = await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Draw", s_at));
        return (workspace, plan, desk);
    }

    [Fact]
    public async Task StoreRefusesAMoveWithoutJuryDecisionAndKeepsTheDecisionAcrossBackupAndAudit()
    {
        var (workspace, drawn, desk) = await SeedAsync("jury.ost");
        await using var _ = workspace;
        // A move built without the Jury decision (as a legacy replay would be) is not accepted as a new change.
        var bare = FisStartOrder.Apply(drawn, Move(drawn, null));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(bare, desk.SeriesRevision, "Operator", "Move", s_at)));
        var unchanged = await workspace.ReadStartListsAsync(drawn.CompetitionId);
        Assert.Equal(desk.SeriesRevision, unchanged.SeriesRevision);
        Assert.Single(unchanged.Revisions);

        var moved = FisStartOrder.ApplyNewMove(drawn, Move(drawn, s_jury));
        desk = await workspace.SaveStartListAsync(new(moved, desk.SeriesRevision, "Operator", "Move", s_at));
        Assert.Equal(2, desk.Revisions.Count);
        var backup = PathFor("jury-transfer.ost");
        await workspace.BackupAsync(backup);
        await workspace.OpenAsync(backup);
        var reopened = (await workspace.ReadStartListsAsync(drawn.CompetitionId)).Revisions.Single(x => x.Revision == 2).Plan;
        var change = Assert.Single(reopened.Changes!);
        Assert.Equal(s_jury, change.Jury);
        Assert.Equal("Late at the gate", change.Reason);
        Assert.Equal(moved.Entries, reopened.Entries);

        var reader = new SqliteAuditTrailReader();
        var record = Assert.Single((await reader.ReadAsync(backup, new(Source: "StartLists", Search: "Jury decision 4/2026"))).Records);
        Assert.Equal("Revision 2 · Move · Jury Jury decision 4/2026", record.Summary);
        // The recorded move operator is shown and filterable next to the account that saved the revision.
        Assert.Equal("Jury secretary (saved by Operator)", record.Operator);
        Assert.Equal(record.Reference, Assert.Single((await reader.ReadAsync(backup, new(Source: "StartLists", Operator: "Jury secretary"))).Records).Reference);
        Assert.Equal(record.Reference, Assert.Single((await reader.ReadAsync(backup, new(Source: "StartLists", Operator: "Operator"))).Records,
            x => x.Summary.Contains("Jury", StringComparison.Ordinal)).Reference);
        Assert.Equal("Operator", Assert.Single((await reader.ReadAsync(backup, new(Source: "StartLists", Search: "Draw"))).Records).Operator);
        var detail = await reader.ReadDetailAsync(backup, record.Reference);
        Assert.Contains("\"Reference\": \"Jury decision 4/2026\"", detail.Text, StringComparison.Ordinal);
        Assert.Contains("\"Operator\": \"Jury secretary\"", detail.Text, StringComparison.Ordinal);
        Assert.Contains("\"At\": \"2026-09-26T17:30:00", detail.Text, StringComparison.Ordinal);
        Assert.Contains("\"Reason\": \"Late at the gate\"", detail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Jury", (await reader.ReadAsync(backup, new(Source: "StartLists", Search: "Draw"))).Records.Single().Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EarlierMoveWithoutJuryMetadataStillOpensReplaysAndAllowsLaterChanges()
    {
        var (workspace, drawn, desk) = await SeedAsync("legacy.ost");
        var legacy = FisStartOrder.Apply(drawn, Move(drawn, null));
        var path = PathFor("legacy.ost");
        desk = await workspace.SaveStartListAsync(new(FisStartOrder.ApplyNewMove(drawn, Move(drawn, s_jury)), desk.SeriesRevision, "Operator", "Move", s_at));
        await workspace.DisposeAsync();
        // Rewrite the saved revision as a file from before the Jury decision was recorded.
        var legacyJson = JsonSerializer.Serialize(legacy with { Entries = [] });
        Assert.DoesNotContain("Jury", legacyJson, StringComparison.Ordinal);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE StartLists SET PlanJson=$json WHERE Revision=2";
            command.Parameters.AddWithValue("$json", legacyJson);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore());
        await reopened.OpenAsync(path);
        var read = await reopened.ReadStartListsAsync(drawn.CompetitionId);
        var saved = read.Revisions.Single(x => x.Revision == 2);
        Assert.Null(Assert.Single(saved.Plan.Changes!).Jury);
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(saved.Plan));
        // The legacy move is carried into a later revision unchanged; a second move still needs its Jury decision.
        var renumbered = FisStartOrder.Apply(saved.Plan, new(StartListChangeKind.AssignBibs, "Bibs", FirstBib: 21));
        var next = await reopened.SaveStartListAsync(new(renumbered, read.SeriesRevision, "Operator", "Bibs", s_at));
        Assert.Equal(3, next.Revisions.Count);
        var another = FisStartOrder.Apply(renumbered, new(StartListChangeKind.Move, "Again", renumbered.Entries[3].Entrant.CompetitorId, 1));
        await Assert.ThrowsAsync<DomainValidationException>(() => reopened.SaveStartListAsync(new(another, next.SeriesRevision, "Operator", "Again", s_at)));
    }

    [Fact]
    public async Task RepeatedDocumentedMoveSavesInRunOneAndTwoAndIsAttributedToItsOperator()
    {
        foreach (var runNumber in new[] { 1, 2 })
        {
            var (workspace, plan, desk) = await SeedAsync($"repeat-{runNumber}.ost");
            await using var _ = workspace;
            var path = PathFor($"repeat-{runNumber}.ost");
            if (runNumber == 2)
            {
                desk = await workspace.MarkRunStartedAsync(desk.Revisions.Single().Id, desk.SeriesRevision, "Starter", s_at);
                var finishes = plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray();
                plan = FisStartOrder.SecondRun(desk.Revisions.Single(), finishes);
                desk = await workspace.SaveStartListAsync(new(plan, desk.SeriesRevision, "Operator", "Run 2", s_at));
            }
            var id = plan.Entries[0].Entrant.CompetitorId;
            var toThree = new StartListChange(StartListChangeKind.Move, "Late at the gate", id, 3, Jury: s_jury);
            var toOne = new StartListChange(StartListChangeKind.Move, "Late at the gate", id, 1, Jury: s_jury);
            var steps = new[] { FisStartOrder.ApplyNewMove(plan, toThree) };
            steps = [.. steps, FisStartOrder.ApplyNewMove(steps[0], toOne)];
            steps = [.. steps, FisStartOrder.ApplyNewMove(steps[1], toThree)];
            var revision = desk.SeriesRevision;
            foreach (var step in steps)
            { revision = (await workspace.SaveStartListAsync(new(step, revision, "Saving operator", "Move", s_at))).SeriesRevision; }
            var saved = (await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions.Where(x => x.Plan.RunNumber == runNumber).MaxBy(x => x.Revision)!;
            Assert.Equal(3, saved.Plan.Changes!.Count);
            Assert.Equal(steps[2].Entries.Select(x => x.Entrant.CompetitorId), saved.Plan.Entries.Select(x => x.Entrant.CompetitorId));
            Assert.Equal(id, saved.Plan.Entries[2].Entrant.CompetitorId);
            // Every save of the sequence, the repeated one included, is a new decision by the Jury operator.
            await workspace.BackupAsync(path + ".bak");
            var records = (await new SqliteAuditTrailReader().ReadAsync(path + ".bak", new(Source: "StartLists"))).Records
                .Where(x => x.Summary.Contains("Jury", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, records.Length);
            Assert.All(records, x => Assert.Equal("Jury secretary (saved by Saving operator)", x.Operator));
            // The repeated move still cannot be slipped in before a reordering of the recorded ones.
            var juryB = new JuryDecision("Jury decision 5/2026", "Jury member", s_jury.At.AddMinutes(5));
            var other = new StartListChange(StartListChangeKind.Move, "B late", plan.Entries[1].Entrant.CompetitorId, 4, Jury: juryB);
            var withOther = FisStartOrder.ApplyNewMove(steps[2], other);
            revision = (await workspace.SaveStartListAsync(new(withOther, revision, "Saving operator", "Move B", s_at))).SeriesRevision;
            var reordered = FisStartOrder.Apply(FisStartOrder.Apply(plan, other), toThree);
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(reordered, revision, "Saving operator", "Swap", s_at)));
        }
    }

    [Fact]
    public async Task ReorderingDocumentedMovesIsRefusedAndBibAssignmentKeepsItsOwnOperator()
    {
        var (workspace, drawn, desk) = await SeedAsync("reorder.ost");
        await using var _ = workspace;
        var juryB = new JuryDecision("Jury decision 5/2026", "Jury member", s_jury.At.AddMinutes(5));
        var first = new StartListChange(StartListChangeKind.Move, "A late", drawn.Entries[0].Entrant.CompetitorId, 3, Jury: s_jury);
        var second = new StartListChange(StartListChangeKind.Move, "B late", drawn.Entries[1].Entrant.CompetitorId, 3, Jury: juryB);
        var forward = FisStartOrder.ApplyNewMove(FisStartOrder.ApplyNewMove(drawn, first), second);
        desk = await workspace.SaveStartListAsync(new(forward, desk.SeriesRevision, "Operator", "Moves", s_at));
        Assert.Equal(2, desk.Revisions.Count);
        // The same two documented moves in the opposite order give another start order without a new decision.
        var reversed = FisStartOrder.Apply(FisStartOrder.Apply(drawn, second), first);
        Assert.NotEqual(forward.Entries.Select(x => x.Entrant.CompetitorId), reversed.Entries.Select(x => x.Entrant.CompetitorId));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(reversed, desk.SeriesRevision, "Operator", "Swap", s_at)));
        var after = await workspace.ReadStartListsAsync(drawn.CompetitionId);
        Assert.Equal(desk.SeriesRevision, after.SeriesRevision);
        Assert.Equal(2, after.Revisions.Count);

        // A bib assignment by another operator keeps both moves but is not attributed to the Jury operators.
        var renumbered = FisStartOrder.Apply(forward, new(StartListChangeKind.AssignBibs, "Bibs", FirstBib: 21));
        await workspace.SaveStartListAsync(new(renumbered, after.SeriesRevision, "Bib operator", "Bibs", s_at.AddHours(1)));
        var backup = PathFor("reorder-backup.ost");
        await workspace.BackupAsync(backup);
        var reader = new SqliteAuditTrailReader();
        var records = (await reader.ReadAsync(backup, new(Source: "StartLists"))).Records;
        Assert.Equal("Bib operator", Assert.Single(records, x => x.Summary.StartsWith("Revision 3", StringComparison.Ordinal)).Operator);
        var moveOperator = Assert.Single(records, x => x.Summary.StartsWith("Revision 2", StringComparison.Ordinal)).Operator;
        Assert.Contains("Jury member", moveOperator, StringComparison.Ordinal);
        Assert.Contains("Jury secretary", moveOperator, StringComparison.Ordinal);
        Assert.EndsWith("(saved by Operator)", moveOperator, StringComparison.Ordinal);
        Assert.DoesNotContain((await reader.ReadAsync(backup, new(Source: "StartLists", Operator: "Jury secretary"))).Records,
            x => x.Summary.StartsWith("Revision 3", StringComparison.Ordinal));
    }

    [Fact]
    public void RunThreeMoveKeepsItsReasonOnlyRule()
    {
        var plan = Draw() with { RunNumber = 3 };
        var moved = FisStartOrder.ApplyNewMove(plan, Move(plan, null));
        Assert.Null(Assert.Single(moved.Changes!).Jury);
        Assert.Equal(plan.Entries[0].Entrant.CompetitorId, moved.Entries[2].Entrant.CompetitorId);
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(plan, Move(plan, null, " ")));
        var second = FisStartOrder.SecondRun(TimingRulesTests.List(4), TimingRulesTests.List(4).Plan.Entries
            .Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 6000 + e.Bib * 100)).ToArray());
        Assert.Equal(2, second.RunNumber);
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ApplyNewMove(second, Move(second, null)));
    }

    [Fact]
    public async Task RunThreeRepeatedMoveStillSavesAsBefore()
    {
        var race = new CompetitionValues("Synthetic club race", "CR1", new(2026, 11, 7), Discipline.GiantSlalom, RaceType.Club, 3, 0);
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await using var _ = workspace;
        var series = await workspace.CreateAsync(PathFor("run3.ost"), new("Synthetic", "Test", "Test", race.Date, race.Date, "FIN", "2026/27"));
        series = await workspace.SaveCompetitionAsync(null, race, series.Revision);
        var competitionId = series.Competitions[0].Id;
        var entrants = new List<DrawEntrant>();
        var revision = series.Revision;
        foreach (var i in Enumerable.Range(1, 4))
        {
            var e = new DrawEntrant(new Guid(i, 0, 0, new byte[8]), new($"ATHLETE{i}", "Test", 2014, $"{200000 + i}", null, "Synthetic", Gender.Female), null, "N10");
            var saved = await workspace.SaveDeskRowAsync(null, e.Athlete, competitionId, true, null, revision);
            revision = saved.Revision;
            entrants.Add(e with { CompetitorId = saved.Value.Id });
        }
        static StartOrderSetup Setup(LaterRunSetting? later = null) => new([new("N10", ["N10"], new(), later ?? new(), "seed", null)]);
        var first = FlexStartOrder.FirstRun(competitionId, race, null, entrants, PointsListSource.None, new(), Setup());
        var desk = await workspace.SaveStartListAsync(new(first, revision, "Operator", "Draw", s_at));
        desk = await workspace.MarkRunStartedAsync(desk.Revisions.Single().Id, desk.SeriesRevision, "Starter", s_at);
        var second = FlexStartOrder.LaterRun(desk.Revisions.Single(), [], Setup());
        desk = await workspace.SaveStartListAsync(new(second, desk.SeriesRevision, "Operator", "Run 2", s_at));
        desk = await workspace.MarkRunStartedAsync(desk.Revisions.Single(x => x.Plan.RunNumber == 2).Id, desk.SeriesRevision, "Starter", s_at);
        var plan = FlexStartOrder.LaterRun(desk.Revisions.Single(x => x.Plan.RunNumber == 2), [], Setup(new(LaterRunKind.SameOrder)));
        Assert.Equal(3, plan.RunNumber);
        var id = plan.Entries[0].Entrant.CompetitorId;
        var toThree = new StartListChange(StartListChangeKind.Move, "Start penalty", id, 3);
        var toOne = new StartListChange(StartListChangeKind.Move, "Start penalty", id, 1);
        var one = FisStartOrder.ApplyNewMove(plan, toThree);
        var two = FisStartOrder.ApplyNewMove(one, toOne);
        var three = FisStartOrder.ApplyNewMove(two, toThree);
        revision = desk.SeriesRevision;
        foreach (var step in new[] { plan, one, two, three })
        { revision = (await workspace.SaveStartListAsync(new(step, revision, "Operator", "Move", s_at))).SeriesRevision; }
        var saved3 = (await workspace.ReadStartListsAsync(competitionId)).Revisions.Where(x => x.Plan.RunNumber == 3).MaxBy(x => x.Revision)!;
        Assert.Equal(3, saved3.Plan.Changes!.Count);
        Assert.Equal(three.Entries.Select(x => x.Entrant.CompetitorId), saved3.Plan.Entries.Select(x => x.Entrant.CompetitorId));
        Assert.Equal(id, saved3.Plan.Entries[2].Entrant.CompetitorId);
    }

    [Fact]
    public void LegacyMoveKeepsTheFingerprintWrittenBeforeJuryMetadata()
    {
        // The change as an earlier build wrote it, with no Jury member; fingerprints hash this serialization.
        const string id = "00000001-0000-0000-0000-000000000000";
        var change = JsonSerializer.Deserialize<StartListChange>($"{{\"Kind\":0,\"Reason\":\"Late at the gate\",\"CompetitorId\":\"{id}\",\"ToPosition\":3,\"FirstBib\":null,\"SkippedBibs\":null}}")!;
        Assert.Null(change.Jury);
        var written = JsonSerializer.Serialize(change);
        Assert.DoesNotContain("Jury", written, StringComparison.Ordinal);
        Assert.Equal(written, JsonSerializer.Serialize(JsonSerializer.Deserialize<StartListChange>(written)));
        var plan = FisStartOrder.FirstRun(new Guid(99, 0, 0, new byte[8]), s_race, Gender.Female, Entrants(4), s_points, new(), "jury-seed");
        var legacyPlan = FisStartOrder.WithChanges(plan, [change]) with { Changes = [change] };
        var data = new TimingReplayData(new(new Guid(77, 0, 0, new byte[8]), 1, DateTimeOffset.UnixEpoch, null, "Operator", "Draw", legacyPlan), [], [], []);
        // Fixed value computed by the code before Jury metadata existed, for this synthetic approved result.
        const string beforeJuryMetadata = "44533D5F665B10CCF92A5ED731404C1B6DCF0786734E22AC6C533F1BD5FBD029";
        Assert.Equal(beforeJuryMetadata, ResultSourceFingerprint.Create(data));
        // Reopening reads the stored plan back; the fingerprint, and so the approval it belongs to, is unchanged.
        var stored = JsonSerializer.Deserialize<StartListPlan>(JsonSerializer.Serialize(legacyPlan))!;
        Assert.Equal(beforeJuryMetadata, ResultSourceFingerprint.Create(data with { List = data.List with { Plan = stored } }));
    }

    [Fact]
    public async Task LegacyMoveCannotCrossADocumentedMove()
    {
        var (workspace, drawn, desk) = await SeedAsync("cross.ost");
        var path = PathFor("cross.ost");
        var a = new StartListChange(StartListChangeKind.Move, "Legacy", drawn.Entries[0].Entrant.CompetitorId, 3);
        var b = new StartListChange(StartListChangeKind.Move, "Documented", drawn.Entries[1].Entrant.CompetitorId, 3, Jury: s_jury);
        desk = await workspace.SaveStartListAsync(new(FisStartOrder.ApplyNewMove(drawn, Move(drawn, s_jury)), desk.SeriesRevision, "Operator", "Move", s_at));
        await workspace.DisposeAsync();
        var legacy = FisStartOrder.Apply(drawn, a);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE StartLists SET PlanJson=$json WHERE Revision=2";
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(legacy with { Entries = [] }));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore());
        await reopened.OpenAsync(path);
        var read = await reopened.ReadStartListsAsync(drawn.CompetitionId);
        var documented = await reopened.SaveStartListAsync(new(FisStartOrder.ApplyNewMove(legacy, b), read.SeriesRevision, "Operator", "Documented", s_at));
        Assert.Equal(3, documented.Revisions.Count);
        // The same two moves in the opposite order give another start order with no new Jury decision.
        var crossed = FisStartOrder.Apply(FisStartOrder.Apply(drawn, b), a);
        Assert.NotEqual(documented.Revisions[^1].Plan.Entries.Select(x => x.Bib), crossed.Entries.Select(x => x.Bib));
        await Assert.ThrowsAsync<DomainValidationException>(() => reopened.SaveStartListAsync(new(crossed, documented.SeriesRevision, "Operator", "Cross", s_at)));
        var after = await reopened.ReadStartListsAsync(drawn.CompetitionId);
        Assert.Equal(documented.SeriesRevision, after.SeriesRevision);
        Assert.Equal(3, after.Revisions.Count);
    }

    [Fact]
    public async Task ReversingLegacyMovesIsRefusedWithoutANewRevision()
    {
        var (workspace, drawn, desk) = await SeedAsync("reverse.ost");
        var path = PathFor("reverse.ost");
        var a = new StartListChange(StartListChangeKind.Move, "First", drawn.Entries[0].Entrant.CompetitorId, 3);
        var b = new StartListChange(StartListChangeKind.Move, "Second", drawn.Entries[1].Entrant.CompetitorId, 3);
        desk = await workspace.SaveStartListAsync(new(FisStartOrder.ApplyNewMove(drawn, Move(drawn, s_jury)), desk.SeriesRevision, "Operator", "Move", s_at));
        await workspace.DisposeAsync();
        var forward = FisStartOrder.Apply(FisStartOrder.Apply(drawn, a), b);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE StartLists SET PlanJson=$json WHERE Revision=2";
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(forward with { Entries = [] }));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore());
        await reopened.OpenAsync(path);
        var read = await reopened.ReadStartListsAsync(drawn.CompetitionId);
        var reversed = FisStartOrder.Apply(FisStartOrder.Apply(drawn, b), a);
        Assert.NotEqual(forward.Entries.Select(x => x.Bib), reversed.Entries.Select(x => x.Bib));
        await Assert.ThrowsAsync<DomainValidationException>(() => reopened.SaveStartListAsync(new(reversed, read.SeriesRevision, "Operator", "Reorder", s_at)));
        var after = await reopened.ReadStartListsAsync(drawn.CompetitionId);
        Assert.Equal(read.SeriesRevision, after.SeriesRevision);
        Assert.Equal(2, after.Revisions.Count);
        // The unchanged history is still accepted.
        var kept = await reopened.SaveStartListAsync(new(FisStartOrder.Apply(forward, new(StartListChangeKind.AssignBibs, "Bibs", FirstBib: 21)),
            read.SeriesRevision, "Operator", "Bibs", s_at));
        Assert.Equal(3, kept.Revisions.Count);
    }
}
