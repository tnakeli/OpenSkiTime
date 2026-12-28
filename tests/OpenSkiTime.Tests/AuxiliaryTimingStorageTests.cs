using System.Text;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class AuxiliaryTimingStorageTests
{
    [Fact]
    public async Task ConcurrentAAndBAreIsolatedAndStoppingADoesNotReleaseBLease()
    {
        using var folder = new Folder();
        var path = folder.PathFor("race.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var a = workspace.Timing!; var b = workspace.Auxiliary!;
        await a.SelectRunAsync(list.Id);
        var sourceA = new SimulatorTimingSource(); var sourceB = new PacketSource();
        await Task.WhenAll(a.StartAsync(sourceA, Options("A"), "Operator"),
            b.StartAsync(list.Id, AuxiliaryTimingRole.B, sourceB, Options("B"), "Operator"));
        await sourceA.PulseAsync(0, TimeSpan.FromHours(12).Ticks, 1);
        await sourceA.PulseAsync(1, TimeSpan.FromHours(12).Ticks + TimeSpan.FromSeconds(60).Ticks, 1);
        await TimingStorageTests.UntilAsync(() => a.Snapshot!.Complete);
        var authoritative = await workspace.ReadTimingAsync(list.Id);
        var version = TimingReplay.InputVersion(authoritative);
        var result = Assert.Single(a.Snapshot!.Results);
        await sourceB.SendAsync("0001* C0 12:00:00.0001\r");
        await sourceB.SendAsync("0001* C1 12:01:00.0002\r");
        await sourceB.SendAsync("broken\0input\r");
        await sourceB.SendAsync("0001* C1 12:01:00.0002\r");
        await TimingStorageTests.UntilAsync(() => b.State(AuxiliaryTimingRole.B).SavedPackets == 4 && b.State(AuxiliaryTimingRole.B).Observations.Count == 4);
        Assert.Equal(result, Assert.Single(a.Snapshot.Results));
        Assert.Equal(version, TimingReplay.InputVersion(await workspace.ReadTimingAsync(list.Id)));
        Assert.Equal(2, (await workspace.ReadTimingAsync(list.Id)).Packets.Count);
        Assert.Equal(4, b.State(AuxiliaryTimingRole.B).Observations.Count);
        await a.StopAsync();
        Assert.True(b.IsActive);
        await using var other = await new SqliteSeriesFileStore().OpenAsync(path);
        await Assert.ThrowsAsync<SeriesFileException>(() => ((ITimingStore)other).BeginCaptureAsync(list.Id, Options("other"), "Other", TimingRulesTests.At));
        await Assert.ThrowsAsync<SeriesFileException>(() => ((IAuxiliaryTimingStore)other).BeginAuxiliaryCaptureAsync(list.Id,
            AuxiliaryTimingRole.HandStart, Options("other"), "Other", TimingRulesTests.At, false));
        await sourceB.SendAsync("0002 C0 12:02:00.0000\r");
        await TimingStorageTests.UntilAsync(() => b.State(AuxiliaryTimingRole.B).SavedPackets == 5);
        await b.StopAsync(AuxiliaryTimingRole.B);
        var next = await ((ITimingStore)other).BeginCaptureAsync(list.Id, Options("other"), "Other", TimingRulesTests.At);
        await ((ITimingStore)other).EndCaptureAsync(next.Id, TimingRulesTests.At);
    }

    [Fact]
    public async Task StoppingBLeavesACapturingAndSeriesCloseDrainsAllRolesIntoPortableBackup()
    {
        using var folder = new Folder();
        var path = folder.PathFor("portable.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        await workspace.Timing!.SelectRunAsync(list.Id);
        var a = new SimulatorTimingSource(); var b = new PacketSource();
        await workspace.Timing.StartAsync(a, Options("A"), "Operator");
        await workspace.Auxiliary!.StartAsync(list.Id, AuxiliaryTimingRole.B, b, Options("B"), "Operator");
        await b.SendAsync("bad\r");
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        Assert.True(workspace.Timing.IsActive);
        await using var other = await new SqliteSeriesFileStore().OpenAsync(path);
        await Assert.ThrowsAsync<SeriesFileException>(() => ((IAuxiliaryTimingStore)other).BeginAuxiliaryCaptureAsync(list.Id,
            AuxiliaryTimingRole.B, Options("other"), "Other", TimingRulesTests.At, false));
        var start = new PacketSource(); var finish = new PacketSource();
        var handOptions = Options("Hand") with { StartChannel = 0, FinishChannel = 0 };
        await workspace.Auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.HandStart, start, handOptions, "Operator", false);
        await workspace.Auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.HandFinish, finish, handOptions, "Operator", false);
        await start.SendAsync("0001 C0M 12:00:00.12\r");
        await finish.SendAsync("0001 C0M 12:01:00.34\r");
        await a.PulseAsync(0, TimeSpan.FromHours(12).Ticks, 1);
        await workspace.CloseAsync();
        await workspace.OpenAsync(path);
        var before = await workspace.ReadAuxiliaryTimingAsync(list.Id);
        Assert.Equal(3, before.Packets.Count);
        Assert.All(before.Sessions, x => Assert.True(x.Capture.CleanStop));
        var decoded = before.Decode(new AlgeDecoderFactory());
        Assert.Contains(decoded, x => x.Role == AuxiliaryTimingRole.HandStart && x.Observation.Channel == 0 && x.Observation.Precision == 2);
        Assert.Contains(decoded, x => x.Role == AuxiliaryTimingRole.HandFinish && x.Observation.Channel == 1 && x.Observation.Precision == 2);
        Assert.All(decoded.Where(x => x.Role != AuxiliaryTimingRole.B), x => Assert.False(x.Live));
        Assert.Single((await workspace.ReadTimingAsync(list.Id)).Packets);
        var backup = folder.PathFor("backup.ost");
        await workspace.BackupAsync(backup);
        await workspace.OpenAsync(backup);
        var restored = await workspace.ReadAuxiliaryTimingAsync(list.Id);
        Assert.Equal(before.Packets.OrderBy(x => x.SessionId).Select(x => Convert.ToHexString(x.Bytes)),
            restored.Packets.OrderBy(x => x.SessionId).Select(x => Convert.ToHexString(x.Bytes)));
        Assert.Equal(decoded, restored.Decode(new AlgeDecoderFactory()));
        await using var sql = new SqliteConnection($"Data Source={backup};Pooling=False");
        await sql.OpenAsync();
        foreach (var statement in new[] { "UPDATE AuxiliaryRawPackets SET Bytes=X'00'", "DELETE FROM AuxiliaryRawPackets" })
        {
            using var command = sql.CreateCommand(); command.CommandText = statement;
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
    }

    [Fact]
    public async Task FailedAuxiliaryCommitIsNotShownSavedAndRetryPreservesOriginalPacketExactlyOnce()
    {
        using var folder = new Folder();
        var path = folder.PathFor("failure.ost");
        Guid listId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        { listId = (await TimingStorageTests.SeedAsync(setup, path, 1)).Id; }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(path);
        var store = new UncertainStore((IAuxiliaryTimingStore)session);
        await using var b = new AuxiliaryTimingWorkspace(store, new AlgeDecoderFactory());
        await using var a = new TimingWorkspace((ITimingStore)session, new AlgeDecoderFactory());
        await a.SelectRunAsync(listId);
        var sourceA = new SimulatorTimingSource(); var sourceB = new PacketSource();
        await a.StartAsync(sourceA, Options("A"), "Operator");
        await b.StartAsync(listId, AuxiliaryTimingRole.B, sourceB, Options("B"), "Operator");
        await sourceB.SendAsync("0001* C0 12:00:00.0000001\r");
        await TimingStorageTests.UntilAsync(() => b.State(AuxiliaryTimingRole.B).Fault is not null);
        Assert.Equal(1, b.State(AuxiliaryTimingRole.B).Pending);
        Assert.Equal(0, b.State(AuxiliaryTimingRole.B).SavedPackets);
        Assert.Empty(b.State(AuxiliaryTimingRole.B).Observations);
        await sourceA.PulseAsync(0, TimeSpan.FromHours(12).Ticks, 1);
        await TimingStorageTests.UntilAsync(() => a.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        await Assert.ThrowsAsync<SeriesFileException>(() => b.StopAsync(AuxiliaryTimingRole.B));
        b.RetryStorage(AuxiliaryTimingRole.B);
        await b.StopAsync(AuxiliaryTimingRole.B);
        Assert.Equal(1, b.State(AuxiliaryTimingRole.B).SavedPackets);
        Assert.Null(b.State(AuxiliaryTimingRole.B).Fault);
        Assert.Single((await store.ReadAuxiliaryTimingAsync(listId)).Packets);
        Assert.True(a.IsActive);
        await a.StopAsync();
    }

    [Fact]
    public async Task AuxiliaryObservationCannotBeAssignedThroughAuthoritativeStore()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, folder.PathFor("isolation.ost"), 1);
        var source = new PacketSource();
        await workspace.Auxiliary!.StartAsync(list.Id, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
        await source.SendAsync("0001* C0 12:00:00.0001\r");
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        var observation = Assert.Single((await workspace.ReadAuxiliaryTimingAsync(list.Id)).Decode(new AlgeDecoderFactory()));
        await workspace.Timing!.SelectRunAsync(list.Id);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.Timing.CorrectAsync(
            new(DecisionKind.Assignment, observation.Observation.Key, Bib: 1), "Operator", "Attempt invalid assignment"));
        Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Audit);
        Assert.Empty(workspace.Timing.Snapshot!.Observations);
    }

    [Fact]
    public async Task LiveRunSwitchKeepsFragmentInOriginalRunAndContinuesSameTransport()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, folder.PathFor("switch.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var desk = await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision,
            "Operator", "Synthetic second run", TimingRulesTests.At));
        var second = desk.Revisions.Single(x => x.Plan.RunNumber == 2);
        var source = new PacketSource();
        await workspace.Auxiliary!.StartAsync(first.Id, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
        await source.SendAsync("0001 C0 12:00:");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        var switching = workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, second.Id);
        await source.SendAsync("00.0001\r");
        await switching;
        Assert.Equal(second.Id, workspace.Auxiliary.State(AuxiliaryTimingRole.B).ListId);
        await source.SendAsync("0001 C0 13:00:00.0002\r");
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        var old = await workspace.ReadAuxiliaryTimingAsync(first.Id);
        var next = await workspace.ReadAuxiliaryTimingAsync(second.Id);
        Assert.Equal(2, old.Packets.Count);
        Assert.Single(next.Packets);
        Assert.Equal(TimingRulesTests.Date.ToDateTime(new TimeOnly(12, 0)).Ticks + 1000,
            Assert.Single(old.Decode(new AlgeDecoderFactory())).Observation.DeviceTicks);
        Assert.Equal(TimingRulesTests.Date.ToDateTime(new TimeOnly(13, 0)).Ticks + 2000,
            Assert.Single(next.Decode(new AlgeDecoderFactory())).Observation.DeviceTicks);
        Assert.Empty((await workspace.ReadTimingAsync(first.Id)).Packets);
        Assert.Empty((await workspace.ReadTimingAsync(second.Id)).Packets);
    }

    [Fact]
    public async Task AlgeResultsHistoryOfAnotherRunIsNeverEvidenceOfTheRunThatReceivesIt()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var (first, second) = await TwoRunsAsync(workspace, folder.PathFor("history.ost"));
        var options = AlgeOptions("4711");
        long[] Impulses(IEnumerable<AuxiliaryTimingObservation> observations) => observations
            .Where(x => x.Observation.Kind == ObservationKind.Impulse).Select(x => x.Observation.SourceInstantTicks!.Value).Order().ToArray();
        async Task<DateTimeOffset> SendNowAsync(PacketSource source, string channel)
        {
            await Task.Delay(20);
            var at = DateTimeOffset.UtcNow;
            await source.SendAsync(Trigger("4711", channel, at));
            await Task.Delay(20);
            return at;
        }

        // Run 1, with a reconnect before the run changes.
        var source = new PacketSource("alge-results/v1");
        await workspace.Auxiliary!.StartAsync(first.Id, AuxiliaryTimingRole.B, source, options, "Operator");
        var start1 = await SendNowAsync(source, "C0");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Count == 1);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        source = new PacketSource("alge-results/v1");
        await workspace.Auxiliary.StartAsync(first.Id, AuxiliaryTimingRole.B, source, options, "Operator");
        var finish1 = await SendNowAsync(source, "C1");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Count == 1);
        await workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, second.Id);
        // ALGE Results reads its history again: run 1's triggers arrive in run 2, then a trigger of run 2.
        await source.SendAsync(Trigger("4711", "C0", start1));
        await source.SendAsync(Trigger("4711", "C1", finish1));
        var start2 = await SendNowAsync(source, "C0");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B) is { SavedPackets: 3 } state
            && state.Observations.Any(x => x.Observation.SourceInstantTicks == start2.UtcTicks));
        Assert.Equal([start2.UtcTicks], Impulses(workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations));
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);

        // Reconnecting (or reopening Timing) in run 2 reads the history again from the original receive-from time.
        source = new PacketSource("alge-results/v1");
        await workspace.Auxiliary.StartAsync(second.Id, AuxiliaryTimingRole.B, source, options, "Operator");
        await source.SendAsync(Trigger("4711", "C0", start1));
        var finish2 = await SendNowAsync(source, "C1");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations
            .Any(x => x.Observation.SourceInstantTicks == finish2.UtcTicks));
        Assert.Equal([finish2.UtcTicks], Impulses(workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations));

        // Live back to run 1 to recover it: a run 1 trigger never received before is run 1 evidence; run 2's history is not.
        await workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, first.Id);
        var late1 = finish1.AddTicks(1);
        await source.SendAsync(Trigger("4711", "C1", late1));
        await source.SendAsync(Trigger("4711", "C0", start2));
        await source.SendAsync(Trigger("4711", "C1", finish2));
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 3);
        // And forward to run 2 again: the late run 1 trigger is not run 2's.
        await workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, second.Id);
        await source.SendAsync(Trigger("4711", "C1", late1));
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);

        var run1 = await workspace.ReadAuxiliaryTimingAsync(first.Id);
        var run2 = await workspace.ReadAuxiliaryTimingAsync(second.Id);
        Assert.Equal(1 + 1 + 3, run1.Packets.Count); // raw input is kept unchanged
        Assert.Equal(3 + 2 + 1, run2.Packets.Count);
        Assert.Equal([start1.UtcTicks, finish1.UtcTicks, late1.UtcTicks], Impulses(run1.Decode(new AlgeDecoderFactory())));
        var decoded2 = run2.Decode(new AlgeDecoderFactory());
        Assert.Equal([start2.UtcTicks, finish2.UtcTicks], Impulses(decoded2));
        Assert.Equal(4, decoded2.Count(x => x.Observation.Kind == ObservationKind.Information
            && x.Observation.Message.Contains("another run", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TimingSystemAMarksWhenARunWasTimedAlsoWithoutASupportingClockThere()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var (first, second) = await TwoRunsAsync(workspace, folder.PathFor("primary.ost"));
        // Run 1 is timed with A only; the B Clock first connects in run 2 and reads run 1's history.
        await workspace.Timing!.SelectRunAsync(first.Id);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), new("Synthetic", "A", TimingRulesTests.Date), "Operator");
        await Task.Delay(20);
        var duringRun1 = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        await workspace.Timing.StopAsync();
        var beforeRun2 = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        await workspace.Timing.SelectRunAsync(second.Id);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), new("Synthetic", "A", TimingRulesTests.Date), "Operator");
        var source = new PacketSource("alge-results/v1");
        await workspace.Auxiliary!.StartAsync(second.Id, AuxiliaryTimingRole.B, source, AlgeOptions("4711"), "Operator");
        await source.SendAsync(Trigger("4711", "C0", duringRun1));
        await source.SendAsync(Trigger("4711", "C1", beforeRun2)); // between the runs: kept by the run that receives it
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 2);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        await workspace.Timing.StopAsync();
        var decoded = (await workspace.ReadAuxiliaryTimingAsync(second.Id)).Decode(new AlgeDecoderFactory());
        Assert.Equal([beforeRun2.UtcTicks], decoded.Where(x => x.Observation.Kind == ObservationKind.Impulse).Select(x => x.Observation.SourceInstantTicks));
    }

    [Fact]
    public void RunWindowsEndAtTheNextRunWhenTheirEndWasNotRecorded()
    {
        var run1 = Guid.NewGuid(); var run2 = Guid.NewGuid();
        var t = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var windows = RunWindows.From([
            (run1, t, null),                          // A of run 1, interrupted
            (run1, t.AddMinutes(1), t.AddMinutes(5)), // a supporting clock of run 1, closed: does not end A
            (run2, t.AddMinutes(30), null)]);         // run 2, still running
        Assert.Equal(t.AddMinutes(30), windows[0].To);
        Assert.Null(windows[2].To);
        Assert.True(RunWindows.BelongsToAnotherRun(windows, run2, t.AddMinutes(20).UtcTicks));  // run 1 still timed
        Assert.False(RunWindows.BelongsToAnotherRun(windows, run1, t.AddMinutes(20).UtcTicks));
        Assert.True(RunWindows.BelongsToAnotherRun(windows, run1, t.AddMinutes(40).UtcTicks));
        Assert.False(RunWindows.BelongsToAnotherRun(windows, run2, t.AddMinutes(-5).UtcTicks)); // before any timing
        // While both runs are being timed (a clock still finishing a message), a reading is kept by either run.
        windows = RunWindows.From([(run1, t, t.AddMinutes(31)), (run2, t.AddMinutes(30), null)]);
        Assert.False(RunWindows.BelongsToAnotherRun(windows, run1, t.AddSeconds(30 * 60 + 30).UtcTicks));
        Assert.False(RunWindows.BelongsToAnotherRun(windows, run2, t.AddSeconds(30 * 60 + 30).UtcTicks));
        Assert.False(RunWindows.BelongsToAnotherRun([], run1, t.UtcTicks));
    }

    private static async Task<(StartListRevision First, StartListRevision Second)> TwoRunsAsync(SeriesWorkspace workspace, string path)
    {
        var first = await TimingStorageTests.SeedAsync(workspace, path, 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision,
            "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2);
        return (first, second);
    }

    private static CaptureOptions AlgeOptions(string device) => new(TimingSourceTypes.AlgeResultsLabel, device + "/0", TimingRulesTests.Date)
        { Routes = [new(0, 0, device), new(1, 1, device)], ClockGroup = "cloud" };

    [Fact]
    public async Task LocalDevicesKeepEveryReadingAfterALiveRunSwitch()
    {
        // Timy and serial devices do not read their history again: a reading after a run change is always this run's.
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, folder.PathFor("local.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision,
            "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var source = new PacketSource();
        await workspace.Auxiliary!.StartAsync(first.Id, AuxiliaryTimingRole.B, source, Options("B") with { ClockGroup = "local" }, "Operator");
        await source.SendAsync("0001 C0 12:00:00.0001\r");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Count == 1);
        await workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, second.Id);
        await source.SendAsync("0002 C0 11:00:00.0001\r"); // a reset device clock: earlier time of day, still this run
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Count == 1);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        var next = await workspace.ReadAuxiliaryTimingAsync(second.Id);
        Assert.Single(next.Decode(new AlgeDecoderFactory()), x => x.Observation.Kind == ObservationKind.Impulse);
    }

    private static string Trigger(string device, string channel, DateTimeOffset instant)
    {
        // The decoder reads the ALGE Results timestamp on the tick scale since the Unix epoch.
        var stamp = instant.UtcTicks - DateTime.UnixEpoch.Ticks;
        return $$"""{"type":"ENTITY_ADD","dto":{"deviceId":"{{device}}","timestamp":{{stamp}},"timingChannel":"{{channel}}","fallingEdge":true,"valid":true,"blocked":false,"type":"StartNumberTrigger","timeOffset":0},"entityType":"TriggerDto"}""";
    }

    [Fact]
    public async Task InterruptedAuxiliaryCaptureReopensForReviewWithoutAWarningOrInput()
    {
        using var folder = new Folder();
        var path = folder.PathFor("interrupted.ost");
        Guid listId;
        await using (var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
        {
            listId = (await TimingStorageTests.SeedAsync(workspace, path, 1)).Id;
            var source = new PacketSource();
            await workspace.Auxiliary!.StartAsync(listId, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
            await source.SendAsync("partial");
            await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        }
        await using (var sql = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            command.CommandText = "UPDATE AuxiliaryCaptures SET CleanStop=0, StoppedAt=NULL";
            await command.ExecuteNonQueryAsync();
        }
        await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        await reopened.OpenAsync(path);
        var auxiliary = await reopened.ReadAuxiliaryTimingAsync(listId);
        Assert.Equal("partial", Encoding.ASCII.GetString(Assert.Single(auxiliary.Packets).Bytes));
        Assert.Equal(2, auxiliary.Decode(new AlgeDecoderFactory()).Count);
        await reopened.Timing!.SelectRunAsync(listId);
        Assert.Empty(reopened.Timing.Snapshot!.Observations);
        Assert.Equal(0, reopened.Timing.Snapshot.Unresolved);
    }

    [Fact]
    public async Task StopCanDrainWhileRunSwitchWaitsForIncompleteDeviceMessage()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, folder.PathFor("pending-switch.ost"), 1);
        var source = new PacketSource();
        await workspace.Auxiliary!.StartAsync(first.Id, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
        await source.SendAsync("0001 C0 12:00:");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        var switching = workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, Guid.NewGuid());
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SeriesFileException>(() => switching);
        Assert.False(workspace.Auxiliary.IsActive);
        var data = await workspace.ReadAuxiliaryTimingAsync(first.Id);
        Assert.Single(data.Packets);
        Assert.True(Assert.Single(data.Sessions).Capture.CleanStop);
        Assert.Equal(ObservationKind.Invalid, Assert.Single(data.Decode(new AlgeDecoderFactory())).Observation.Kind);
    }

    [Fact]
    public async Task AlgeResultsReadingsWaitWhileTheRunWindowsCannotBeRead()
    {
        using var folder = new Folder();
        var path = folder.PathFor("held.ost");
        Guid firstId; Guid secondId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var (first, second) = await TwoRunsAsync(setup, path);
            firstId = first.Id; secondId = second.Id;
        }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(path);
        var store = new WindowsStore((IAuxiliaryTimingStore)session);
        await using var auxiliary = new AuxiliaryTimingWorkspace(store, new AlgeDecoderFactory());
        var source = new PacketSource("alge-results/v1");
        await auxiliary.StartAsync(firstId, AuxiliaryTimingRole.B, source, AlgeOptions("4711"), "Operator");
        await Task.Delay(20);
        var run1 = DateTimeOffset.UtcNow;
        await source.SendAsync(Trigger("4711", "C0", run1));
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Observations.Count == 1);
        await Task.Delay(20);
        store.FailWindows = true;
        await auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, secondId);
        await source.SendAsync(Trigger("4711", "C0", run1)); // run 1's history, read again
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        var state = auxiliary.State(AuxiliaryTimingRole.B);
        Assert.True(state.EvidenceHeld);
        Assert.Empty(state.Observations); // saved, but not shown as this run's
        store.FailWindows = false;
        await Task.Delay(20);
        var run2 = DateTimeOffset.UtcNow;
        await source.SendAsync(Trigger("4711", "C1", run2));
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Observations
            .Any(x => x.Observation.SourceInstantTicks == run2.UtcTicks));
        Assert.False(auxiliary.State(AuxiliaryTimingRole.B).EvidenceHeld);
        Assert.Equal([run2.UtcTicks], auxiliary.State(AuxiliaryTimingRole.B).Observations
            .Where(x => x.Observation.Kind == ObservationKind.Impulse).Select(x => x.Observation.SourceInstantTicks));
        await auxiliary.StopAsync(AuxiliaryTimingRole.B);
    }

    [Fact]
    public async Task TwoDevicesRollBackTogetherThenRecoverOneBoundaryAfterLostAcknowledgement()
    {
        using var folder = new Folder();
        var path = folder.PathFor("group.ost");
        Guid firstId; Guid secondId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var first = await TimingStorageTests.SeedAsync(setup, path, 1); firstId = first.Id;
            await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
            var plan = FisStartOrder.SecondRun(first,
                first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
            secondId = (await setup.SaveStartListAsync(new(plan, (await setup.ReadAsync()).Revision,
                "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2).Id;
        }

        const AuxiliaryTimingRole role = AuxiliaryTimingRole.B;
        await using (var session = await new SqliteSeriesFileStore().OpenAsync(path))
        {
            var store = (IAuxiliaryTimingStore)session;
            await using var auxiliary = new AuxiliaryTimingWorkspace(new UncertainStore(store, failSwitch: true), new AlgeDecoderFactory());
            var left = new PacketSource(); var right = new PacketSource();
            await auxiliary.StartAsync(firstId, role, [
                new(left, Options("left") with { ClockGroup = "local" }),
                new(right, Options("right") with { ClockGroup = "local" })], "Operator");
            var before = (await store.ReadAuxiliaryTimingAsync(firstId)).Sessions;
            Assert.Equal(2, before.Count);
            await Assert.ThrowsAsync<DomainValidationException>(() =>
                store.SwitchAuxiliaryCaptureAsync(before[0].Capture.Id, secondId, TimingRulesTests.At));

            await using var sql = new SqliteConnection($"Data Source={path};Pooling=False");
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER FailSecond BEFORE INSERT ON AuxiliaryCaptures
                WHEN (SELECT count(*) FROM AuxiliaryCaptures WHERE ListId = NEW.ListId) = 1
                BEGIN SELECT RAISE(ABORT, 'Injected write failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
            var switching = auxiliary.SwitchRunAsync(role, secondId);
            try
            {
                await TimingStorageTests.UntilAsync(() => auxiliary.State(role).Fault is not null);
                Assert.All((await store.ReadAuxiliaryTimingAsync(firstId)).Sessions, x => Assert.False(x.Capture.CleanStop));
                Assert.Empty((await store.ReadAuxiliaryTimingAsync(secondId)).Sessions);
                command.CommandText = "DROP TRIGGER FailSecond";
                await command.ExecuteNonQueryAsync();
                auxiliary.RetryStorage(role);
                await TimingStorageTests.UntilAsync(() => auxiliary.State(role).Fault is not null);
                Assert.Equal(firstId, auxiliary.State(role).ListId);
                Assert.Equal(2, (await store.ReadAuxiliaryTimingAsync(secondId)).Sessions.Count);
            }
            finally { auxiliary.RetryStorage(role); }
            await switching.WaitAsync(TimeSpan.FromSeconds(5));
            await left.SendAsync("0001 C0 12:00:00.0001\r");
            await right.SendAsync("0001 C1 12:00:17.9999\r");
            await TimingStorageTests.UntilAsync(() => auxiliary.State(role).SavedPackets == 2);
            await auxiliary.StopAsync(role);
        }

        await using var reopened = await new SqliteSeriesFileStore().OpenAsync(path);
        var original = await ((IAuxiliaryTimingStore)reopened).ReadAuxiliaryTimingAsync(firstId);
        var next = await ((IAuxiliaryTimingStore)reopened).ReadAuxiliaryTimingAsync(secondId);
        Assert.Equal(2, next.Sessions.Count);
        var boundary = Assert.Single(next.Sessions.Select(x => x.Capture.StartedAt).Distinct());
        Assert.All(original.Sessions, x => { Assert.True(x.Capture.CleanStop); Assert.Equal(boundary, x.Capture.StoppedAt); });
        Assert.All(next.Sessions, x => Assert.True(x.Capture.CleanStop));
        Assert.Equal(2, next.Packets.Count);
        foreach (var device in next.Sessions)
        {
            var packet = Assert.Single(next.Packets, x => x.SessionId == device.Capture.Id);
            Assert.Equal(device.Capture.Options.Endpoint == "left" ? "0001 C0 12:00:00.0001\r" : "0001 C1 12:00:17.9999\r",
                Encoding.ASCII.GetString(packet.Bytes));
        }
    }

    [Fact]
    public async Task UncertainRunSwitchCommitRecoversExactlyOneBoundaryBeforeDrainingPendingInput()
    {
        using var folder = new Folder();
        var path = folder.PathFor("uncertain-switch.ost");
        Guid firstId; Guid secondId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var first = await TimingStorageTests.SeedAsync(setup, path, 1); firstId = first.Id;
            await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
            var plan = FisStartOrder.SecondRun(first,
                first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
            secondId = (await setup.SaveStartListAsync(new(plan, (await setup.ReadAsync()).Revision,
                "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2).Id;
        }
        await using var session = await new SqliteSeriesFileStore().OpenAsync(path);
        var store = new UncertainStore((IAuxiliaryTimingStore)session, failSwitch: true);
        await using var auxiliary = new AuxiliaryTimingWorkspace(store, new AlgeDecoderFactory());
        var source = new PacketSource();
        await auxiliary.StartAsync(firstId, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
        await source.SendAsync("0001 C0 12:00:00.0000\r");
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        var switching = auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, secondId);
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Fault is not null);
        await source.SendAsync("0001 C0 13:00:00.0000\r");
        await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Pending == 1);
        Assert.Equal(firstId, auxiliary.State(AuxiliaryTimingRole.B).ListId);
        await Assert.ThrowsAsync<SeriesFileException>(() => auxiliary.StopAsync(AuxiliaryTimingRole.B));
        auxiliary.RetryStorage(AuxiliaryTimingRole.B);
        await switching.WaitAsync(TimeSpan.FromSeconds(5));
        await auxiliary.StopAsync(AuxiliaryTimingRole.B);
        var previous = await store.ReadAuxiliaryTimingAsync(firstId);
        var next = await store.ReadAuxiliaryTimingAsync(secondId);
        Assert.True(Assert.Single(previous.Sessions).Capture.CleanStop);
        Assert.True(Assert.Single(next.Sessions).Capture.CleanStop);
        Assert.Single(previous.Packets);
        // The impulse came while Run 1 was still active (the change waited for storage): journalled in Run 2 unchanged
        // and marked, kept for review, never Run 2 B Clock evidence.
        var kept = Assert.Single(next.Packets);
        Assert.Equal(("alge-ascii/v1+prior", "0001 C0 13:00:00.0000\r"), (kept.Protocol, Encoding.ASCII.GetString(kept.Bytes)));
        var notice = Assert.Single(next.Decode(new AlgeDecoderFactory())).Observation;
        Assert.Equal(ObservationKind.Invalid, notice.Kind);
        Assert.Contains("previous run was still active", notice.Message, StringComparison.Ordinal);
        Assert.Equal(0, auxiliary.State(AuxiliaryTimingRole.B).Pending);
        Assert.Null(auxiliary.State(AuxiliaryTimingRole.B).Fault);
    }

    [Fact]
    public async Task ACorrectionBegunBeforeADelayedRunChangeIsNoEvidenceOfTheNextRun()
    {
        using var folder = new Folder();
        var path = folder.PathFor("split-correction.ost");
        Guid firstId, secondId;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var first = await TimingStorageTests.SeedAsync(setup, path, 1); firstId = first.Id;
            await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
            var plan = FisStartOrder.SecondRun(first,
                first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
            secondId = (await setup.SaveStartListAsync(new(plan, (await setup.ReadAsync()).Revision,
                "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2).Id;
        }
        await using (var session = await new SqliteSeriesFileStore().OpenAsync(path))
        {
            var store = new UncertainStore((IAuxiliaryTimingStore)session, failSwitch: true);
            await using var auxiliary = new AuxiliaryTimingWorkspace(store, new AlgeDecoderFactory());
            var source = new PacketSource();
            await auxiliary.StartAsync(firstId, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
            var switching = auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, secondId);
            await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Fault is not null);
            await source.SendAsync("c"); // a correction line begins while Run 1 is still active
            await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).Pending == 1);
            auxiliary.RetryStorage(AuxiliaryTimingRole.B);
            await switching.WaitAsync(TimeSpan.FromSeconds(5));
            await source.SendAsync(" 0002 C0 14:00:00.0000\r"); // its rest, after the change took effect
            await source.SendAsync("0003 C0 15:00:00.0000\r"); // genuine Run 2 input
            await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 3);
            await auxiliary.StopAsync(AuxiliaryTimingRole.B);
        }
        // After reopening the series: the correction is kept for review, the later impulse is Run 2 evidence.
        await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        await reopened.OpenAsync(path);
        var next = await reopened.ReadAuxiliaryTimingAsync(secondId);
        Assert.Equal(["alge-ascii/v1+prior", "alge-ascii/v1", "alge-ascii/v1"], next.Packets.Select(x => x.Protocol));
        var decoded = next.Decode(new AlgeDecoderFactory()).Select(x => x.Observation).ToArray();
        Assert.Equal([ObservationKind.Invalid, ObservationKind.Impulse], decoded.Select(x => x.Kind));
        Assert.Contains("previous run was still active", decoded[0].Message, StringComparison.Ordinal);
        Assert.Equal(TimingRulesTests.Date.ToDateTime(new TimeOnly(15, 0)).Ticks, decoded[1].DeviceTicks);
    }

    private static CaptureOptions Options(string endpoint) => new("Synthetic", endpoint, TimingRulesTests.Date, Simulation: true);
    [Fact]
    public async Task InputAHelperAlreadyReceivedStaysInTheRunBeingLeft()
    {
        using var folder = new Folder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, folder.PathFor("ordered.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision,
            "Operator", "Synthetic second run", TimingRulesTests.At))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var source = new BufferingSource();
        await workspace.Auxiliary!.StartAsync(first.Id, AuxiliaryTimingRole.B, source, Options("B"), "Operator");
        source.Receive("0001 C0 12:00:00.0001\r"); // received, still in the helper's buffer
        await workspace.Auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, second.Id);
        await source.SendAsync("0002 C0 13:00:00.0002\r");
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        Assert.Equal(TimingRulesTests.Date.ToDateTime(new TimeOnly(12, 0)).Ticks + 1000,
            Assert.Single((await workspace.ReadAuxiliaryTimingAsync(first.Id)).Decode(new AlgeDecoderFactory())).Observation.DeviceTicks);
        Assert.Equal(TimingRulesTests.Date.ToDateTime(new TimeOnly(13, 0)).Ticks + 2000,
            Assert.Single((await workspace.ReadAuxiliaryTimingAsync(second.Id)).Decode(new AlgeDecoderFactory())).Observation.DeviceTicks);
    }

    // Holds received input until asked to deliver it, as a device helper's buffer can.
    private sealed class BufferingSource : ITimingSource, IOrderedTimingSource
    {
        private readonly Channel<object> _input = Channel.CreateUnbounded<object>();
        private readonly List<byte[]> _held = [];
        public void Receive(string text) { lock (_held) { _held.Add(Encoding.ASCII.GetBytes(text)); } }
        public ValueTask SendAsync(string text) => _input.Writer.WriteAsync(Encoding.ASCII.GetBytes(text));
        public async Task DeliverReceivedAsync(CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_held) { foreach (var bytes in _held) { _input.Writer.TryWrite(bytes); } _held.Clear(); }
            _input.Writer.TryWrite(done);
            await done.Task.WaitAsync(ct);
        }
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic connected");
            using var stop = ct.Register(() => _input.Writer.TryComplete());
            await foreach (var item in _input.Reader.ReadAllAsync(CancellationToken.None))
            {
                if (item is TaskCompletionSource done) { done.TrySetResult(); continue; }
                await receive(new("alge-ascii/v1", "Synthetic", "1", (byte[])item));
            }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class PacketSource(string protocol = "alge-ascii/v1") : ITimingSource
    {
        private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>();
        public ValueTask SendAsync(string text) => _input.Writer.WriteAsync(Encoding.ASCII.GetBytes(text));
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic connected");
            using var stop = ct.Register(() => _input.Writer.TryComplete());
            await foreach (var bytes in _input.Reader.ReadAllAsync(CancellationToken.None))
            { await receive(new(protocol, "Synthetic", "1", bytes)); }
        }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
    private sealed class WindowsStore(IAuxiliaryTimingStore inner) : IAuxiliaryTimingStore
    {
        public volatile bool FailWindows;
        public Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(Guid listId, CancellationToken ct = default) => inner.ReadAuxiliaryTimingAsync(listId, ct);
        public Task<AuxiliaryCaptureSession> BeginAuxiliaryCaptureAsync(Guid listId, AuxiliaryTimingRole role, CaptureOptions options,
            string operatorName, DateTimeOffset at, bool live, CancellationToken ct = default)
            => inner.BeginAuxiliaryCaptureAsync(listId, role, options, operatorName, at, live, ct);
        public Task AppendAuxiliaryRawAsync(RawTimingPacket packet, CancellationToken ct = default) => inner.AppendAuxiliaryRawAsync(packet, ct);
        public Task EndAuxiliaryCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default) => inner.EndAuxiliaryCaptureAsync(sessionId, at, ct);
        public Task<AuxiliaryCaptureSession> SwitchAuxiliaryCaptureAsync(Guid sessionId, Guid listId, DateTimeOffset at, CancellationToken ct = default)
            => inner.SwitchAuxiliaryCaptureAsync(sessionId, listId, at, ct);
        public Task<IReadOnlyList<RunWindow>> ReadRunWindowsAsync(CancellationToken ct = default)
            => FailWindows ? throw new SeriesFileException("Injected storage fault") : inner.ReadRunWindowsAsync(ct);
    }
    private sealed class UncertainStore(IAuxiliaryTimingStore inner, bool failSwitch = false) : IAuxiliaryTimingStore
    {
        private bool _failed;
        public Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(Guid listId, CancellationToken ct = default) => inner.ReadAuxiliaryTimingAsync(listId, ct);
        public Task<AuxiliaryCaptureSession> BeginAuxiliaryCaptureAsync(Guid listId, AuxiliaryTimingRole role, CaptureOptions options,
            string operatorName, DateTimeOffset at, bool live, CancellationToken ct = default)
            => inner.BeginAuxiliaryCaptureAsync(listId, role, options, operatorName, at, live, ct);
        public async Task AppendAuxiliaryRawAsync(RawTimingPacket packet, CancellationToken ct = default)
        {
            await inner.AppendAuxiliaryRawAsync(packet, ct);
            if (!failSwitch && !_failed) { _failed = true; throw new IOException("Injected uncertain commit"); }
        }
        public Task<IReadOnlyList<RunWindow>> ReadRunWindowsAsync(CancellationToken ct = default) => inner.ReadRunWindowsAsync(ct);
        public async Task<IReadOnlyList<AuxiliaryCaptureSession>> SwitchAuxiliaryCaptureGroupAsync(
            IReadOnlyList<Guid> previousSessionIds, Guid listId, DateTimeOffset at, CancellationToken ct = default)
        {
            var result = await inner.SwitchAuxiliaryCaptureGroupAsync(previousSessionIds, listId, at, ct);
            if (failSwitch && !_failed) { _failed = true; throw new IOException("Injected uncertain switch commit"); }
            return result;
        }
        public Task EndAuxiliaryCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
            => inner.EndAuxiliaryCaptureAsync(sessionId, at, ct);
    }
    private sealed class Folder : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "openskitime-aux-tests", Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(_path);
        public string PathFor(string name) => Path.Combine(_path, name);
        public void Dispose() => Directory.Delete(_path, true);
    }
}
