using System.Security.Cryptography;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Tests.Rehearsal;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private TimingReportStamp? _reportDeviceTime;
    private Func<CancellationToken, Task>? _holdDeviceOpen;
    private bool _skipApprovals;
    private TimingReportDefaults _reportSettings = TimingReportTests.ValidDraft().Defaults;

    [Fact]
    public async Task ReportMissingRequiresRefreshWhenOnlyTheHeaderOrDelegateChanged()
    {
        _allow = true;
        var series = _workspace.Session.Series!;
        var values = new CompetitionValues("Original", "SL", series.Values.StartDate, Discipline.Slalom, RaceType.Fis, 2, 0, "0034")
        { Calendar = new(2027, "Test", "FIN", "NJR", "M", new("Example", "Test", "FIN", "1")) };
        series = await _workspace.SaveCompetitionAsync(null, values, series.Revision);
        var race = new { competition = Assert.Single(series.Competitions).Id };
        async Task Refresh()
        {
            var read = await Send("report.missing", race);
            Assert.True(read.Result!.Value.GetProperty("refresh").GetBoolean());
            await Change("report.refresh", new { request_id = Guid.NewGuid(), race.competition, basis = read.Basis });
            Assert.False((await Send("report.missing", race)).Result!.Value.GetProperty("refresh").GetBoolean());
        }
        await Refresh();
        values = values with { Name = "Renamed" };
        await _workspace.SaveCompetitionAsync(race.competition, values, (await _workspace.ReadAsync()).Revision);
        await Refresh();
        values = values with { Calendar = values.Calendar! with { TechnicalDelegate = new("Changed", "Test", "FIN", "2") } };
        await _workspace.SaveCompetitionAsync(race.competition, values, (await _workspace.ReadAsync()).Revision);
        await Refresh();
    }

    [Fact]
    public async Task PausingChangesWaitsForTheReportDeviceToReleaseItsPort()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "race.ost");
        await File.WriteAllBytesAsync(path, RaceRecording.Read("fis-slalom").EventFile);
        await _workspace.UpgradeAsync(path);
        await _workspace.OpenAsync(path);
        var race = new { competition = "SLW" };
        await Change("report.refresh", new { request_id = Guid.NewGuid(), race.competition, basis = await Basis("report.missing", race) });
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdDeviceOpen = async ct =>
        {
            opened.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { stopping.SetResult(); await release.Task; }
        };
        var read = new { request_id = Guid.NewGuid(), race.competition, run = 1, role = "B", source = "TimyUsb",
            basis = await Basis("report.missing", race) };
        Assert.Null((await Send("report.device", read, read.request_id)).Error);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pause = _requests.PauseAsync();
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => pause.WaitAsync(TimeSpan.FromMilliseconds(250)));
        }
        finally { release.TrySetResult(); }
        await pause.WaitAsync(TimeSpan.FromSeconds(5));
        _requests.Resume();
        Assert.Equal(ControlErrors.Failed, (await Send("report.device", read, read.request_id)).Error?.Code);
    }

    [Fact]
    public async Task ClubReportsCanHaveDraftsButNeverAnXmlApprovalOrUpload()
    {
        _allow = true;
        await Change("competitions.save", new
        {
            request_id = Guid.NewGuid(), basis = await Basis("competitions.list"), name = "Club", label = "SL",
            date = "2026-12-01", discipline = "Slalom", type = "Club", runs = 1
        });
        var race = new { competition = "SL" };
        await Change("report.refresh", new { request_id = Guid.NewGuid(), race.competition, basis = await Basis("report.missing", race) });
        var request = new { request_id = Guid.NewGuid(), race.competition, basis = await Basis("report.missing", race) };
        var answer = await Send("report.send", request, request.request_id);
        Assert.Equal(ControlErrors.Blocked, answer.Error?.Code);
        Assert.Contains("Club", answer.Error!.Message, StringComparison.Ordinal);
        Assert.Null(_requests.First);
        Assert.Empty(_uploads.Sent);
    }

    private async Task CheckReportCommandsAsync()
    {
        const string competition = "SLW";
        var race = new { competition };
        var id = (await _workspace.ReadAsync()).Competitions.Single(x => x.Values.ShortLabel == competition).Id;
        Task<string> Current() => Basis("report.missing", race);
        async Task<SavedTimingReport> Read() => (await _workspace.ReadTimingReportAsync(id))!;
        await Change("report.refresh", new { request_id = Guid.NewGuid(), competition, basis = await Current() });
        var initial = (await Read()).Values;
        var staleSample = initial.Runs[0].First;
        var missing = staleSample.AFinish! with { SourceReference = "unavailable-device-key" };
        var orphaned = ReportTimes.WithAssociations(initial, [new(1, staleSample.Bib!.Value, 1, TimingReportImageRole.B, missing)]);
        await _workspace.SaveTimingReportAsync(orphaned, (await _workspace.ReadAsync()).Revision, "Operator", "Synthetic missing source", TimingRulesTests.At);
        var status = await Send("report.missing", race);
        Assert.True(status.Result!.Value.GetProperty("refresh").GetBoolean());
        foreach (var action in new[] { "report.export", "report.replace" })
        {
            var request = new { request_id = Guid.NewGuid(), competition, basis = status.Basis, revision = 1, path = Path.Combine(_root.FullName, "stale.xml") };
            var denied = await Send(action, request, request.request_id);
            Assert.Equal(ControlErrors.Blocked, denied.Error?.Code);
            Assert.Contains("report.refresh", denied.Error!.Message, StringComparison.Ordinal);
        }
        await Change("report.refresh", new { request_id = Guid.NewGuid(), competition, basis = await Current() });
        Assert.False((await Send("report.missing", race)).Result!.Value.GetProperty("refresh").GetBoolean());
        var catalogue = await Lookup("report.homologations", new { request_id = Guid.NewGuid(), basis = await Basis("app.status") });
        var add = new { request_id = Guid.NewGuid(), basis = await Basis("report.settings"),
            row = "TimerStartA", operation = catalogue.Operation, item = 1 };
        await Change("report.configure", add);
        Assert.Equal(2028, _reportSettings.TimerStartA!.ValidUntilSeason);
        Assert.Equal(TimingRulesTests.At, _reportSettings.TimerStartA.HomologationRetrievedAt);
        var stale = add with { request_id = Guid.NewGuid(), row = "TimerB" };
        Assert.Equal(ControlErrors.Conflict, (await Send("report.configure", stale, stale.request_id)).Error?.Code);
        await Change("report.configure", new { request_id = Guid.NewGuid(), basis = await Basis("report.settings"),
            row = "TimerStartA", field = "Model", value = "Manual" });
        Assert.Null(_reportSettings.TimerStartA.ValidUntilSeason);
        await Change("report.configure", new { request_id = Guid.NewGuid(), basis = await Basis("report.settings"),
            row = "TimerStartA", clear = true });
        Assert.Null(_reportSettings.TimerStartA);
        Assert.DoesNotContain("example.invalid", (await Send("report.settings")).Result!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var first = initial.Runs[0].First;
        await Change("report.edit", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
            run = 1, level = 3, comment = "Synthetic" });
        await Change("report.replacement", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
            run = 1, bib = first.Bib, source = "System B", reason = "Synthetic" });
        Assert.False((await Read()).Values.Runs[0].AllResultsA);
        await Change("report.replacement", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
            run = 1, bib = first.Bib, clear = true });
        Assert.DoesNotContain((await Read()).Values.Runs[0].MissedA, x => x.Bib == first.Bib);
        foreach (var run in initial.Runs)
        {
            foreach (var missed in run.MissedA)
            {
                await Change("report.replacement", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
                    run = run.Run, bib = missed.Bib, source = "Manual", reason = "Synthetic replacement" });
            }
        }

        var image = Path.Combine(_root.FullName, "receipt.png");
        await File.WriteAllTextAsync(image, "C0 " + TimingReportXml.FormatStamp(first.AStart!));
        var input = new { request_id = Guid.NewGuid(), competition, run = 1, role = "B", path = image, basis = await Current() };
        var receipt = await Lookup("report.receipt", input);
        var proposal = receipt.Page.Result!.Value.GetProperty("rows")[0].GetProperty("proposed");
        Assert.Equal("Receipt", proposal.GetProperty("source").GetProperty("method").GetString());
        var apply = new { request_id = Guid.NewGuid(), competition, basis = input.basis, operation = receipt.Operation, items = "1" };
        await File.WriteAllTextAsync(image, "changed");
        Assert.Equal(ControlErrors.Conflict, (await Send("report.apply", apply, apply.request_id)).Error?.Code);
        await File.WriteAllTextAsync(image, "C0 " + TimingReportXml.FormatStamp(first.AStart!));
        await Change("report.apply", apply with { request_id = Guid.NewGuid() });
        var imported = (await Read()).Values.Runs[0].First.BStart!;
        Assert.False(imported.Verified);
        Assert.Equal(ReportTimeMethod.Receipt, imported.Source!.Method);
        Assert.Empty(await _workspace.ReadTimingReportImagesAsync(id));
        var expired = apply with { request_id = Guid.NewGuid(), basis = await Current() };
        Assert.Equal(ControlErrors.Conflict, (await Send("report.apply", expired, expired.request_id)).Error?.Code);
        _reportDeviceTime = first.AStart;
        var connect = new { request_id = Guid.NewGuid(), competition, run = 1, role = "B", source = "TimyUsb", basis = await Current() };
        var device = await Send("report.device", connect, connect.request_id);
        Assert.Null(device.Error);
        _exercised.Add("report.device");
        await Change("report.stop", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), operation = connect.request_id });
        var ready = await Send("requests.wait", new { request_id = connect.request_id, seconds = 5 }, connect.request_id);
        Assert.Null(ready.Error);
        await Change("report.apply", apply with { request_id = Guid.NewGuid(), basis = connect.basis, operation = connect.request_id });
        var observed = (await Read()).Values.Runs[0].First.BStart!;
        Assert.Equal(imported.Ticks, observed.Ticks);
        Assert.False(observed.Verified);
        Assert.Equal(ReportTimeMethod.DeviceRead, observed.Source!.Method);

        var forged = new { request_id = Guid.NewGuid(), competition, basis = await Current(), field = "Sync",
            time = "11:00:00", verified = true, source = "Operator" };
        Assert.Equal(ControlErrors.Invalid, (await Send("report.time", forged, forged.request_id)).Error?.Code);
        foreach (var field in new[] { "Sync", "HandSync", "SyncCheckA", "SyncCheckB" })
        {
            await Change("report.time", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
                field, time = "11:00:00.1234567" });
        }
        foreach (var run in initial.Runs)
        {
            foreach (var sample in new[] { run.First, run.Last }.DistinctBy(x => x.Bib))
            {
                foreach (var field in new[] { "BStart", "BFinish", "HandStart", "HandFinish" })
                {
                    var value = field is "BStart" or "HandStart" ? sample.AStart! : sample.AFinish!;
                    await Change("report.time", new { request_id = Guid.NewGuid(), competition, basis = await Current(),
                        field, run = run.Run, bib = sample.Bib, time = TimingReportXml.FormatStamp(value) });
                }
            }
        }
        var original = await Read();
        Assert.False(original.Values.Reviewed);
        Assert.False(original.Values.CertifyFis);
        Assert.False(original.Values.Sync!.Verified);
        Assert.Equal("11:00:00.1234567", TimingReportXml.FormatStamp(original.Values.Sync));
        Assert.Equal(ReportTimeMethod.Agent, original.Values.Sync.Source!.Method);
        var review = ReportReview.Prepare(original, "1.2.3");
        Assert.Throws<OpenSkiTime.Domain.DomainValidationException>(() => TimingReportXml.Create(original.Values, "1.2.3"));
        _skipApprovals = true;
        var earlier = _uploads.Sent.Count;
        var create = new { request_id = Guid.NewGuid(), competition, basis = await Current() };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("report.create", create, create.request_id)).Error?.Code);
        var card = _requests.First!;
        Assert.Contains("Agent · Sync · 11:00:00.1234567", card.Preview, StringComparison.Ordinal);
        Assert.Contains("Agent · Run 1 bib " + first.Bib + " B start", card.Preview, StringComparison.Ordinal);
        Assert.Contains(review.XmlHash, card.Preview, StringComparison.Ordinal);
        Assert.Contains("certify", card.Preview, StringComparison.Ordinal);
        Assert.Empty(await _workspace.ReadApprovedTimingReportsAsync(id));
        await _requests.DecideAsync(card.Key, false);
        Assert.Equal(original.Revision, (await Read()).Revision);
        Assert.Empty(await _workspace.ReadApprovedTimingReportsAsync(id));

        var pending = create with { request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("report.send", pending, pending.request_id)).Error?.Code);
        card = _requests.First!;
        // No XML field changed, but the operator entered a time that previously came from the agent.
        var edited = original.Values with { Sync = ReportTimes.Typed(original.Values.Sync, _workspace.Session.Operator) };
        await _workspace.SaveTimingReportAsync(edited, (await _workspace.ReadAsync()).Revision, "Operator", "Source changed", TimingRulesTests.At);
        var updated = ReportReview.Prepare(await Read(), "1.2.3");
        Assert.Equal(review.XmlHash, updated.XmlHash);
        Assert.NotEqual(review.DraftHash, updated.DraftHash);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(card.Key, true))!.Error?.Code);
        Assert.Equal(earlier, _uploads.Sent.Count);
        Assert.Empty(await _workspace.ReadApprovedTimingReportsAsync(id));
        await Change("report.create", create with { request_id = Guid.NewGuid(), basis = await Current() });
        var certified = await Read();
        var xml = Assert.Single(await _workspace.ReadApprovedTimingReportsAsync(id));
        Assert.Equal(updated.XmlHash, Convert.ToHexString(SHA256.HashData(xml.Xml)));
        Assert.True(certified.Values.Reviewed && certified.Values.CertifyFis);
        Assert.Equal(certified.Revision, xml.DraftRevision);
        Assert.Equal(ReportTimeMethod.Operator, certified.Values.Sync!.Source!.Method);
        Assert.All(certified.Values.Associations, row =>
        {
            Assert.True(row.Stamp.Verified);
            Assert.Equal(ReportTimeMethod.Agent, row.Stamp.Source!.Method);
            Assert.Equal(xml.ApprovedAt, row.Stamp.Source.ConfirmedAt);
            Assert.Equal(xml.ApprovedBy, row.Stamp.Source.ConfirmedBy);
        });
        var path = Path.Combine(_root.FullName, "report.xml");
        var export = new { request_id = Guid.NewGuid(), competition, basis = await Current(), path, revision = xml.Revision };
        await Change("report.export", export);
        Assert.Equal(xml.Xml, await File.ReadAllBytesAsync(path));
        await File.WriteAllTextAsync(path, "old");
        await Change("report.replace", export with { request_id = Guid.NewGuid() });
        Assert.Equal(xml.Xml, await File.ReadAllBytesAsync(path));
        foreach (var name in new[] { "report.test", "report.send" })
        {
            _exercised.Add(name);
            var request = Guid.NewGuid();
            var basis = await Current();
            object args = name == "report.test" ? new { request_id = request, competition, basis, scenario = "ValidateOnly" }
                : new { request_id = request, competition, basis };
            var before = _uploads.Sent.Count;
            Assert.Equal(ControlErrors.ApprovalRequired, (await Send(name, args, request)).Error?.Code);
            Assert.Equal(before, _uploads.Sent.Count);
            var started = await _requests.DecideAsync(_requests.First!.Key, true);
            Assert.Null(started!.Error);
            var answer = await Send("requests.wait", new { request_id = request, seconds = 5 }, request);
            Assert.Equal("received", answer.Result!.Value.GetProperty("state").GetString());
            Assert.Equal(answer.Result!.Value.GetRawText(), (await Send(name, args, request)).Result!.Value.GetRawText());
            Assert.Equal(before + 1, _uploads.Sent.Count);
            Assert.Equal(name == "report.test", _uploads.Sent[^1].Test);
            Assert.Equal(xml.Xml, _uploads.Sent[^1].Bytes);
            var latest = (await _workspace.ReadApprovedTimingReportsAsync(id))[^1];
            Assert.Equal((await Read()).Revision, latest.DraftRevision);
            Assert.NotEqual(xml.Id, latest.Id);
        }
        // Even with optional approvals off, a second report card cannot commit another certification
        // or dispatch the same test XML while its previous outcome is unknown.
        _uploads.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _uploads.Pause.SetException(new IOException("response lost"));
        var lost = new { request_id = Guid.NewGuid(), competition, basis = await Current(), scenario = "ValidateOnly" };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("report.test", lost, lost.request_id)).Error?.Code);
        Assert.Null((await _requests.DecideAsync(_requests.First!.Key, true))!.Error);
        Assert.Equal(ControlErrors.OutcomeUnknown, (await _requests.WaitAsync(lost.request_id, TimeSpan.FromSeconds(5))).Error?.Code);
        var sent = _uploads.Sent.Count;
        var previous = await Read();
        var retry = lost with { request_id = Guid.NewGuid(), basis = await Current() };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("report.test", retry, retry.request_id)).Error?.Code);
        var refusal = (await _requests.DecideAsync(_requests.First!.Key, true))!.Error;
        Assert.Equal(ControlErrors.Blocked, refusal?.Code);
        Assert.Equal(refusal, (await Send("report.test", retry, retry.request_id)).Error);
        Assert.Equal(previous.Revision, (await Read()).Revision);
        Assert.Equal(previous.Revision, (await _workspace.ReadApprovedTimingReportsAsync(id))[^1].DraftRevision);
        Assert.Equal(sent, _uploads.Sent.Count);
        _uploads.Pause = null;
        _skipApprovals = false;
    }
}
