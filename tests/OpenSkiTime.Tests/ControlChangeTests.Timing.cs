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
