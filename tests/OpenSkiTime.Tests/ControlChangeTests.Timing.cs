using System.Globalization;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    [Fact]
    public async Task TimingDevicesRejectSecretFieldsMissingChannelsAndProtectedReplayPaths()
    {
        _allow = true;
        var basis = await Basis("devices.list");
        var saved = _devices;
        async Task<string?> Attempt(string assignments)
        {
            var id = Guid.NewGuid();
            var response = await Send("devices.configure", new { request_id = id, basis, assignments }, id);
            Assert.Same(saved, _devices);
            return response.Error?.Code;
        }
        const string first = """{"role":"Start","source":"Simulator","channel":0}""";
        Assert.Equal(ControlErrors.Invalid, await Attempt("[" + first + """,{"role":"Finish","source":"Simulator","channel":1,"password":"never"}]"""));
        Assert.Equal(ControlErrors.Invalid, await Attempt("[" + first + """,{"role":"Finish","source":"Simulator"}]"""));
        Assert.Equal(ControlErrors.Invalid, await Attempt("[" + first + """,{"role":"Finish","source":"Simulator","channel":1,"channel":2}]"""));
        var path = Path.Combine(_root.FullName, "settings", "replay.txt");
        string[] roles = ["Start", "Finish"];
        var replay = roles.Select((role, i) => new { role, source = "ReplayFile", path, channel = i });
        Assert.Equal(ControlErrors.Blocked, await Attempt(System.Text.Json.JsonSerializer.Serialize(replay)));
    }

    [Fact]
    public async Task TimingLateEntryRefreshesTheRunAndSettingAsidePreservesTrainingEvidence()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "training.ost");
        var saved = await TimingStorageTests.SeedAsync(_workspace, path, 2);
        var list = saved.Id;
        var competition = saved.Plan.Competition.ShortLabel;
        const int run = 1;
        var target = new { competition, run, list };
        _workspace.Session.TimingVisible = true;
        var timing = _workspace.Timing!;
        await timing.SelectRunAsync(list);
        var simulator = new SimulatorTimingSource();
        await timing.StartAsync(simulator, new("Training", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        await timing.HoldAllAsync();
        Task<string> Read() => Basis("timing.state", target);
        await Change("timing.late-entry", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason = "Late arrival", position = 3, bib = 8, surname = "Late", first_name = "Synthetic", year = 2000,
            code = "990001", nation = "FIN", gender = "Female", missing_points = true, jury = "Jury minute 01" });
        Assert.Equal(8, timing.Snapshot!.StartOrder[^1]);
        await simulator.PulseAndSaveAsync(0, TimeSpan.FromHours(11).Ticks, TestContext.Current.CancellationToken);
        var blocked = new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list };
        Assert.Equal(ControlErrors.Blocked, (await Send("timing.set-aside", blocked, blocked.request_id)).Error?.Code);
        await timing.StopAsync();
        _workspace.Session.TimingVisible = false;
        await Change("timing.set-aside", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list });
        await _workspace.OpenAsync(path);
        Assert.Single((await _workspace.ReadTimingAsync(list)).Packets);
        var next = (await _workspace.ReadStartListsAsync(saved.Plan.CompetitionId)).Revisions.MaxBy(x => x.Revision)!;
        Assert.Equal(saved.Revision + 1, next.Revision);
        Assert.Equal(3, next.Plan.Entries.Count);
        Assert.Empty((await _workspace.ReadTimingAsync(next.Id)).Packets);
    }

    [Fact]
    public async Task TimingEetCommitsOnlyThePreviewedCalculationAndKeepsTheReferenceEvidence()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "eet.ost");
        var saved = await TimingStorageTests.SeedAsync(_workspace, path, 3);
        _workspace.Session.TimingVisible = true;
        var timing = _workspace.Timing!;
        await timing.SelectRunAsync(saved.Id);
        var simulator = new SimulatorTimingSource();
        await timing.StartAsync(simulator, new("Training", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        var order = timing.Snapshot!.StartOrder;
        for (var index = 0; index < order.Count; index++)
        {
            var start = TimeSpan.FromHours(11).Ticks + index * 2 * TimeSpan.TicksPerMinute;
            await timing.ExpectAsync(0, order[index]);
            await simulator.PulseAndSaveAsync(0, start, TestContext.Current.CancellationToken);
            if (index == 1) { continue; }
            await timing.ExpectAsync(1, order[index]);
            await simulator.PulseAndSaveAsync(1, start + TimeSpan.TicksPerMinute, TestContext.Current.CancellationToken);
        }
        var competition = saved.Plan.Competition.ShortLabel;
        var list = saved.Id;
        const int run = 1;
        var bib = order[1];
        const string position = "finish", source = "PhotoFinish", reason = "Finish cell missed";
        var references = System.Text.Json.JsonSerializer.Serialize(new Dictionary<int, string>
            { [order[0]] = "11:01:00.0100", [order[2]] = "11:05:00.0100" });
        var preview = new { competition, run, list, bib, position, source, reason, references, time = "11:03:00.0100" };
        var basis = await Basis("timing.eet-preview", preview);
        var change = new { request_id = Guid.NewGuid(), basis, competition, run, list, bib, position, source, reason, references, preview.time };
        var modified = change with { time = "11:03:04.0100" };
        Assert.Equal(ControlErrors.Conflict, (await Send("timing.eet", modified, modified.request_id)).Error?.Code);
        Assert.Single(RaceFlow.OnCourse(timing.Snapshot!));
        await Change("timing.eet", change);
        await timing.StopAsync();
        await _workspace.OpenAsync(path);
        var replay = TimingReplay.Restore(await _workspace.ReadTimingAsync(list), new AlgeDecoderFactory());
        var result = replay.Results.Single(x => x.Bib == bib);
        Assert.Equal(6000L, result.Hundredths);
        Assert.True(result.FinishEet);
        var calculation = Assert.Single(replay.Audit, x => x.After.Timestamp?.Eet is not null).After.Timestamp!.Eet!;
        Assert.Equal(2, calculation.Pairs.Count);
        Assert.True(calculation.IsConsistent());
    }

    [Fact]
    public async Task TimingCorrectionsUseTheReadEvidenceAndReplayTheAcceptedDecisionsAfterReopen()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "corrections.ost");
        var saved = await TimingStorageTests.SeedAsync(_workspace, path, 4);
        var list = saved.Id;
        var competition = saved.Plan.Competition.ShortLabel;
        const int run = 1;
        var target = new { competition, run, list };
        _workspace.Session.TimingVisible = true;
        var timing = _workspace.Timing!;
        await timing.SelectRunAsync(list);
        var simulator = new SimulatorTimingSource();
        await timing.StartAsync(simulator, new("Training", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        await timing.HoldAllAsync();
        var bib = timing.Snapshot!.StartOrder[0];
        var other = timing.Snapshot.StartOrder[1];
        const string reason = "Synthetic jury decision";
        Task<string> Read() => Basis("timing.state", target);
        var stale = new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list, reason, bib, status = "DNS" };
        await simulator.PulseAndSaveAsync(0, TimeSpan.FromHours(11).Ticks, TestContext.Current.CancellationToken);
        Assert.Equal(ControlErrors.Conflict, (await Send("timing.classify", stale, stale.request_id)).Error?.Code);
        Assert.Empty(timing.Snapshot!.Audit);
        await Change("timing.reorder", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            bib, place = "after", other });
        Assert.Equal(other, timing.Snapshot!.StartOrder[0]);
        await Change("timing.classify", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, bib = other, status = "DNS" });
        var dns = timing.Snapshot!.Audit[^1].Id;
        await Change("timing.undo", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, audit = dns.ToString(CultureInfo.InvariantCulture) });
        Assert.Equal(dns, timing.Snapshot!.Audit[^1].ReversesId);
        var key = Assert.Single(timing.Snapshot.Observations).Observation.Key;
        await Change("timing.signal", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, key, bib, action = "assign" });
        Assert.Equal(bib, Assert.Single(RaceFlow.OnCourse(timing.Snapshot!)).Bib);
        await Change("timing.enter", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, bib, position = "finish", source = "Hand", time = "11:01:00.1234567", reference = "Sheet 2" });
        Assert.Equal(6012L, timing.Snapshot!.Results.Single(x => x.Bib == bib).Hundredths);
        await Change("timing.time", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, bib, hundredths = 6014 });
        Assert.Equal(6014L, timing.Snapshot!.Results.Single(x => x.Bib == bib).Hundredths);
        await Change("timing.return", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list, reason, bib });
        Assert.Equal(TimingStatus.Ready, timing.Snapshot!.Results.Single(x => x.Bib == bib).Status);
        await Change("timing.timestamp", new { request_id = Guid.NewGuid(), basis = await Read(), competition, run, list,
            reason, position = "start", time = "11:02:03.4567890" });
        Assert.NotEmpty(await Basis("timing.history", target));
        var decisions = timing.Snapshot!.Audit.ToArray();
        Assert.Contains(decisions, x => x.Reason == reason && x.After.Timestamp?.SourceReference == "Sheet 2");
        await timing.StopAsync();
        await _workspace.OpenAsync(path);
        var data = await _workspace.ReadTimingAsync(list);
        Assert.Single(data.Packets);
        Assert.Equal(decisions.Select(x => x.Id), data.Audit.Select(x => x.Id));
        var replay = TimingReplay.Restore(data, new AlgeDecoderFactory());
        Assert.Equal(TimingStatus.Ready, replay.Results.Single(x => x.Bib == bib).Status);
        Assert.Equal(1, replay.Unresolved);
    }
}
