using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class TimestampTransferTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DragFinishedOrClassifiedRacerToStartRestartsWithNewImpulsesAndKeepsTheOldOnes(bool classified)
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, folder.File, 1, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id); await timing.FollowStartOrderAsync(true);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Test", TimingRulesTests.Date, Simulation: true)
            { IntermediateChannels = [2] }, "Operator");
        var bib = list.Plan.Entries[0].Bib;
        var alreadyWaiting = await Assert.ThrowsAsync<DomainValidationException>(() =>
            timing.MoveToStartAsync(list.Id, bib, null, [], "Operator"));
        Assert.Contains("already waiting", alreadyWaiting.Message, StringComparison.Ordinal);
        Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Audit);
        await Pulse(timing, source, 0, 0);
        await Pulse(timing, source, 2, 10);
        var onCourse = timing.Snapshot!.Results.Single();
        await Pulse(timing, source, 1, 40);
        if (classified)
        { await timing.CorrectAsync(new(DecisionKind.Status, CompetitorId: list.Plan.Entries[0].Entrant.CompetitorId,
            Status: TimingStatus.DSQ), "Operator", "Synthetic classification"); }
        var before = await workspace.ReadTimingAsync(list.Id);
        var result = timing.Snapshot!.Results.Single();
        var originalKeys = timing.Snapshot.Observations.Where(x => x.Bib == bib).Select(x => x.Observation.Key).ToArray();
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveToStartAsync(Guid.NewGuid(), bib, result.StartKey,
            originalKeys, "Operator"));
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveToStartAsync(list.Id, bib, result.StartKey,
            originalKeys, "Operator", expectedResult: onCourse));
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveToStartAsync(list.Id, bib, result.StartKey,
            [], "Operator"));
        Assert.Equal(before.Audit, (await workspace.ReadTimingAsync(list.Id)).Audit);
        await timing.MoveToStartAsync(list.Id, bib, result.StartKey, originalKeys, "Operator");
        Assert.Equal(TimingStatus.Ready, timing.Snapshot!.Results.Single().Status);
        Assert.Equal(bib, timing.ArmedStart);
        Assert.All(timing.Snapshot.Observations.Where(x => originalKeys.Contains(x.Observation.Key)),
            x => Assert.Equal("Ignored", x.State));
        var saved = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(before.Audit.Count + originalKeys.Length + (classified ? 1 : 0), saved.Audit.Count);
        Assert.Equal(before.Packets.Select(x => Convert.ToHexString(x.Bytes)), saved.Packets.Select(x => Convert.ToHexString(x.Bytes)));
        await Pulse(timing, source, 0, 60);
        await Pulse(timing, source, 1, 90);
        Assert.Equal(3000, timing.Snapshot!.Results.Single().Hundredths);
        await timing.StopAsync(); await workspace.CloseAsync(); await workspace.OpenAsync(folder.File);
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Equal(3000, workspace.Timing.Snapshot!.Results.Single().Hundredths);
        Assert.All(workspace.Timing.Snapshot.Observations.Where(x => originalKeys.Contains(x.Observation.Key)),
            x => Assert.Equal("Ignored", x.State));
    }

    [Fact]
    public async Task ReturnToStartAffectsOnlyTheTargetInTheSelectedRun()
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, folder.File, 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        await timing.FollowStartOrderAsync(true);
        var options = new CaptureOptions("Simulator", "Test", TimingRulesTests.Date, Simulation: true);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, options, "Operator");
        await Pulse(timing, source, 0, 0);
        await Pulse(timing, source, 1, 30);
        await Pulse(timing, source, 0, 40);
        await Pulse(timing, source, 1, 75);
        await timing.StopAsync();

        var firstBefore = await workspace.ReadTimingAsync(first.Id);
        var plan = FisStartOrder.SecondRun(firstBefore.List, timing.Snapshot!.ToRunFinishes());
        var revision = (await workspace.ReadAsync()).Revision;
        var lists = await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Timing input",
            TimingRulesTests.At, TimingReplay.InputVersion(firstBefore)));
        var second = lists.Revisions.Single(x => x.Plan.RunNumber == 2);
        await timing.SelectRunAsync(second.Id);
        await timing.FollowStartOrderAsync(true);
        var secondSource = new SimulatorTimingSource();
        await timing.StartAsync(secondSource, options, "Operator");
        await Pulse(timing, secondSource, 0, 120);
        await Pulse(timing, secondSource, 1, 150);
        await Pulse(timing, secondSource, 0, 160);
        var target = timing.Snapshot!.Results.Single(x => x.Status == TimingStatus.OnCourse);
        var other = timing.Snapshot.Results.Single(x => x.Status == TimingStatus.Finished);
        var assigned = timing.Snapshot.Observations.Where(x => x.Bib == target.Bib).Select(x => x.Observation.Key).ToArray();

        await timing.MoveToStartAsync(second.Id, target.Bib, target.StartKey, assigned, "Operator", expectedResult: target);
        Assert.Equal(TimingStatus.Ready, timing.Snapshot!.Results.Single(x => x.Bib == target.Bib).Status);
        Assert.Equal(3000, timing.Snapshot.Results.Single(x => x.Bib == other.Bib).Hundredths);
        Assert.Equal(other.FinishKey, timing.Snapshot.Results.Single(x => x.Bib == other.Bib).FinishKey);
        var firstAfter = await workspace.ReadTimingAsync(first.Id);
        Assert.Equal(firstBefore.Audit, firstAfter.Audit);
        Assert.Equal(firstBefore.Packets.Select(x => Convert.ToHexString(x.Bytes)), firstAfter.Packets.Select(x => Convert.ToHexString(x.Bytes)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishTransferReturnsPreviousRacerToCourseAndPreservesAllOriginalInput(bool replaceExisting)
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, folder.File, 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Test", TimingRulesTests.Date, Simulation: true), "Operator");
        var a = list.Plan.Entries[0].Bib; var b = list.Plan.Entries[1].Bib;
        await Pulse(timing, source, 0, 0);
        await Pulse(timing, source, 0, 5);
        await Pulse(timing, source, 1, 40);
        var finish = timing.Snapshot!.Results.Single(x => x.Bib == a).FinishKey!;
        if (replaceExisting) { await Pulse(timing, source, 1, 45); }
        var before = await workspace.ReadTimingAsync(list.Id);
        var target = TimingEngine.CurrentDecision(new(DecisionKind.Assignment, finish), timing.Snapshot!.Audit);
        var keys = timing.Snapshot.Observations.Where(x => x.Bib == b).Select(x => x.Observation.Key).ToArray();
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveTimestampAsync(Guid.NewGuid(), b, finish, target, keys, "Operator"));
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveTimestampAsync(list.Id, b, finish, target with { Bib = null }, keys, "Operator"));
        if (replaceExisting)
        { await Assert.ThrowsAsync<DomainValidationException>(() => timing.MoveTimestampAsync(list.Id, b, finish, target, [], "Operator")); }
        Assert.Equal(before.Audit.Count, (await workspace.ReadTimingAsync(list.Id)).Audit.Count);
        await timing.MoveTimestampAsync(list.Id, b, finish, target, keys, "Operator");
        Assert.Equal(TimingStatus.OnCourse, timing.Snapshot!.Results.Single(x => x.Bib == a).Status);
        Assert.Equal(a, timing.ArmedFinish);
        Assert.Equal(3500, timing.Snapshot.Results.Single(x => x.Bib == b).Hundredths);
        var saved = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(before.Audit.Count + (replaceExisting ? 2 : 1), saved.Audit.Count);
        Assert.Equal(before.Packets.Select(x => Convert.ToHexString(x.Bytes)), saved.Packets.Select(x => Convert.ToHexString(x.Bytes)));
        Assert.All(saved.Audit.Skip(before.Audit.Count), x => Assert.Equal("Operator", x.Operator));
        Assert.Equal(replaceExisting ? 1 : 0, timing.Snapshot.Observations.Count(x => x.State == "Unassigned"));
        await Pulse(timing, source, 1, 50);
        Assert.Equal(5000, timing.Snapshot!.Results.Single(x => x.Bib == a).Hundredths);
        await timing.StopAsync(); await workspace.CloseAsync(); await workspace.OpenAsync(folder.File);
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Equal(3500, workspace.Timing.Snapshot!.Results.Single(x => x.Bib == b).Hundredths);
        Assert.Equal(5000, workspace.Timing.Snapshot.Results.Single(x => x.Bib == a).Hundredths);
    }

    [Fact]
    public async Task TimestampReplacementRollsBackBothAssignmentsWhenSecondAuditInsertFails()
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, folder.File, 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id); await timing.FollowStartOrderAsync(true);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Test", TimingRulesTests.Date, Simulation: true), "Operator");
        await Pulse(timing, source, 0, 0); await Pulse(timing, source, 0, 5);
        await Pulse(timing, source, 1, 40); await Pulse(timing, source, 1, 45);
        await timing.StopAsync();
        var snapshot = timing.Snapshot!;
        var a = snapshot.Results[0]; var b = snapshot.Results[1];
        var target = TimingEngine.CurrentDecision(new(DecisionKind.Assignment, a.FinishKey), snapshot.Audit);
        var sourceKeys = snapshot.Observations.Where(x => x.Bib == b.Bib).Select(x => x.Observation.Key).ToArray();
        await using (var sql = new SqliteConnection($"Data Source={folder.File};Pooling=False"))
        {
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            // The first insert releases B's old finish; fail the subsequent attribution insert.
            command.CommandText = "CREATE TRIGGER FailTransfer BEFORE INSERT ON TimingAudit WHEN NEW.Reason LIKE 'Drag timestamp%' AND json_extract(NEW.AfterJson, '$.Bib') IS NOT NULL BEGIN SELECT RAISE(ABORT, 'Injected second audit failure'); END";
            await command.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<SeriesFileException>(() => timing.MoveTimestampAsync(list.Id, b.Bib, a.FinishKey!, target, sourceKeys, "Operator"));
        Assert.Equal(snapshot.AuditVersion, timing.Snapshot!.AuditVersion);
        Assert.Equal(snapshot.Audit, (await workspace.ReadTimingAsync(list.Id)).Audit);
        await workspace.CloseAsync();
        // The injected trigger is not part of a valid file; opening refuses a changed schema.
        await using (var sql = new SqliteConnection($"Data Source={folder.File};Pooling=False"))
        {
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            command.CommandText = "DROP TRIGGER FailTransfer";
            await command.ExecuteNonQueryAsync();
        }
        await workspace.OpenAsync(folder.File); await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.All(workspace.Timing.Snapshot!.Results, x => Assert.Equal(4000, x.Hundredths));
    }

    private static async Task Pulse(TimingWorkspace timing, SimulatorTimingSource source, int channel, int seconds)
    {
        var count = timing.Snapshot!.Observations.Count;
        await source.PulseAsync(channel, TimeSpan.FromHours(12).Ticks + seconds * TimeSpan.TicksPerSecond);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count > count);
        await timing.FollowStartOrderAsync(true);
    }

    private sealed class TestFolder : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-transfer-tests", Guid.NewGuid().ToString("N"));
        public string File => Path.Combine(_root, "synthetic.ost");
        public TestFolder() => Directory.CreateDirectory(_root);
        public void Dispose()
        {
            if (!Path.GetFullPath(_root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-transfer-tests") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { throw new InvalidOperationException("Unexpected test folder."); }
            Directory.Delete(_root, true);
        }
    }
}
