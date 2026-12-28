using System.Text;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Automatic assignment is a convenience on top of the durable journal. It must never give a competitor an impulse
// that cannot be theirs: recovered, late or previous-run input stays Unassigned for operator review, and a storage
// failure around an automatic decision never stops capture.
public sealed class CaptureRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-capture-recovery", Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private string PathFor(string name) { Directory.CreateDirectory(_root); return Path.Combine(_root, name); }

    private static CaptureOptions AlgeOptions() => new(TimingSourceTypes.AlgeResultsLabel, "101/0;101/1", TimingRulesTests.Date, 0, 1,
        StartDeviceId: "101", FinishDeviceId: "101");
    private static string Trigger(int channel, int hour, int minute, int second) => $$"""{"deviceId":"101","timestamp":{{TimingRulesTests.Date.ToDateTime(new TimeOnly(hour, minute, second)).Ticks - DateTime.UnixEpoch.Ticks}},"timingChannel":"C{{channel}}","fallingEdge":true,"valid":true,"blocked":false,"type":"StartNumberTrigger","timeOffset":0}""";
    private static string Page(params string[] triggers) => "{\"status\":0,\"data\":[" + string.Join(",", triggers) + "]}";
    private static TimeSpan TimeOfDay(TimingSnapshot snapshot, string? key) => new DateTime(snapshot.Observations
        .Single(x => x.Observation.Key == key).Observation.DeviceTicks!.Value).TimeOfDay;

    // Waits until the writer has decoded this many observations and finished their automatic decisions.
    private static async Task ProcessedAsync(TimingWorkspace timing, int observations)
    {
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count == observations);
        await timing.FollowStartOrderAsync(true); // takes the capture gate after the writer released it
    }

    [Fact]
    public async Task RecoveredHistoryPageIsAssignedInDeviceTimeOrder()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, PathFor("history.ost"), 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var order = timing.Snapshot!.StartOrder.ToArray();
        var source = new ControlledSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        // History pages list the newest trigger first.
        await source.SendAsync("cloud", Page(Trigger(0, 10, 0, 25), Trigger(0, 10, 0, 5)));
        await ProcessedAsync(timing, 2);
        var snapshot = timing.Snapshot!;
        Assert.Equal(TimeSpan.Parse("10:00:05", System.Globalization.CultureInfo.InvariantCulture), TimeOfDay(snapshot, snapshot.Results.Single(x => x.Bib == order[0]).StartKey));
        Assert.Equal(TimeSpan.Parse("10:00:25", System.Globalization.CultureInfo.InvariantCulture), TimeOfDay(snapshot, snapshot.Results.Single(x => x.Bib == order[1]).StartKey));
        await timing.StopAsync();
    }

    [Fact]
    public async Task ImpulseOlderThanTheLastAssignedAtItsPositionStaysUnassigned()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, PathFor("late.ost"), 3);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var order = timing.Snapshot!.StartOrder.ToArray();
        var source = new ControlledSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync("push", Page(Trigger(0, 10, 0, 5)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync("push", Page(Trigger(0, 10, 0, 25)));
        await ProcessedAsync(timing, 2);
        // Recovered later: a start between two starts that are already assigned cannot be the next starter's start.
        await source.SendAsync("cloud", Page(Trigger(0, 10, 0, 15)));
        await ProcessedAsync(timing, 3);
        var snapshot = timing.Snapshot!;
        Assert.Equal(TimingStatus.Ready, snapshot.Results.Single(x => x.Bib == order[2]).Status);
        Assert.Equal("Unassigned", snapshot.Observations.Single(x => TimeOfDay(snapshot, x.Observation.Key) == new TimeSpan(10, 0, 15)).State);
        Assert.Equal(order[2], timing.ArmedStart);
        await timing.StopAsync();
    }

    [Fact]
    public async Task FinishBeforeTheExpectedCompetitorsStartStaysUnassigned()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, PathFor("before-start.ost"), 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var order = timing.Snapshot!.StartOrder.ToArray();
        var source = new ControlledSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync("push", Page(Trigger(0, 10, 1, 0)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync("cloud", Page(Trigger(1, 10, 0, 30)));
        await ProcessedAsync(timing, 2);
        var snapshot = timing.Snapshot!;
        Assert.Equal(TimingStatus.OnCourse, snapshot.Results.Single(x => x.Bib == order[0]).Status);
        Assert.Equal("Unassigned", snapshot.Observations.Single(x => x.Observation.Channel == 1).State);
        await timing.StopAsync();
    }

    [Fact]
    public async Task PreviousRunHistoryReadAfterALiveRunChangeIsNotTimedInTheNextRun()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("run-change.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new ControlledSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync("push", Page(Trigger(0, 10, 0, 0)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync("push", Page(Trigger(1, 10, 1, 0)));
        await ProcessedAsync(timing, 2);
        Assert.Equal(6000, Assert.Single(timing.Snapshot!.Results).Hundredths);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        await timing.SelectRunAsync(second.Id);
        Assert.True(timing.IsHeld(0) && timing.IsHeld(1));
        await timing.ExpectAsync(0, null);
        await timing.ExpectAsync(1, null);
        Assert.NotNull(timing.ArmedStart);
        // ALGE Results reads the session's history again after the change: it still contains Run 1.
        await source.SendAsync("cloud", Page(Trigger(1, 10, 1, 0), Trigger(0, 10, 0, 0)));
        await ProcessedAsync(timing, 2);
        var run2 = timing.Snapshot!;
        Assert.Equal(second.Id, run2.ListId);
        Assert.Equal(TimingStatus.Ready, Assert.Single(run2.Results).Status);
        Assert.All(run2.Observations, x => Assert.Equal("Unassigned", x.State));
        // A new impulse the source received before the change, still on its way (for example in the Timy USB helper's buffer),
        // belongs to Run 1 even though its device time is new: it is saved and left for review.
        await source.SendAsync("push", Page(Trigger(0, 10, 30, 0)), DateTimeOffset.UtcNow.AddSeconds(-30));
        await ProcessedAsync(timing, 3);
        Assert.All(timing.Snapshot!.Observations, x => Assert.Equal("Unassigned", x.State));
        Assert.Equal(TimingStatus.Ready, Assert.Single(timing.Snapshot.Results).Status);
        // Genuine Run 2 input after the change is still assigned automatically.
        await source.SendAsync("push", Page(Trigger(0, 11, 0, 0)), DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 4);
        Assert.Equal(TimingStatus.OnCourse, Assert.Single(timing.Snapshot!.Results).Status);
        await timing.StopAsync();
    }

    [Fact]
    public async Task ATimyLineThatBeganBeforeARunChangeBelongsToThePreviousRun()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("timy-run-change.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new ControlledTimySource();
        await timing.StartAsync(source, new("Timy 2/3 · USB", "Synthetic", TimingRulesTests.Date), "Operator");
        await source.SendAsync(" 0001 C0 10:00:00.0000 00\r", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 1);
        await source.SendAsync(" 0002 C1 10:01:00.0000 00\r", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 2);
        Assert.Equal(6000, Assert.Single(timing.Snapshot!.Results).Hundredths);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var beforeChange = DateTimeOffset.UtcNow.AddSeconds(-1);
        await timing.SelectRunAsync(second.Id);
        await timing.ExpectAsync(0, null);
        await timing.ExpectAsync(1, null);
        // A start line the helper received before the change, split by USB, its end received after it.
        // The packet that completes it also begins the first genuine Run 2 start, which is assigned.
        await source.SendAsync(" 0003 C0 10:30:", beforeChange);
        await source.SendAsync("00.0000 00\r 0004 C0 11:00:", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 1); // the new run's observations
        Assert.Equal("Unassigned", Assert.Single(timing.Snapshot!.Observations).State);
        Assert.Equal(TimingStatus.Ready, Assert.Single(timing.Snapshot.Results).Status);
        await source.SendAsync("00.0000 00\r", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 2);
        Assert.Equal(["Unassigned", "Assigned"], timing.Snapshot!.Observations.OrderBy(x => x.Observation.DeviceTicks).Select(x => x.State));
        Assert.Equal(TimingStatus.OnCourse, Assert.Single(timing.Snapshot.Results).Status);
        // A heartbeat that was still on its way at the change, ending in USB padding and a framing NUL, does not make the
        // next line old; nor does a wall clock corrected backwards since the change (the order comes from the monotonic counter).
        await source.SendAsync("10:59:00.0\r  \0", beforeChange);
        await source.SendAsync(" 0005 C1 11:01:00.0000 00\r", DateTimeOffset.UtcNow.AddHours(-2), System.Diagnostics.Stopwatch.GetTimestamp());
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results.Single().Status == TimingStatus.Finished);
        await timing.StopAsync();
    }

    [Fact]
    public async Task InputJoinedMidLineTimesTheSameLiveAndInReplayAcrossARunChange()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("joined.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new ControlledTimySource();
        await timing.StartAsync(source, new("Timy 2/3 · USB", "Synthetic", TimingRulesTests.Date), "Operator");
        // As the shared helper's later connection delivers it: the rest of a line begun before the join, then the
        // stream goes on as plain input from a line end.
        await source.SendAsync("02.1234 00\r 0001 C0 10:00:00.0000 00\r", DateTimeOffset.UtcNow, protocol: AlgeDecoderFactory.TimySdkJoinedMidLine);
        await ProcessedAsync(timing, 2);
        await source.SendAsync(" 0002 C1 10:01:00.0000 00\r", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 3);
        Assert.Equal(6000, Assert.Single(timing.Snapshot!.Results).Hundredths);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        await timing.SelectRunAsync(second.Id);
        await timing.ExpectAsync(0, null);
        await timing.ExpectAsync(1, null);
        // After the run change, the first complete line is a start, not the rest of an earlier line.
        await source.SendAsync(" 0003 C0 11:00:00.0000 00\r", DateTimeOffset.UtcNow);
        await ProcessedAsync(timing, 1);
        Assert.Equal(TimingStatus.OnCourse, Assert.Single(timing.Snapshot!.Results).Status);
        await timing.StopAsync();
        // Replay of the journal decodes the same.
        var replay = TimingReplay.Restore(await workspace.ReadTimingAsync(first.Id), new AlgeDecoderFactory());
        Assert.Equal(6000, Assert.Single(replay.Results).Hundredths);
        Assert.Equal(["Invalid", "Impulse", "Impulse"], replay.Observations.Select(x => x.Observation.Kind.ToString()));
    }

    [Fact]
    public async Task AClockResetRightAfterAJoinedLineIsDetectedLiveAndInReplay()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("joined-reset.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        var source = new ControlledTimySource();
        await timing.StartAsync(source, new("Timy 2/3 · USB", "Synthetic", TimingRulesTests.Date), "Operator");
        await source.SendAsync("02.1234 00\r 0001 C0 10:00:00.0000 00\r", DateTimeOffset.UtcNow, protocol: AlgeDecoderFactory.TimySdkJoinedMidLine);
        await ProcessedAsync(timing, 2);
        await source.SendAsync(" 0002 C1 09:00:00.0000 00\r", DateTimeOffset.UtcNow); // the device clock was reset
        await ProcessedAsync(timing, 3);
        Assert.Contains("clock moved backwards", timing.Snapshot!.Observations[^1].Observation.Message, StringComparison.Ordinal);
        Assert.Equal(ObservationKind.Invalid, timing.Snapshot.Observations[^1].Observation.Kind);
        await timing.StopAsync();
        var replay = TimingReplay.Restore(await workspace.ReadTimingAsync(first.Id), new AlgeDecoderFactory());
        Assert.Equal([ObservationKind.Invalid, ObservationKind.Impulse, ObservationKind.Invalid], replay.Observations.Select(x => x.Observation.Kind));
    }

    [Fact]
    public async Task LiveRunChangePutsEveryPositionOnHoldBeforeFurtherInput()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("hold.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        await timing.SelectRunAsync(second.Id);
        Assert.All(Enumerable.Range(0, 2), channel => Assert.True(timing.IsHeld(channel)));
        Assert.Null(timing.ArmedStart);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks); // a course worker crossing the start beam
        await ProcessedAsync(timing, 1);
        Assert.Null(Assert.Single(timing.Snapshot!.Observations).Bib);
        Assert.Null((await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == second.Id).StartedAt);
        await timing.StopAsync();
    }

    [Fact]
    public async Task UncertainCommitOfAnAutomaticAssignmentDoesNotStopCapture()
    {
        var file = PathFor("uncertain.ost");
        Guid listId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore())) { listId = (await TimingStorageTests.SeedAsync(setup, file, 2)).Id; }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(file);
        var store = new UncertainStore((ITimingStore)session, audit: true);
        var timing = new TimingWorkspace(store, new AlgeDecoderFactory());
        await timing.SelectRunAsync(listId);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks, 1); // explicit device bib: automatic assignment
        await TimingStorageTests.UntilAsync(() => timing.Fault is not null);
        timing.RetryStorage();
        await source.PulseAsync(1, TimeSpan.FromHours(12).Ticks + TimeSpan.FromSeconds(61).Ticks, 1);
        await TimingStorageTests.UntilAsync(() => timing.SavedPackets == 2 && timing.Snapshot!.Observations.Count == 2);
        await timing.StopAsync();
        Assert.Null(timing.Fault);
        var durable = await ((ITimingStore)session).ReadTimingAsync(listId);
        Assert.Equal(2, durable.Packets.Count);
        Assert.Equal(2, durable.Audit.Count); // the uncertain decision once, never twice
        var result = TimingReplay.Restore(durable, new AlgeDecoderFactory()).Results.Single(x => x.Bib == 1);
        Assert.Equal((TimingStatus.Finished, 6100L), (result.Status, result.Hundredths!.Value));
        await timing.DisposeAsync();
    }

    [Fact]
    public async Task UncertainCommitOfALiveRunChangeIsAdoptedAfterRetry()
    {
        var file = PathFor("uncertain-run-change.ost");
        StartListRevision first;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            first = await TimingStorageTests.SeedAsync(setup, file, 1);
            await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(file);
        var timing = new TimingWorkspace(new UncertainStore((ITimingStore)session, runChange: true), new AlgeDecoderFactory());
        await timing.SelectRunAsync(first.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, SimulatorOptions(), "Operator");
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await session.SaveStartListAsync(new(plan, (await session.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await ((ITimingStore)session).ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var change = timing.SelectRunAsync(second.Id);
        await TimingStorageTests.UntilAsync(() => timing.Fault is not null);
        Assert.False(change.IsCompleted);
        // An impulse while the change waits for the operator's retry: Run 1 is still active, so it is not Run 2 input.
        await source.PulseAsync(0, TimeSpan.FromHours(11).Ticks, 1);
        await TimingStorageTests.UntilAsync(() => timing.Pending == 1);
        timing.RetryStorage();
        await change.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(second.Id, timing.ListId);
        await timing.ExpectAsync(0, null);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks, 1);
        await TimingStorageTests.UntilAsync(() => timing.Pending == 0 && timing.Snapshot!.Observations.Count == 2 && timing.Snapshot.Observations.Any(x => x.State == "Assigned"));
        var states = timing.Snapshot!.Observations.OrderBy(x => x.Observation.DeviceTicks).Select(x => x.State).ToArray();
        await timing.StopAsync();
        Assert.Null(timing.Fault);
        var run1 = await ((ITimingStore)session).ReadTimingAsync(first.Id);
        var run2 = await ((ITimingStore)session).ReadTimingAsync(second.Id);
        Assert.True(Assert.Single(run1.Sessions).CleanStop);
        Assert.True(Assert.Single(run2.Sessions).CleanStop);
        Assert.Equal(2, run2.Packets.Count);
        // The impulse that came while Run 1 was still active is journalled in Run 2 unchanged but marked.
        Assert.EndsWith(TimingProtocols.PriorRunSuffix, run2.Packets.OrderBy(x => x.Sequence).First().Protocol, StringComparison.Ordinal);
        Assert.DoesNotContain(TimingProtocols.PriorRunSuffix, run2.Packets.OrderBy(x => x.Sequence).Last().Protocol, StringComparison.Ordinal);
        await timing.DisposeAsync();
        Assert.Equal(["Unassigned", "Assigned"], states);
    }

    [Fact]
    public async Task InputBeforeADelayedRunChangeIsNoTimingOfTheNextRun()
    {
        var file = PathFor("prior-input.ost");
        StartListRevision first;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            first = await TimingStorageTests.SeedAsync(setup, file, 1);
            await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(file);
        var timing = new TimingWorkspace(new UncertainStore((ITimingStore)session, runChange: true), new AlgeDecoderFactory());
        await timing.SelectRunAsync(first.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, SimulatorOptions(), "Operator");
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await session.SaveStartListAsync(new(plan, (await session.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await ((ITimingStore)session).ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var change = timing.SelectRunAsync(second.Id);
        await TimingStorageTests.UntilAsync(() => timing.Fault is not null);
        await source.PulseAsync(0, TimeSpan.FromHours(11).Ticks, 1); // Run 1 is still active
        await TimingStorageTests.UntilAsync(() => timing.Pending == 1);
        timing.RetryStorage();
        await change.WaitAsync(TimeSpan.FromSeconds(10));
        await TimingStorageTests.UntilAsync(() => timing.Pending == 0);
        await timing.StopAsync();
        await timing.DisposeAsync();
        // Run 2 holds that impulse for review only: it is no proof that Run 2 was timed here (imported results stay).
        var run2 = await ((ITimingStore)session).ReadTimingAsync(second.Id);
        Assert.Single(run2.Packets, x => x.Protocol != "transport-status");
        Assert.False(TimingReplay.HasSourceTiming(run2, new AlgeDecoderFactory()));
        var restored = TimingReplay.Restore(run2, new AlgeDecoderFactory());
        Assert.Equal("Unassigned", Assert.Single(restored.Observations).State);
        // The live page still publishes the run's imported results (checked as a real device; simulator input is training).
        var device = run2 with { Sessions = run2.Sessions.Select(x => x with { Options = x.Options with { Simulation = false } }).ToArray() };
        Assert.False(TimingReplay.HasInput(device, restored));
    }

    [Fact]
    public async Task Run2CaptureThatBeganReconnectsAfterAnAuditedRun1Change()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("reconnect.ost"), 2);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        await timing.StopAsync();
        foreach (var entry in first.Plan.Entries)
        { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib), "Operator", "Synthetic time"); }
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var second = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        // Run 2 is connected to check the devices; nobody starts.
        await timing.SelectRunAsync(second.Id);
        await timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        await timing.StopAsync();
        // A jury decision changes Run 1 afterwards. Nothing was received on Run 2, so its outdated order is refused and can
        // be redrawn; once Run 2 holds input, a later Run 1 change no longer strands it.
        await timing.SelectRunAsync(first.Id);
        await timing.CorrectStatusesAsync([first.Plan.Entries[0].Bib], TimingStatus.DSQ, "Operator", "Jury decision");
        await timing.SelectRunAsync(second.Id);
        var refused = await Assert.ThrowsAsync<DomainValidationException>(() => timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator"));
        Assert.Contains($"Bib {first.Plan.Entries[0].Bib} ", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Run 1 results changed", refused.Message, StringComparison.Ordinal);
        Assert.Contains("DSQ", refused.Message, StringComparison.Ordinal);
        Assert.False(timing.IsActive);
        async Task<StartListRevision> RedrawAsync()
        {
            var run1 = TimingReplay.Restore(await workspace.ReadTimingAsync(first.Id), new AlgeDecoderFactory());
            return (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, run1.ToRunFinishes()), (await workspace.ReadAsync()).Revision, "Operator", "Redraw",
                TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;
        }
        var redrawn = await RedrawAsync();
        Assert.Equal(second.Revision + 1, redrawn.Revision);
        await timing.SelectRunAsync(redrawn.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, SimulatorOptions(), "Operator");
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.SavedPackets == 1 && timing.Pending == 0);
        await timing.StopAsync();
        await Assert.ThrowsAsync<DomainValidationException>(RedrawAsync);
        await timing.SelectRunAsync(first.Id);
        await timing.CorrectStatusesAsync([first.Plan.Entries[1].Bib], TimingStatus.DSQ, "Operator", "Later jury decision");
        await timing.SelectRunAsync(redrawn.Id);
        await timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        Assert.True(timing.IsActive);
        await timing.StopAsync();
    }

    private static CaptureOptions SimulatorOptions() => new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true);
    [Fact]
    public async Task OverlappingStopCallsShareOneStop()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, PathFor("stop.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.StartAsync(new SlowStopSource(), new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        var first = timing.StopAsync(); var second = timing.StopAsync();
        await Task.WhenAll(first, second);
        Assert.False(timing.IsActive);
        await timing.StopAsync();
    }

    [Fact]
    public async Task AReconnectedDeviceLineCutOffEarlierDoesNotBlockARunChange()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("reconnect.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        var source = new PortSource();
        await timing.StartAsync(source, SimulatorOptions(), "Operator");
        // The cable is pulled partway through a line; the reopened port continues on a new stream.
        await source.SendAsync("alge-ascii/v1", "1", " 0001 C0 10:00:");
        await source.SendAsync("transport-status", "disconnect", "Serial connection lost/unavailable.");
        await source.SendAsync("alge-ascii/v1", "2", " 0002 C0 10:05:00.0000 00\r");
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Any(x => x.Observation.Kind == ObservationKind.Impulse));
        var live = timing.Snapshot!.Observations.Select(x => (x.Observation.Key, x.Observation.Kind)).ToArray();
        Assert.Contains(timing.Snapshot.Observations, x => x.Observation.Message.StartsWith("Incomplete device line", StringComparison.Ordinal));
        foreach (var entry in first.Plan.Entries)
        { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib), "Operator", "Synthetic time"); }
        var plan = FisStartOrder.SecondRun(first, timing.Snapshot!.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        // The old stream's fragment can never be completed by the device; it must not hold the run change until disconnect.
        await timing.SelectRunAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(second.Id, timing.Snapshot!.ListId);
        await timing.StopAsync();
        // Replaying the journal reproduces exactly what live capture showed for Run 1.
        var replayed = TimingReplay.Restore(await workspace.ReadTimingAsync(first.Id), new AlgeDecoderFactory());
        Assert.Equal(live, replayed.Observations.Select(x => (x.Observation.Key, x.Observation.Kind)));
    }

    [Fact]
    public async Task CompetitorBatchesAndImportsWaitForCaptureToDrainLikeSingleChanges()
    {
        var file = PathFor("registration.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, file, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.StartAsync(new SimulatorTimingSource(), SimulatorOptions(), "Operator");
        var series = await workspace.ReadAsync();
        var athlete = new CompetitorValues("LATE", "Entry", 2001, "990123", "FIN", "Club", Gender.Female);
        var batch = new DeskBatch(series.Id, series.Revision, [new DeskBatchRow(null, athlete, [])], []);
        var import = new ImportCommit(series.Id, series.Revision, new string('a', 64), [new ImportCommitRow(null, athlete, [])]);
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.SaveDeskRowAsync(null, athlete, null, false, null, series.Revision));
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ApplyDeskBatchAsync(batch));
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ApplyImportAsync(import));
        // Another instance of the application is refused too while this one captures.
        await using (var other = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
        {
            await other.OpenAsync(file);
            await Assert.ThrowsAsync<SeriesFileException>(() => other.ApplyDeskBatchAsync(batch));
            await Assert.ThrowsAsync<SeriesFileException>(() => other.ApplyImportAsync(import));
        }
        Assert.Equal(series.Revision, (await workspace.ReadAsync()).Revision);
        await timing.StopAsync();
        Assert.Equal(1, (await workspace.ApplyDeskBatchAsync(batch)).Created);
    }

    private sealed class PortSource : ITimingSource
    {
        private readonly Channel<TransportPacket> _input = Channel.CreateUnbounded<TransportPacket>();
        public ValueTask SendAsync(string protocol, string stream, string text)
            => _input.Writer.WriteAsync(new(protocol, "COM3", stream, Encoding.ASCII.GetBytes(text)));
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic serial port");
            await foreach (var packet in _input.Reader.ReadAllAsync(ct)) { await receive(packet); }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task InputTheHelperAlreadyReceivedIsJournalledInTheRunBeingLeft()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("buffered-finish.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new BufferingSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync(Page(Trigger(0, 10, 0, 0)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync(Page(Trigger(1, 10, 1, 0)));
        await ProcessedAsync(timing, 2);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        // An impulse was received while Run 1 was active, but still waits in the helper's buffer when the operator changes runs.
        source.Receive(Page(Trigger(1, 10, 2, 0)));
        // The run change first takes what the helper already received: it is journalled in Run 1, not in Run 2.
        await timing.SelectRunAsync(second.Id);
        Assert.Equal(second.Id, timing.Snapshot!.ListId);
        await timing.StopAsync();
        var run1 = await workspace.ReadTimingAsync(first.Id);
        Assert.Equal(3, run1.Packets.Count(x => x.Protocol == "alge-results/v1"));
        Assert.DoesNotContain((await workspace.ReadTimingAsync(second.Id)).Packets, x => x.Protocol == "alge-results/v1");
    }

    [Fact]
    public async Task ARunChangeIsNotCarriedOverToACaptureRestartedWhileItWaited()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("restarted.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new BufferingSource { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync(Page(Trigger(0, 10, 0, 0)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync(Page(Trigger(1, 10, 1, 0)));
        await ProcessedAsync(timing, 2);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var change = timing.SelectRunAsync(second.Id);
        await source.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Capture is stopped and started again while the change waits for the source it flushed.
        await timing.StopAsync();
        await timing.StartAsync(new BufferingSource(), AlgeOptions(), "Operator");
        source.Gate.SetResult();
        await Assert.ThrowsAsync<SeriesFileException>(() => change);
        Assert.Equal(first.Id, timing.Snapshot!.ListId);
        await timing.StopAsync();
    }

    [Fact]
    public async Task ARunChangeRefusedForUndeliveredInputSaysSoAndKeepsTheRun()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("undelivered.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new BufferingSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await source.SendAsync(Page(Trigger(0, 10, 0, 0)));
        await ProcessedAsync(timing, 1);
        await source.SendAsync(Page(Trigger(1, 10, 1, 0)));
        await ProcessedAsync(timing, 2);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var plan = FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        source.Interrupted = true;
        var refused = await Assert.ThrowsAsync<SeriesFileException>(() => timing.SelectRunAsync(second.Id));
        // Marked, so the desktop does not stop capture to change the run anyway.
        Assert.IsType<TimingInputUndeliveredException>(refused.InnerException);
        Assert.Equal(first.Id, timing.ListId);
        Assert.True(timing.IsActive);
        await timing.StopAsync();
    }

    [Fact]
    public async Task ARefusedClientSwitchKeepsTheRunAndAnExplicitStopChecksTheWriterAgain()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("client-fallback.ost"), 1);
        var timing = workspace.Timing!;
        workspace.Session.TimingVisible = true;
        var service = new CaptureService(workspace, TimeProvider.System, (_, _) => throw new InvalidOperationException());
        await service.OpenRunFromClientAsync(first, true, true);
        var training = new SimulatorTimingSource();
        await timing.StartAsync(training, SimulatorOptions(), "Operator");
        await timing.ExpectAsync(0, null);
        await timing.ExpectAsync(1, null);
        await training.PulseAsync(0, TimeSpan.FromHours(9).Ticks);
        await ProcessedAsync(timing, 1);
        await training.PulseAsync(1, TimeSpan.FromHours(9).Ticks + TimeSpan.TicksPerMinute);
        await ProcessedAsync(timing, 2);
        var started = (await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions.Single(x => x.Id == first.Id);
        var second = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
            TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        Assert.True(await service.OpenRunFromClientAsync(second, false, true));
        Assert.True(timing.IsReceiving);
        Assert.True(timing.IsHeld(0));
        Assert.True(timing.IsHeld(1));
        await service.StopFromClientAsync();
        // A live source cannot switch into training input. A start reaches the helper before a separate stop request.
        var source = new BufferingSource { OnSecondDelivery = Page(Trigger(0, 10, 0, 1)) };
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await timing.ExpectAsync(0, null);
        await Assert.ThrowsAsync<TimingBlockedException>(() => service.OpenRunFromClientAsync(first, false, true));
        Assert.Equal(1, source.Deliveries);
        Assert.True(timing.IsReceiving);
        Assert.Equal(second.Id, timing.ListId);
        await Assert.ThrowsAsync<TimingBlockedException>(() => service.StopFromClientAsync());
        Assert.Equal(2, source.Deliveries);
        Assert.Equal(second.Id, timing.ListId);
        Assert.True(timing.IsReceiving);
        Assert.Equal(1, service.OnCourse);
        await service.StopForCloseAsync();
    }

    [Fact]
    public async Task ClientStopSeesBufferedStartAndNeverReleasesHoldByExpectingABib()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("client-stop.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new BufferingSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await timing.HoldAllAsync();
        var bib = timing.Snapshot!.StartOrder.Single();
        await Assert.ThrowsAsync<TimingBlockedException>(() => timing.ExpectFromClientAsync(0, bib));
        Assert.True(timing.IsHeld(0));
        await timing.ExpectAsync(0, null);
        await timing.ExpectFromClientAsync(0, bib);
        source.Receive(Page(Trigger(0, 10, 0, 1)));
        var blocked = await Assert.ThrowsAsync<TimingBlockedException>(() => timing.StopFromClientAsync());
        Assert.Contains("on course", blocked.Message, StringComparison.Ordinal);
        Assert.True(timing.IsReceiving);
        Assert.Single(RaceFlow.OnCourse(timing.Snapshot!));
        await timing.ExpectAsync(1, bib); // The operator still releases HOLD by choosing a bib.
        source.Receive(Page(Trigger(1, 10, 1, 0)));
        await timing.StopFromClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(timing.IsActive);
        Assert.Equal(TimingStatus.Finished, Assert.Single(timing.Snapshot!.Results).Status);
        Assert.True(Assert.Single((await workspace.ReadTimingAsync(first.Id)).Sessions).CleanStop);
    }

    [Fact]
    public async Task ClientStopWithUndeliveredInputDoesNotBlockOperatorStop()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, PathFor("client-cancel.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        var source = new BufferingSource { Interrupted = true };
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        await Assert.ThrowsAsync<TimingBlockedException>(() => timing.StopFromClientAsync());
        Assert.True(timing.IsReceiving);
        source.Interrupted = false;
        source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = timing.StopFromClientAsync();
        Assert.False(pending.IsCompleted);
        await timing.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SeriesConflictException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(timing.IsActive);
    }

    [Fact]
    public async Task FailedAutomaticAssignmentInvalidatesQueuedClientStopEvenAfterStorageRetry()
    {
        var file = PathFor("client-retry.ost");
        Guid listId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore())) { listId = (await TimingStorageTests.SeedAsync(setup, file, 1)).Id; }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(file);
        var store = new UncertainStore((ITimingStore)session, audit: true);
        await using var timing = new TimingWorkspace(store, new AlgeDecoderFactory());
        await timing.SelectRunAsync(listId);
        await timing.FollowStartOrderAsync(true);
        var source = new BufferingSource();
        await timing.StartAsync(source, AlgeOptions(), "Operator");
        source.Receive(Page(Trigger(0, 10, 0, 1)));
        try
        {
            await Assert.ThrowsAsync<TimingBlockedException>(() => timing.StopFromClientAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.NotNull(timing.Fault);
            Assert.True(timing.IsReceiving);
        }
        finally { timing.RetryStorage(); }
        await ProcessedAsync(timing, 1);
        await Assert.ThrowsAsync<TimingBlockedException>(() => timing.StopFromClientAsync());
        Assert.Single(RaceFlow.OnCourse(timing.Snapshot!));
        Assert.True(timing.IsReceiving);
        await timing.StopAsync();
        await Assert.ThrowsAsync<TimingBlockedException>(() => timing.StopFromClientAsync());
    }

    // Holds received input until asked to deliver it, as the Timy USB helper's buffer can.
    private sealed class BufferingSource : ITimingSource, IOrderedTimingSource
    {
        private readonly Channel<object> _input = Channel.CreateUnbounded<object>();
        private readonly List<string> _held = [];
        public void Receive(string json) { lock (_held) { _held.Add(json); } }
        public ValueTask SendAsync(string json) => _input.Writer.WriteAsync(json);
        public TaskCompletionSource? Gate { get; set; } // holds a delivery request until released
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Interrupted { get; set; } // as a Timy whose helper failed before delivering
        public int Deliveries { get; private set; }
        public string? OnSecondDelivery { get; init; }
        public async Task DeliverReceivedAsync(CancellationToken ct)
        {
            if (++Deliveries == 2 && OnSecondDelivery is { } packet) { Receive(packet); }
            Asked.TrySetResult();
            if (Interrupted) { throw new IOException("Timy USB input was interrupted (synthetic)."); }
            if (Gate is { } gate) { await gate.Task.WaitAsync(ct); }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_held) { foreach (var json in _held) { _input.Writer.TryWrite(json); } _held.Clear(); }
            if (!_input.Writer.TryWrite(done)) { return; } // stopped: nothing more is coming
            await done.Task.WaitAsync(ct);
        }
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic ALGE Results");
            await foreach (var item in _input.Reader.ReadAllAsync(ct))
            {
                if (item is TaskCompletionSource done) { done.TrySetResult(); continue; }
                await receive(new("alge-results/v1", "101", "push", Encoding.UTF8.GetBytes((string)item), DateTimeOffset.UtcNow));
            }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class ControlledSource : ITimingSource
    {
        private readonly Channel<TransportPacket> _input = Channel.CreateUnbounded<TransportPacket>();
        public ValueTask SendAsync(string stream, string json, DateTimeOffset? receivedAt = null)
            => _input.Writer.WriteAsync(new("alge-results/v1", "101", stream, Encoding.UTF8.GetBytes(json), receivedAt) { Monotonic = MonotonicAt(receivedAt) });
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic ALGE Results");
            await foreach (var packet in _input.Reader.ReadAllAsync(ct)) { await receive(packet); }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    // The monotonic counter reading of a moment given in UTC (now when null), as a source stamps it.
    private static long? MonotonicAt(DateTimeOffset? at) => at is { } moment
        ? System.Diagnostics.Stopwatch.GetTimestamp() + (long)((moment - DateTimeOffset.UtcNow).TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
        : null;

    private sealed class ControlledTimySource : ITimingSource
    {
        private readonly Channel<TransportPacket> _input = Channel.CreateUnbounded<TransportPacket>();
        // monotonic: when it was received on the monotonic counter, by default the same moment as receivedAt.
        public ValueTask SendAsync(string text, DateTimeOffset receivedAt, long? monotonic = null, string protocol = "alge-timy-sdk/v1")
            => _input.Writer.WriteAsync(new(protocol, "Timy:Synthetic", "1", OpenSkiTime.TimyUsbHost.TimySdkEvent.Capture(new TimyUsbContractTests.Received { Text = text }), receivedAt)
            { Monotonic = monotonic ?? MonotonicAt(receivedAt) });
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic Timy");
            await foreach (var packet in _input.Reader.ReadAllAsync(ct)) { await receive(packet); }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class SlowStopSource : ITimingSource
    {
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { await Task.Delay(300, CancellationToken.None); } // a device helper still closing
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Commits the write, then reports a storage error once: the caller cannot know the write succeeded.
    private sealed class UncertainStore(ITimingStore inner, bool audit = false, bool runChange = false) : ITimingStore
    {
        private bool _failed;
        private void FailOnce() { if (!_failed) { _failed = true; throw new IOException("Injected uncertain commit"); } }
        public Task<TimingReplayData> ReadTimingAsync(Guid id, CancellationToken ct = default) => inner.ReadTimingAsync(id, ct);
        public Task<CaptureSession> BeginCaptureAsync(Guid id, CaptureOptions options, string who, DateTimeOffset at, CancellationToken ct = default) => inner.BeginCaptureAsync(id, options, who, at, ct);
        public Task<IReadOnlyList<CaptureSession>> BeginCaptureGroupAsync(Guid id, IReadOnlyList<CaptureOptions> options, string who, DateTimeOffset at, CancellationToken ct = default) => inner.BeginCaptureGroupAsync(id, options, who, at, ct);
        public async Task<IReadOnlyList<CaptureSession>> SwitchCaptureGroupAsync(IReadOnlyList<Guid> previous, Guid id, IReadOnlyList<CaptureOptions> options, string who, DateTimeOffset at, CancellationToken ct = default)
        {
            var sessions = await inner.SwitchCaptureGroupAsync(previous, id, options, who, at, ct);
            if (runChange) { FailOnce(); }
            return sessions;
        }
        public Task AppendRawAsync(RawTimingPacket packet, CancellationToken ct = default) => inner.AppendRawAsync(packet, ct);
        public Task EndCaptureAsync(Guid id, DateTimeOffset at, CancellationToken ct = default) => inner.EndCaptureAsync(id, at, ct);
        public Task<IReadOnlyList<TimingAudit>> AppendTimingAuditBatchAsync(Guid id, long version, IReadOnlyList<TimingAuditChange> changes,
            string who, string why, DateTimeOffset at, CommandContext? context, bool startsRun = false, CancellationToken ct = default)
            => inner.AppendTimingAuditBatchAsync(id, version, changes, who, why, at, context, startsRun, ct);
        public async Task<TimingAudit> AppendTimingAuditAsync(Guid id, long version, TimingDecision before, TimingDecision after,
            string who, string why, DateTimeOffset at, CommandContext? context, long? undo = null, bool startsRun = false, CancellationToken ct = default)
        {
            var saved = await inner.AppendTimingAuditAsync(id, version, before, after, who, why, at, context, undo, startsRun, ct);
            if (audit) { FailOnce(); }
            return saved;
        }
    }
}
