using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class TimingStorageTests
{
    [Fact]
    public async Task StoreRejectsEmptyBatchIdWithoutWritingAnyAuditRows()
    {
        using var folder = new Folder();
        var file = folder.PathFor("empty-batch.ost");
        var files = new SqliteSeriesFileStore();
        await using var workspace = new SeriesWorkspace(files, new AlgeDecoderFactory());
        var list = await SeedAsync(workspace, file, 1);
        await workspace.CloseAsync();

        await using var session = await files.OpenAsync(file);
        var store = (ITimingStore)session;
        var key = ManualTimestamp.KeyPrefix + Guid.NewGuid().ToString("N");
        var manualTime = new TimingDecision(DecisionKind.ManualTime, key);
        var assignment = new TimingDecision(DecisionKind.Assignment, key);
        TimingAuditChange[] edits =
        [
            new(manualTime, manualTime with { Timestamp = new(0, TimeSpan.FromHours(12).Ticks, 2, "Synthetic") }),
            new(assignment, assignment with { Bib = list.Plan.Entries.Single().Bib }) { BatchId = Guid.Empty }
        ];

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            store.AppendTimingAuditBatchAsync(list.Id, 0, edits, "Timer", "Enter missing start", TimingRulesTests.At));
        Assert.Empty((await store.ReadTimingAsync(list.Id)).Audit);

        edits[1] = edits[1] with { BatchId = null };
        var saved = await store.AppendTimingAuditBatchAsync(list.Id, 0, edits, "Timer", "Enter missing start", TimingRulesTests.At);
        Assert.Equal(2, saved.Count);
        Assert.Equal(saved, (await store.ReadTimingAsync(list.Id)).Audit);
    }

    [Fact]
    public async Task IgnoreAndUndoAreAtomicAndReplayWithLiveCapture()
    {
        using var folder = new Folder();
        var file = folder.PathFor("ignore.ost");
        var decoder = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), decoder);
        var list = await TimingStorageTests.SeedAsync(workspace, file, 1, intermediates: 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true)
            { IntermediateChannels = [2] }, "Synthetic operator");
        var noon = TimeSpan.FromHours(12).Ticks;
        await source.PulseAsync(0, noon);
        await source.PulseAsync(1, noon + 11);
        await source.PulseAsync(2, noon + 22);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count == 3);
        var targets = timing.ReadSnapshot(out var runVersion)!.Observations.Select(x => new TimestampIgnoreTarget(x, null)).ToArray();
        Assert.All(targets, x => Assert.Equal("Unassigned", x.Review.State));
        Task Ignore(string operatorName, string reason) =>
            timing.IgnoreTimestampsAsync(list.Id, runVersion, targets, operatorName, reason);
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(" ", "Stray beams"));
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore("Timer", " "));
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            timing.IgnoreTimestampsAsync(list.Id, runVersion - 1, targets, "Timer", "Stray beams"));
        Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Audit);

        await using (var sql = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_second_test_audit BEFORE INSERT ON TimingAudit
                WHEN NEW.Reason = 'Injected failure' AND EXISTS (SELECT 1 FROM TimingAudit WHERE Reason = NEW.Reason)
                BEGIN SELECT RAISE(ABORT, 'Synthetic batch failure'); END
                """;
            await command.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<SeriesFileException>(() => Ignore("Timer", "Injected failure"));
            Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Audit);
            Assert.Equal(0, timing.Snapshot!.AuditVersion);
            Assert.All(timing.Snapshot.Observations, x => Assert.Equal("Unassigned", x.State));

            var pulse = source.PulseAsync(0, noon + 33).AsTask();
            await Task.WhenAll(pulse, Ignore("Timer", "Stray beams"));
            await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count == 4);
            var ignored = await workspace.ReadTimingAsync(list.Id);
            Assert.Equal(4, ignored.Packets.Count);
            Assert.Equal(3, ignored.Audit.Count);
            Assert.Equal(targets.Select(x => x.Review.Observation.Key), ignored.Audit.Select(x => x.After.ObservationKey));
            Assert.NotNull(ignored.Audit[0].BatchId);
            Assert.All(ignored.Audit, x =>
            {
                Assert.Equal(ignored.Audit[0].BatchId, x.BatchId);
                Assert.Equal("Timer", x.Operator);
                Assert.Equal("Stray beams", x.Reason);
                Assert.True(x.After.Ignored);
            });
            string[] ignoredStates = ["Ignored", "Ignored", "Ignored", "Unassigned"];
            Assert.Equal(ignoredStates, timing.Snapshot.Observations.Select(x => x.State));
            Assert.Equal(JsonSerializer.Serialize(timing.Snapshot),
                JsonSerializer.Serialize(TimingReplay.Restore(ignored, decoder, ignored.Sessions.Select(x => x.Id).ToHashSet())));

            await Assert.ThrowsAsync<SeriesFileException>(() => timing.UndoAsync(ignored.Audit[1].Id, "Timer", "Injected failure"));
            Assert.Equal(ignored.Audit, (await workspace.ReadTimingAsync(list.Id)).Audit);
            Assert.Equal(ignoredStates, timing.Snapshot.Observations.Select(x => x.State));
            command.CommandText = "DROP TRIGGER reject_second_test_audit";
            await command.ExecuteNonQueryAsync();
        }

        var original = await workspace.ReadTimingAsync(list.Id);
        await Task.WhenAll(source.PulseAsync(2, noon + 44).AsTask(),
            timing.UndoAsync(original.Audit[1].Id, "Timer", "Restore selected times"));
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count == 5);
        Assert.True(timing.IsActive);
        Assert.Null(timing.Fault);
        Assert.All(timing.Snapshot.Observations, x => Assert.Equal("Unassigned", x.State));
        await timing.StopAsync();
        var restored = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(6, restored.Audit.Count);
        Assert.Equal(original.Audit, restored.Audit.Take(3));
        Assert.Equal(original.Audit.Select(x => (long?)x.Id), restored.Audit.Skip(3).Select(x => x.ReversesId));
        Assert.Equal(original.Packets.Select(x => Convert.ToHexString(x.Bytes)),
            restored.Packets.Take(4).Select(x => Convert.ToHexString(x.Bytes)));
        var expected = JsonSerializer.Serialize(timing.Snapshot);
        Assert.Equal(expected, JsonSerializer.Serialize(TimingReplay.Restore(restored, decoder)));
        await workspace.OpenAsync(file);
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Equal(expected, JsonSerializer.Serialize(workspace.Timing.Snapshot));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.Timing.UndoAsync(restored.Audit[0].Id, "Timer", "Already reversed"));
        Assert.Equal(restored.Audit, (await workspace.ReadTimingAsync(list.Id)).Audit);
    }

    [Fact]
    public async Task IgnoreRejectsMixedAndStaleSelectionsAndUndoRejectsLaterChangesAfterReopen()
    {
        using var folder = new Folder();
        var file = folder.PathFor("stale.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, file, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        var noon = TimeSpan.FromHours(12).Ticks;
        await source.PulseAsync(0, noon);
        await source.PulseAsync(1, noon + 11);
        await source.PulseAsync(0, noon, explicitBib: 99); // same physical pulse with changed device record
        await source.PulseAsync(0, noon, explicitBib: 99); // repeated changed record
        await source.PulseAsync(8, noon + 22); // unmapped
        await timing.StopAsync();

        var observations = timing.Snapshot!.Observations.ToArray();
        string[] initialStates = ["Unassigned", "Unassigned", "Review", "Duplicate", "Review"];
        Assert.Equal(initialStates, observations.Select(x => x.State));
        Assert.Equal(108, observations[4].Observation.Channel);
        TimestampIgnoreTarget Display(ObservationReview row) => new(row, timing.Snapshot!.Audit.LastOrDefault(x =>
            x.After.ObservationKey == row.Observation.Key)?.Id);
        var start = Display(observations[0]);
        var finish = Display(observations[1]);
        Task Ignore(params TimestampIgnoreTarget[] targets)
        {
            timing.ReadSnapshot(out var version);
            return timing.IgnoreTimestampsAsync(list.Id, version, targets, "Timer", "Stray impulses");
        }
        foreach (var excluded in observations.Skip(2))
        {
            await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(Display(excluded)));
            await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(start, Display(excluded)));
        }
        Assert.Empty((await workspace.ReadTimingAsync(list.Id)).Audit);

        var assign = new TimingDecision(DecisionKind.Assignment, finish.Review.Observation.Key, Bib: 1);
        await timing.CorrectAsync(assign, "Timer", "Identified finish");
        var assigned = Display(timing.Snapshot.Observations[1]);
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(start, assigned));
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(start, finish));
        await timing.CorrectAsync(assign with { Bib = null }, "Timer", "Released finish");
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(start, finish));
        Assert.Equal(2, (await workspace.ReadTimingAsync(list.Id)).Audit.Count);
        finish = Display(timing.Snapshot.Observations[1]);

        await Ignore(start);
        var ignored = Display(timing.Snapshot.Observations[0]);
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(finish, ignored));
        await Assert.ThrowsAsync<DomainValidationException>(() => Ignore(finish, start));
        await timing.UndoAsync(ignored.ObservationAuditId!.Value, "Timer", "Restore start");
        await Ignore(Display(timing.Snapshot.Observations[0]), finish);
        var firstBatch = timing.Snapshot.Audit.TakeLast(2).ToArray();
        var ignoredSnapshot = JsonSerializer.Serialize(timing.Snapshot);
        await workspace.OpenAsync(file);
        timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        Assert.Equal(ignoredSnapshot, JsonSerializer.Serialize(timing.Snapshot));
        await timing.UndoAsync(firstBatch[0].Id, "Timer", "Restore batch after reopening");
        Assert.Equal(firstBatch.Select(x => (long?)x.Id), timing.Snapshot!.Audit.TakeLast(2).Select(x => x.ReversesId));
        Assert.All(timing.Snapshot.Observations.Take(2), x => Assert.Equal("Unassigned", x.State));
        finish = Display(timing.Snapshot.Observations[1]);
        await Ignore(Display(timing.Snapshot.Observations[0]), finish);
        var batch = timing.Snapshot.Audit.TakeLast(2).ToArray();
        await timing.CorrectAsync(assign, "Timer", "Reassign finish");
        await timing.CorrectAsync(assign with { Bib = null, Ignored = true }, "Timer", "Discard finish again");
        await workspace.OpenAsync(file);
        timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var durable = (await workspace.ReadTimingAsync(list.Id)).Audit;
        Assert.Equal(batch[0].BatchId, durable.Single(x => x.Id == batch[1].Id).BatchId);
        await Assert.ThrowsAsync<DomainValidationException>(() => timing.UndoAsync(batch[0].Id, "Timer", "Restore whole batch"));
        Assert.Equal(durable, (await workspace.ReadTimingAsync(list.Id)).Audit);
        Assert.All(timing.Snapshot!.Observations.Take(2), x => Assert.Equal("Ignored", x.State));
    }
}
