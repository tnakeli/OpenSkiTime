using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// A later-run start list is valid while the order recalculated from the committed results of the run before still equals
// the saved one. Pure decisions are checked on synthetic snapshots; save, mark started, audit and capture start through the
// store with a decoder factory, so the same decision runs inside the write transaction.
public sealed class LaterRunSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-later-run-source", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private string PathFor(string name) { Directory.CreateDirectory(_root); return Path.Combine(_root, name); }

    // ---- pure decision -------------------------------------------------------------------------------------------

    private static TimingSnapshot Snapshot(StartListRevision source, Func<StartListEntry, (TimingStatus Status, long? Hundredths)> result)
        => new(source.Id, 0, source.Plan.Entries.Select(e =>
        {
            var (status, hundredths) = result(e);
            return new TimingResult(e, status, hundredths, null, null, null, string.Empty);
        }).ToArray(), [], []);

    private static (StartListRevision Source, StartListPlan Later) FisPair(int count = 4)
    {
        var source = TimingRulesTests.List(count);
        var finishes = source.Plan.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 6000 + e.Bib * 100)).ToArray();
        return (source, FisStartOrder.SecondRun(source, finishes));
    }

    private static (TimingStatus, long?) Time(StartListEntry e, int dsqBib = 0, int slowBib = 0, long slowTo = 0)
        => e.Bib == dsqBib ? (TimingStatus.DSQ, null) : (TimingStatus.Finished, e.Bib == slowBib ? slowTo : 6000 + e.Bib * 100);

    [Fact]
    public void UnchangedResultsAndOrderPreservingTimeCorrectionAreValid()
    {
        var (source, later) = FisPair();
        Assert.False(LaterRunSource.Evaluate(later, source, Snapshot(source, e => Time(e))).Blocks);
        // Bib 4 is the slowest and starts first; staying slowest keeps the order, so the new time is no reason to refuse.
        Assert.False(LaterRunSource.Evaluate(later, source, Snapshot(source, e => Time(e, slowBib: 4, slowTo: 6450))).Blocks);
        Assert.False(LaterRunSource.Evaluate(later, source, null).Blocks);
    }

    [Fact]
    public void ChangedOrderNamesBibsWithPreviousAndCurrentResultsAndNoPersonNames()
    {
        var (source, later) = FisPair();
        var dsq = LaterRunSource.Evaluate(later, source, Snapshot(source, e => Time(e, dsqBib: 1)));
        Assert.Equal(LaterRunSourceState.OrderChanged, dsq.State);
        Assert.Equal([1], dsq.Bibs);
        Assert.Contains("Run 1 results changed after the Run 2 start list was created", dsq.Message, StringComparison.Ordinal);
        Assert.Contains("Bib 1 1:01.00 → DSQ", dsq.Message, StringComparison.Ordinal);
        // Bib 2 becomes the fastest: the reversed group changes although nobody is classified differently.
        var ranking = LaterRunSource.Evaluate(later, source, Snapshot(source, e => Time(e, slowBib: 2, slowTo: 6050)));
        Assert.True(ranking.Blocks);
        Assert.Contains("Bib 2 1:02.00 → 1:00.50", ranking.Message, StringComparison.Ordinal);
        foreach (var message in new[] { dsq.Message, ranking.Message })
        {
            Assert.DoesNotContain("TEST", message, StringComparison.Ordinal);
            Assert.DoesNotContain("Athlete", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void IncompleteRunNamesTheOpenBibsAndTheRunNumber()
    {
        var (source, later) = FisPair();
        var decision = LaterRunSource.Evaluate(later, source, Snapshot(source, e => e.Bib == 3 ? (TimingStatus.Ready, null) : Time(e)));
        Assert.Equal(LaterRunSourceState.Incomplete, decision.State);
        Assert.Equal([3], decision.Bibs);
        Assert.Contains("Run 1 is incomplete: Bib 3 without a result", decision.Message, StringComparison.Ordinal);
        Assert.Contains("Run 2 start list", decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ManualMovesAreReplayedWhenTheyApplyAndAreReportedByBibWhenTheyDoNot()
    {
        var (source, later) = FisPair();
        var moved = FisStartOrder.Apply(later, new(StartListChangeKind.Move, "Penalty", later.Entries[0].Entrant.CompetitorId, 3));
        // Same results: the move comes back and the order equals the saved one.
        var same = LaterRunSource.ReplayMoves(later, moved);
        Assert.False(same.HasUnreplayable);
        Assert.Single(same.Replayed);
        Assert.True(LaterRunSource.SameOrder(moved.Entries, same.Plan.Entries));
        // The saved moved list stays valid against unchanged results, so an unrelated audit change does not block it.
        Assert.False(LaterRunSource.Evaluate(moved, source, Snapshot(source, e => Time(e))).Blocks);
        // The moved competitor (bib 4) is disqualified: the move cannot be replayed and is named by bib.
        var finishes = Snapshot(source, e => Time(e, dsqBib: 4)).ToRunFinishes();
        var recreated = FisStartOrder.SecondRun(source, finishes);
        var replay = LaterRunSource.ReplayMoves(recreated, moved);
        Assert.Equal(["Bib 4 to position 3"], replay.Unreplayable);
        Assert.Empty(replay.Replayed);
        Assert.Null(replay.Plan.Changes);
        Assert.DoesNotContain("TEST", replay.Unreplayable[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ThirdRunIsCheckedAgainstTheSecondRunOnly()
    {
        var race = new CompetitionValues("Synthetic race", "YR1", new(2026, 11, 7), Discipline.GiantSlalom, RaceType.Club, 3, 0);
        var entrants = Enumerable.Range(1, 4).Select(i => new DrawEntrant(new Guid(i, 0, 0, new byte[8]),
            new($"ATHLETE{i}", "Test", 2014, $"{200000 + i}", null, "Synthetic", Gender.Female), null, "N10")).ToArray();
        var reverse = new StartOrderSetup([new("N10", ["N10"], new(), new(LaterRunKind.ReverseResults, null), "seed")]);
        var run1 = FlexStartOrder.FirstRun(Guid.NewGuid(), race, null, entrants, PointsListSource.None, new(), reverse);
        var first = new StartListRevision(Guid.NewGuid(), 1, TimingRulesTests.At, null, "Test", "Fixture", run1);
        var run2 = FlexStartOrder.LaterRun(first, run1.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 5000 + e.Bib * 10)).ToArray(), reverse);
        var second = new StartListRevision(Guid.NewGuid(), 1, TimingRulesTests.At, null, "Test", "Fixture", run2);
        var results2 = run2.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 5000 + e.Bib * 10)).ToArray();
        var run3 = FlexStartOrder.LaterRun(second, results2, reverse);
        Assert.Equal(3, run3.RunNumber);
        Assert.False(LaterRunSource.Evaluate(run3, second, Snapshot(second, e => (TimingStatus.Finished, 5000 + e.Bib * 10L))).Blocks);
        var changed = LaterRunSource.Evaluate(run3, second, Snapshot(second, e => e.Bib == 2 ? (TimingStatus.DSQ, null) : (TimingStatus.Finished, 5000 + e.Bib * 10L)));
        Assert.True(changed.Blocks);
        Assert.Contains("Run 2 results changed after the Run 3 start list was created", changed.Message, StringComparison.Ordinal);
        Assert.Contains("Bib 2 ", changed.Message, StringComparison.Ordinal);
        // A club list ordered without results does not depend on the run before at all.
        var independentSetup = new StartOrderSetup([new("N10", ["N10"], new(), new(LaterRunKind.SameOrder), "seed")]);
        var independent = FlexStartOrder.LaterRun(second, [], independentSetup);
        Assert.False(LaterRunSource.Evaluate(independent, second, Snapshot(second, e => (TimingStatus.DSQ, null))).Blocks);
    }

    // ---- through the store ---------------------------------------------------------------------------------------

    private static CaptureOptions SimulatorOptions() => new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true);

    // A queue move is a decision of real timing; the training/real separation keeps simulators out of such a run.
    private static CaptureOptions RealOptions() => new("Test", "Synthetic", TimingRulesTests.Date);

    private static SeriesWorkspace NewWorkspace() => new(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());

    private sealed record Race(StartListRevision First, StartListRevision Started, StartListRevision Second);

    // Run 1 timed with synthetic corrections (bib n: 60.00 + n seconds), Run 2 saved from those results.
    private async Task<Race> PrepareAsync(SeriesWorkspace workspace, string name)
    {
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor(name), 4);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        await timing.StopAsync();
        foreach (var entry in first.Plan.Entries)
        { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib * 100), "Operator", "Synthetic time"); }
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var second = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        return new(first, started, second);
    }

    private static async Task<StartListRevision> LatestRun2Async(SeriesWorkspace workspace, Race race)
        => (await workspace.ReadStartListsAsync(race.First.Plan.CompetitionId)).Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;

    private static async Task CorrectRun1Async(SeriesWorkspace workspace, Race race, Func<TimingWorkspace, Task> change)
    {
        await workspace.Timing!.SelectRunAsync(race.First.Id);
        await change(workspace.Timing);
    }

    // Everything that starts or saves Run 2 must agree: allowed, or refused with this text.
    private static async Task AssertRun2AllowedAsync(SeriesWorkspace workspace, Race race)
    {
        var list = await LatestRun2Async(workspace, race);
        var desk = await workspace.SaveStartListAsync(new(list.Plan, (await workspace.ReadAsync()).Revision, "Operator", "Same order", TimingRulesTests.At, list.SourceTimingVersion));
        list = desk.Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;
        await workspace.Timing!.SelectRunAsync(list.Id);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        Assert.True(workspace.Timing.IsActive);
        await workspace.Timing.StopAsync();
        await workspace.MarkRunStartedAsync(list.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
    }

    private static async Task<string> AssertRun2RefusedAsync(SeriesWorkspace workspace, Race race)
    {
        var list = await LatestRun2Async(workspace, race);
        var save = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(
            new(list.Plan, workspace.ReadAsync().Result.Revision, "Operator", "Same order", TimingRulesTests.At, list.SourceTimingVersion)));
        var mark = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.MarkRunStartedAsync(list.Id, workspace.ReadAsync().Result.Revision, "Operator", TimingRulesTests.At));
        await workspace.Timing!.SelectRunAsync(list.Id);
        var start = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.Timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator"));
        Assert.False(workspace.Timing.IsActive);
        Assert.Equal(save.Message, mark.Message);
        Assert.Equal(save.Message, start.Message);
        foreach (var banned in new[] { "TEST", "Athlete" }) { Assert.DoesNotContain(banned, save.Message, StringComparison.Ordinal); }
        return save.Message;
    }

    [Fact]
    public async Task AuditChangeThatLeavesResultsUnchangedDoesNotBlockRun2()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "unchanged.ost");
        // Set a status and undo it: Run 1 audit grew, no result changed.
        await CorrectRun1Async(workspace, race, async timing =>
        {
            await timing.CorrectStatusesAsync([race.First.Plan.Entries[0].Bib], TimingStatus.DNF, "Operator", "Mistake");
            await timing.UndoAsync(timing.Snapshot!.Audit[^1].Id, "Operator", "Undo");
        });
        await AssertRun2AllowedAsync(workspace, race);
    }

    [Fact]
    public async Task TimeCorrectionThatKeepsTheRun2OrderDoesNotBlockRun2()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "kept-order.ost");
        var slowest = race.First.Plan.Entries.Single(x => x.Bib == 4).Entrant.CompetitorId;
        await CorrectRun1Async(workspace, race, t => t.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest, Hundredths: 6450), "Operator", "Retimed"));
        await AssertRun2AllowedAsync(workspace, race);
    }

    [Fact]
    public async Task OrderChangingCorrectionBlocksSaveMarkStartedAndCaptureWithTheSameBibMessage()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "order-changed.ost");
        await CorrectRun1Async(workspace, race, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"));
        var message = await AssertRun2RefusedAsync(workspace, race);
        Assert.Contains("Run 1 results changed after the Run 2 start list was created", message, StringComparison.Ordinal);
        Assert.Contains("Bib 1 1:01.00 → DSQ", message, StringComparison.Ordinal);
        // Recreating the list from the corrected results is allowed and then starts.
        var corrected = TimingReplay.Restore(await workspace.ReadTimingAsync(race.First.Id), new AlgeDecoderFactory());
        await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(race.Started, corrected.ToRunFinishes()), (await workspace.ReadAsync()).Revision,
            "Operator", "Recreate", TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(race.First.Id))));
        await AssertRun2AllowedAsync(workspace, race);
    }

    [Fact]
    public async Task IncompleteRunBlocksRun2AndNamesTheOpenBibs()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "incomplete.ost");
        await CorrectRun1Async(workspace, race, async timing =>
        {
            var target = race.First.Plan.Entries.Single(x => x.Bib == 2).Entrant.CompetitorId;
            var audit = timing.Snapshot!.Audit.Last(x => x.After.Kind == DecisionKind.Time && x.After.CompetitorId == target);
            await timing.UndoAsync(audit.Id, "Operator", "Wrong entry");
        });
        var message = await AssertRun2RefusedAsync(workspace, race);
        Assert.Contains("Run 1 is incomplete: Bib 2 without a result", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueueMoveAndEmptyCaptureDoNotBypassValidationAndTheListCanBeRedrawn()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "queue-move.ost");
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(race.Second.Id);
        await timing.MoveWaitingAsync(race.Second.Plan.Entries[1].Bib, 1, "Operator");
        // An empty session, opened and closed, is no timing either.
        await timing.StartAsync(new SimulatorTimingSource(), RealOptions(), "Operator");
        await timing.StopAsync();
        var queued = (await workspace.ReadStartListsAsync(race.First.Plan.CompetitionId)).Revisions.Single(x => x.Id == race.Second.Id);
        Assert.False(queued.HasCapture);
        await CorrectRun1Async(workspace, race, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"));
        await timing.SelectRunAsync(race.Second.Id);
        var refused = await Assert.ThrowsAsync<DomainValidationException>(() => timing.StartAsync(new SimulatorTimingSource(), RealOptions(), "Operator"));
        Assert.Contains("Bib 1 1:01.00 → DSQ", refused.Message, StringComparison.Ordinal);
        var corrected = TimingReplay.Restore(await workspace.ReadTimingAsync(race.First.Id), new AlgeDecoderFactory());
        var redrawn = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(race.Started, corrected.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, "Operator", "Redraw", TimingRulesTests.At,
            TimingReplay.InputVersion(await workspace.ReadTimingAsync(race.First.Id))))).Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;
        Assert.Equal(race.Second.Revision + 1, redrawn.Revision);
        await timing.SelectRunAsync(redrawn.Id);
        await timing.StartAsync(new SimulatorTimingSource(), RealOptions(), "Operator");
        Assert.True(timing.IsActive);
        await timing.StopAsync();
    }

    [Fact]
    public async Task ResultsReadBeforeACorrectionCannotBeSavedAfterItWasCommitted()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "stale.ost");
        await workspace.Timing!.SelectRunAsync(race.First.Id);
        var stale = workspace.Timing.Snapshot!.ToRunFinishes();
        await workspace.Timing.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision");
        var revision = (await workspace.ReadAsync()).Revision;
        var version = TimingReplay.InputVersion(await workspace.ReadTimingAsync(race.First.Id));
        var error = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(
            new(FisStartOrder.SecondRun(race.Started, stale), revision, "Operator", "Stale", TimingRulesTests.At, version)));
        Assert.Contains("Bib 1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualMoveSurvivesAnUnrelatedRun1ChangeAndCapturedRun2KeepsReconnecting()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "manual-move.ost");
        var moved = FisStartOrder.Apply(race.Second.Plan, new(StartListChangeKind.Move, "Penalty", race.Second.Plan.Entries[0].Entrant.CompetitorId, 3, Jury: new JuryDecision("Jury decision 5", "Jury secretary", TimingRulesTests.At)));
        await workspace.SaveStartListAsync(new(moved, (await workspace.ReadAsync()).Revision, "Operator", "Move", TimingRulesTests.At, race.Second.SourceTimingVersion));
        var slowest = race.First.Plan.Entries.Single(x => x.Bib == 4).Entrant.CompetitorId;
        await CorrectRun1Async(workspace, race, t => t.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest, Hundredths: 6450), "Operator", "Retimed"));
        await AssertRun2AllowedAsync(workspace, race);
        // Run 2 is started now; a later order-changing correction on Run 1 does not strand its capture.
        await CorrectRun1Async(workspace, race, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Late jury decision"));
        await workspace.Timing!.SelectRunAsync((await LatestRun2Async(workspace, race)).Id);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        Assert.True(workspace.Timing.IsActive);
        await workspace.Timing.StopAsync();
    }


    // ---- classification of prior-run input, reclassification and saved versions --------------------------------------

    [Fact]
    public void ReclassifiedNonFinisherBlocksBecauseOfficialResultsCannotAssembleIt()
    {
        var source = TimingRulesTests.List(4);
        (TimingStatus, long?) Bib4(StartListEntry e, TimingStatus status)
            => e.Bib == 4 ? (status, null) : (TimingStatus.Finished, 6000 + e.Bib * 100L);
        var dnfSource = Snapshot(source, e => Bib4(e, TimingStatus.DNF));
        var later = FisStartOrder.SecondRun(source, dnfSource.ToRunFinishes());
        Assert.False(LaterRunSource.Evaluate(later, source, dnfSource).Blocks);
        // DNF to DSQ leaves the Run 2 order alone, but FIS results could not be assembled after Run 2: refused while redrawable.
        var decision = LaterRunSource.Evaluate(later, source, Snapshot(source, e => Bib4(e, TimingStatus.DSQ)));
        Assert.True(decision.Blocks);
        Assert.Equal([4], decision.Bibs);
        Assert.Contains("Bib 4 DNF → DSQ", decision.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("results/v2:audit=3", "results/v2:audit=5", true)]
    [InlineData("results/v2:audit=5", "results/v2:audit=5", true)]
    [InlineData("results/v2:audit=6", "results/v2:audit=5", false)]
    [InlineData("results/v2:audit=x", "results/v2:audit=5", false)]
    [InlineData("garbage", "results/v2:audit=5", false)]
    [InlineData("", "results/v2:audit=5", false)]
    [InlineData(null, "results/v2:audit=5", false)]
    [InlineData("packets=4;closed=1:audit=2", "results/v2:audit=5", true)]
    public void SavedVersionMustNameAnExistingAuditPosition(string? saved, string current, bool plausible)
        => Assert.Equal(plausible, TimingReplay.InputVersionPlausible(saved, current));

    [Fact]
    public async Task ManualResultsWithoutADeviceSessionAreGuardedAndQueueOnlyActivityIsNotTiming()
    {
        // Results entered by corrections only, with no capture session at all: a rank-changing correction still blocks Run 2.
        await using var workspace = NewWorkspace();
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("manual.ost"), 4);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        foreach (var entry in first.Plan.Entries)
        { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib * 100), "Operator", "Synthetic time"); }
        Assert.Empty((await workspace.ReadTimingAsync(first.Id)).Sessions);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single();
        var second = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        await timing.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision");
        var refused = await Assert.ThrowsAsync<DomainValidationException>(
            async () => await workspace.MarkRunStartedAsync(second.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At));
        Assert.Contains("Bib 1 1:01.00 → DSQ", refused.Message, StringComparison.Ordinal);

        // Pasted results with an empty session and a queue move on the run before are not timing: nothing guards the list.
        await using var pasted = NewWorkspace();
        var run1 = await TimingStorageTests.SeedAsync(pasted, PathFor("pasted.ost"), 4);
        await pasted.MarkRunStartedAsync(run1.Id, (await pasted.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        await pasted.Timing!.SelectRunAsync(run1.Id);
        await pasted.Timing.StartAsync(new SimulatorTimingSource(), RealOptions(), "Operator");
        await pasted.Timing.StopAsync();
        await pasted.Timing.MoveWaitingAsync(run1.Plan.Entries[1].Bib, 1, "Operator");
        var data = await pasted.ReadTimingAsync(run1.Id);
        Assert.NotEmpty(data.Audit);
        Assert.False(TimingReplay.HasSourceTiming(data, new AlgeDecoderFactory()));
        var external = run1.Plan.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 6000 + e.Bib * 100)).ToArray();
        var saved = (await pasted.SaveStartListAsync(new(FisStartOrder.SecondRun((await pasted.ReadStartListsAsync(run1.Plan.CompetitionId)).Revisions.Single(), external),
            (await pasted.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At, null))).Revisions.Single(x => x.Plan.RunNumber == 2);
        await pasted.MarkRunStartedAsync(saved.Id, (await pasted.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
    }

    [Fact]
    public async Task SaveNeedsTheVersionOfTheCapturedResultsItWasBuiltFrom()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "versions.ost");
        var plan = race.Second.Plan;
        var revision = (await workspace.ReadAsync()).Revision;
        var missing = await Assert.ThrowsAsync<DomainValidationException>(
            () => workspace.SaveStartListAsync(new(plan, revision, "Operator", "No version", TimingRulesTests.At, null)));
        Assert.Contains("Reload the Run 1 results", missing.Message, StringComparison.Ordinal);
        // An order-preserving correction after the list was saved: results that lag behind may not carry the newest version.
        var slowest = race.First.Plan.Entries.Single(x => x.Bib == 4).Entrant.CompetitorId;
        await CorrectRun1Async(workspace, race, t => t.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest, Hundredths: 6450), "Operator", "Retimed"));
        var newest = TimingReplay.InputVersion(await workspace.ReadTimingAsync(race.First.Id));
        revision = (await workspace.ReadAsync()).Revision;
        var misaligned = await Assert.ThrowsAsync<DomainValidationException>(
            () => workspace.SaveStartListAsync(new(plan, revision, "Operator", "Stale results", TimingRulesTests.At, newest)));
        Assert.Contains("do not match the committed timing", misaligned.Message, StringComparison.Ordinal);
        // The older version stays valid.
        await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Same results", TimingRulesTests.At, race.Second.SourceTimingVersion));
    }

    [Fact]
    public async Task ConcurrentCorrectionAgainstSaveIsDecidedOnCommittedData()
    {
        for (var round = 0; round < 3; round++)
        {
            var name = $"concurrent-save-{round}.ost";
            await using var workspace = NewWorkspace();
            var race = await PrepareAsync(workspace, name);
            await using var other = NewWorkspace();
            await other.OpenAsync(PathFor(name));
            await other.Timing!.SelectRunAsync(race.First.Id);
            var revision = (await workspace.ReadAsync()).Revision;
            var gate = new TaskCompletionSource();
            var save = Task.Run(async () =>
            {
                await gate.Task;
                try { await workspace.SaveStartListAsync(new(race.Second.Plan, revision, "Operator", "Same order", TimingRulesTests.At, race.Second.SourceTimingVersion)); return (Exception?)null; }
                catch (Exception ex) when (ex is DomainValidationException or SeriesConflictException) { return ex; }
            });
            var correct = Task.Run(async () =>
            {
                await gate.Task;
                await other.Timing.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision");
            });
            gate.SetResult();
            await correct; // the correction always commits
            var failure = await save;
            var latest = await LatestRun2Async(workspace, race);
            // A save either committed before the correction (a new revision) or was refused on the committed correction; it
            // never leaves a revision that was written after it from stale results.
            if (failure is null) { Assert.Equal(race.Second.Revision + 1, latest.Revision); }
            else
            {
                Assert.Equal(race.Second.Revision, latest.Revision);
                Assert.True(failure is SeriesConflictException || failure.Message.Contains("Bib 1", StringComparison.Ordinal), failure.Message);
            }
            var message = await AssertRun2RefusedAsync(workspace, race);
            Assert.Contains("Bib 1 1:01.00 → DSQ", message, StringComparison.Ordinal);
        }
        // Capture start and corrections in different processes exclude each other through the capture lease (the second one
        // is refused with "Another instance is capturing"), so that boundary is decided sequentially on committed data:
        // see OrderChangingCorrectionBlocksSaveMarkStartedAndCaptureWithTheSameBibMessage and the queue-move test.
    }

    private static long Count(string path, string table)
    {
        using var sql = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        sql.Open();
        using var command = sql.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)command.ExecuteScalar()!;
    }

    // Observes which write commits first in the file. A save that was validated on the old order must never commit after the
    // correction that changed it; when both commits are seen in the same poll nothing is asserted for that round.
    [Fact]
    public async Task ASaveNeverCommitsAfterTheOrderChangingCorrectionItWasValidatedBefore()
    {
        var decided = 0;
        for (var round = 0; round < 6; round++)
        {
            var name = $"commit-order-{round}.ost";
            var path = PathFor(name);
            await using var workspace = NewWorkspace();
            var race = await PrepareAsync(workspace, name);
            await using var other = NewWorkspace();
            await other.OpenAsync(path);
            await other.Timing!.SelectRunAsync(race.First.Id);
            var revision = (await workspace.ReadAsync()).Revision;
            var audits = Count(path, "TimingAudit");
            var lists = Count(path, "StartLists");
            var first = "";
            using var stop = new CancellationTokenSource();
            var gate = new TaskCompletionSource();
            var watcher = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested && first.Length == 0)
                {
                    var corrected = Count(path, "TimingAudit") > audits;
                    var saved = Count(path, "StartLists") > lists;
                    if (corrected && !saved) { first = "correction"; }
                    else if (saved && !corrected) { first = "save"; }
                    else if (saved && corrected) { first = "both"; }
                    await Task.Yield();
                }
            });
            var save = Task.Run(async () =>
            {
                await gate.Task;
                try { await workspace.SaveStartListAsync(new(race.Second.Plan, revision, "Operator", "Same order", TimingRulesTests.At, race.Second.SourceTimingVersion)); return (Exception?)null; }
                catch (Exception ex) when (ex is DomainValidationException or SeriesConflictException) { return ex; }
            });
            var correct = Task.Run(async () => { await gate.Task; await other.Timing.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"); });
            gate.SetResult();
            await correct;
            var failure = await save;
            await stop.CancelAsync();
            await watcher;
            if (first == "correction")
            {
                decided++;
                Assert.NotNull(failure); // the correction committed first, so the save on the old order must be refused
                Assert.Equal(race.Second.Revision, (await LatestRun2Async(workspace, race)).Revision);
            }
            else if (first == "save") { decided++; Assert.Null(failure); }
            Assert.Contains("Bib 1 1:01.00 → DSQ", await AssertRun2RefusedAsync(workspace, race), StringComparison.Ordinal);
        }
        Assert.True(decided > 0, "No round observed which write committed first.");
    }

    [Fact]
    public async Task IgnoredUnassignedRun1ImpulseDoesNotBlockRun2SaveMarkStartedOrCapture()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "unassigned-impulse.ost");
        await workspace.Timing!.SelectRunAsync(race.First.Id);
        var source = new LineSource([" 0001 C0 12:00:01.0000\r"]);
        await workspace.Timing.HoldAllAsync();
        await workspace.Timing.StartAsync(source, RealOptions(), "Operator");
        await source.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await TimingStorageTests.UntilAsync(() => workspace.Timing.Pending == 0);
        await workspace.Timing.StopAsync();
        // The impulse stays unassigned; ignoring it is an audit change of Run 1 that leaves every result as it was.
        await CorrectRun1Async(workspace, race, async timing =>
        {
            var impulse = Assert.Single(timing.Snapshot!.Observations, x => x.Observation.Kind == ObservationKind.Impulse && x.State == "Unassigned").Observation;
            await timing.CorrectAsync(new(DecisionKind.Assignment, ObservationKey: impulse.Key, Ignored: true), "Operator", "Not a starter");
        });
        Assert.NotEqual(race.Second.SourceTimingVersion, TimingReplay.InputVersion(await workspace.ReadTimingAsync(race.First.Id)));
        await AssertRun2AllowedAsync(workspace, race);
    }

    [Fact]
    public async Task AMalformedSimulatorPacketOnRun2DoesNotLockItsStartList()
    {
        // The same predicate as capture start: a packet kept as raw input without a decoded impulse is not timing.
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "malformed-run2.ost");
        await workspace.Timing!.SelectRunAsync(race.Second.Id);
        var source = new LineSource(["garbage\r"]);
        await workspace.Timing.StartAsync(source, SimulatorOptions(), "Operator");
        await source.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await TimingStorageTests.UntilAsync(() => workspace.Timing.Pending == 0);
        await workspace.Timing.StopAsync();
        var raw = await workspace.ReadTimingAsync(race.Second.Id);
        Assert.Equal("garbage\r", System.Text.Encoding.ASCII.GetString(Assert.Single(raw.Packets, x => x.Protocol == "alge-ascii/v1").Bytes));

        var list = await LatestRun2Async(workspace, race);
        Assert.Equal(race.Second.Id, list.Id);
        Assert.False(list.HasCapture);
        var desk = await workspace.SaveStartListAsync(new(list.Plan, (await workspace.ReadAsync()).Revision, "Operator", "Redraw", TimingRulesTests.At,
            list.SourceTimingVersion));
        Assert.Equal(list.Revision + 1, desk.Revisions.Where(x => x.Plan.RunNumber == 2).Max(x => x.Revision));
        // The redraw adds a revision; the raw input stays unchanged on the revision that received it.
        Assert.Equal(raw.Packets.Select(x => Convert.ToHexString(x.Bytes)),
            (await workspace.ReadTimingAsync(race.Second.Id)).Packets.Select(x => Convert.ToHexString(x.Bytes)));
    }

    [Fact]
    public async Task SwitchingLiveCaptureFromRun1ToRun2FollowsTheSameDecision()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "switch.ost");
        var list = await LatestRun2Async(workspace, race);
        var slowest = race.First.Plan.Entries.Single(x => x.Bib == 4).Entrant.CompetitorId;
        await CorrectRun1Async(workspace, race, t => t.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest, Hundredths: 6450), "Operator", "Retimed"));
        // Order-preserving correction: the live switch to Run 2 is allowed.
        await workspace.Timing!.StartAsync(new LineSource([]), RealOptions(), "Operator");
        await workspace.Timing.SelectRunAsync(list.Id);
        Assert.Equal(list.Id, workspace.Timing.Snapshot!.ListId);
        await workspace.Timing.StopAsync();
        // Order-changing correction: the switch is refused with the bib message, and a queue move on Run 2 changes nothing.
        await CorrectRun1Async(workspace, race, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"));
        await workspace.Timing.SelectRunAsync(race.First.Id);
        await workspace.Timing.StartAsync(new LineSource([]), RealOptions(), "Operator");
        var refused = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.Timing.SelectRunAsync(list.Id));
        Assert.Contains("Bib 1 1:01.00 → DSQ", refused.Message, StringComparison.Ordinal);
        Assert.Equal(race.First.Id, workspace.Timing.Snapshot!.ListId);
    }

    [Fact]
    public async Task AnArbitraryOlderVersionCannotVouchForStaleResults()
    {
        await using var workspace = NewWorkspace();
        var race = await PrepareAsync(workspace, "provenance.ost");
        var slowest = race.First.Plan.Entries.Single(x => x.Bib == 4).Entrant.CompetitorId;
        await CorrectRun1Async(workspace, race, t => t.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest, Hundredths: 6450), "Operator", "Retimed"));
        var revision = (await workspace.ReadAsync()).Revision;
        // Stale times that keep the order, claimed under an unrecognized version, and under a real older version.
        var stale = FisStartOrder.SecondRun(race.Started, race.Started.Plan.Entries
            .Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 6000 + e.Bib * 100 + (e.Bib == 4 ? 10 : 0))).ToArray());
        foreach (var version in new[] { "bogus:audit=0", race.Second.SourceTimingVersion! })
        {
            var rejected = await Assert.ThrowsAsync<DomainValidationException>(
                () => workspace.SaveStartListAsync(new(stale, revision, "Operator", "Stale", TimingRulesTests.At, version)));
            Assert.Contains("do not match the committed timing", rejected.Message, StringComparison.Ordinal);
        }
        // The results the list was really built from stay valid under their own version.
        await workspace.SaveStartListAsync(new(race.Second.Plan, revision, "Operator", "Same results", TimingRulesTests.At, race.Second.SourceTimingVersion));
    }

    [Fact]
    public async Task ASaveBasedOnTheOldOrderFailsWhenTheCorrectionCommittedFirstAndSucceedsWhenItCommittedAfter()
    {
        await using var correctedFirst = NewWorkspace();
        var race = await PrepareAsync(correctedFirst, "corrected-first.ost");
        await CorrectRun1Async(correctedFirst, race, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"));
        var failure = await Assert.ThrowsAsync<DomainValidationException>(() => correctedFirst.SaveStartListAsync(new(race.Second.Plan,
            correctedFirst.ReadAsync().Result.Revision, "Operator", "Old order", TimingRulesTests.At, race.Second.SourceTimingVersion)));
        Assert.Contains("Bib 1 1:01.00 → DSQ", failure.Message, StringComparison.Ordinal);
        Assert.Equal(race.Second.Revision, (await LatestRun2Async(correctedFirst, race)).Revision);

        await using var savedFirst = NewWorkspace();
        var other = await PrepareAsync(savedFirst, "saved-first.ost");
        await savedFirst.SaveStartListAsync(new(other.Second.Plan, (await savedFirst.ReadAsync()).Revision, "Operator", "Same order", TimingRulesTests.At,
            other.Second.SourceTimingVersion));
        Assert.Equal(other.Second.Revision + 1, (await LatestRun2Async(savedFirst, other)).Revision);
        await CorrectRun1Async(savedFirst, other, t => t.CorrectStatusesAsync([1], TimingStatus.DSQ, "Operator", "Jury decision"));
        Assert.Contains("Bib 1 1:01.00 → DSQ", await AssertRun2RefusedAsync(savedFirst, other), StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedSimulatorPacketIsNotActualTimingButStillCountsForTrainingSeparation()
    {
        var session = new CaptureSession(Guid.NewGuid(), Guid.NewGuid(), SimulatorOptions(), TimingRulesTests.At, null, true);
        RawTimingPacket Packet(string text) => new(session.Id, 1, TimingRulesTests.At, "alge-ascii/v1", "Synthetic", "1", System.Text.Encoding.ASCII.GetBytes(text));
        var decoders = new AlgeDecoderFactory();
        // No decoded impulse: not actual timing, so it neither blocks a redraw of the later run nor counts as source timing ...
        Assert.False(TimingReplay.HasPhysicalImpulses(session, [Packet("garbage\r")], decoders));
        Assert.True(TimingReplay.HasPhysicalImpulses(session, [Packet(" 0001 C0 12:00:00.0000 00\r")], decoders));
        Assert.True(TimingReplay.HasPhysicalImpulses(session, [Packet("garbage\r")], null));
        // ... but a delivered packet still makes the revision training: real capture is refused on it until the training times
        // are set aside, and a redraw leaves it unchanged as an earlier revision.
        Assert.True(TimingReplay.HasImpulses(session, [Packet("garbage\r")], decoders));
        Assert.True(TimingReplay.HasImpulses(session, [Packet("garbage\r")], null));
    }

    [Fact]
    public void ReclassifiedNonFinisherTogetherWithAnOrderChangeNamesEveryChangedBib()
    {
        var source = TimingRulesTests.List(4);
        (TimingStatus, long?) Result(StartListEntry e, TimingStatus bib4, bool dsqBib1)
            => e.Bib == 4 ? (bib4, null) : e.Bib == 1 && dsqBib1 ? (TimingStatus.DSQ, null) : (TimingStatus.Finished, 6000 + e.Bib * 100L);
        var dnf = Snapshot(source, e => Result(e, TimingStatus.DNF, false));
        var later = FisStartOrder.SecondRun(source, dnf.ToRunFinishes());
        var both = LaterRunSource.Evaluate(later, source, Snapshot(source, e => Result(e, TimingStatus.DSQ, true)));
        Assert.True(both.Blocks);
        Assert.Equal([1, 4], both.Bibs);
        Assert.Contains("Bib 1 1:01.00 → DSQ", both.Message, StringComparison.Ordinal);
        Assert.Contains("Bib 4 DNF → DSQ", both.Message, StringComparison.Ordinal);
        Assert.Contains("start order no longer matches", both.Message, StringComparison.Ordinal);
        // Only the non-finisher changed: the order is intact, and the message says so.
        var only = LaterRunSource.Evaluate(later, source, Snapshot(source, e => Result(e, TimingStatus.DSQ, false)));
        Assert.Equal([4], only.Bibs);
        Assert.DoesNotContain("no longer matches", only.Message, StringComparison.Ordinal);
        Assert.Contains("classification changed", only.Message, StringComparison.Ordinal);
    }

    private sealed class LineSource(string[] lines) : ITimingSource
    {
        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            foreach (var line in lines) { await receive(new("alge-ascii/v1", "Synthetic", "1", System.Text.Encoding.ASCII.GetBytes(line))); }
            Delivered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
