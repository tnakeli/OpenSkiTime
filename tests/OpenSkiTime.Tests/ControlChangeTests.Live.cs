using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private LiveReview? _panel;
    private readonly List<LiveAction> _actions = [];
    private Func<Task>? _holdPanel;

    private async Task OperateLiveAsync(LiveWork work, CommandContext context, CancellationToken ct)
    {
        if (_holdPanel is not null) { await _holdPanel(); }
        if (work.Instruction is not { } instruction)
        {
            _workspace.Session.Published = work.Competition;
            _panel = new(Guid.NewGuid(), context.Target!.SeriesId, work.Competition, true, false, "UTC",
                new("http://localhost:5045", null, false, null), new("https://example.invalid", null, false, null),
                new("tcp://localhost:6000", null, false, null, "0034"),
                new() { EventContext = "private context", TtsRegion = "private", MusicFolder = Path.Combine(_root.FullName, "private folder") }, false);
            return;
        }
        if (_panel != instruction.Expected) { throw new SeriesConflictException(); }
        _actions.Add(instruction.Action);
        var local = _panel.Local;
        _panel = instruction.Action switch
        {
            LiveAction.Start => _panel with { Local = new(local.Address, local.Address, true, Guid.NewGuid()) },
            LiveAction.Entries => _panel with { Entries = instruction.Entries!.Value },
            LiveAction.Stop => _panel with { Local = local with { Publishing = false } },
            LiveAction.Delete or LiveAction.DeleteAll => _panel with { Local = new(local.Address, null, false, null) },
            LiveAction.Radio => _panel with { Radio = instruction.Radio! },
            _ => _panel
        };
        if (work.Announcement is { } change)
        { await _workspace.ChangeAnnouncementsAsync(work.Competition, change, context, ct); }
        if (work.Commit is not null) { await work.Commit(context, ct); }
    }

    private async Task CheckLiveCommandsAsync()
    {
        const string competition = "Race1";
        async Task Panel(string name) =>
            await Change(name, new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition });
        async Task Channel(string name) =>
            await Change(name, new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition, channel = "Local" });
        async Task Post() => await Change("announcements.post", new { request_id = Guid.NewGuid(),
            basis = await Basis("announcements.list", new { competition }), competition, text = "Next inspection at noon" });

        await Panel("live.open");
        var status = await Send("live.status");
        Assert.DoesNotContain("private", status.Result!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        await Panel("live.entries");
        Assert.True(_panel!.Entries);
        await Panel("live.hide-entries");
        Assert.False(_panel.Entries);
        await Change("live.radio", new { request_id = Guid.NewGuid(), basis = await Basis("live.status"),
            competition, budget = "3.25", local = true, llm = "simulation", llm_model = "simulation",
            tts = "simulation", tts_model = "simulation", music = "remove" });
        Assert.Equal(3.25m, _panel.Radio.BudgetUsd);
        Assert.Equal("private", _panel.Radio.TtsRegion);
        Assert.Empty(_panel.Radio.MusicFolder);
        await Channel("live.start");
        await Channel("live.refresh");
        await Post();
        var active = Assert.Single(await _workspace.ReadAnnouncementsAsync(_panel.Competition));
        var stale = new AnnouncementChange(AnnouncementAction.ClearAll, "Operator", _workspace.Environment.Clock.GetUtcNow())
        { ExpectedActive = [] };
        await Assert.ThrowsAsync<SeriesConflictException>(() => _workspace.ChangeAnnouncementsAsync(_panel.Competition, stale));
        Assert.Equal(active, Assert.Single(await _workspace.ReadAnnouncementsAsync(_panel.Competition)));
        await Change("announcements.clear", new { request_id = Guid.NewGuid(),
            basis = await Basis("announcements.list", new { competition }), competition, announcement = active.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        await Post();
        await Change("announcements.clear-all", new { request_id = Guid.NewGuid(),
            basis = await Basis("announcements.list", new { competition }), competition });
        Assert.Empty(await _workspace.ReadAnnouncementsAsync(_panel.Competition));
        await Channel("live.stop");
        await Channel("live.delete");
        await Channel("live.start");
        await Channel("live.delete-all");
        Assert.Equal(2, _actions.Count(x => x == LiveAction.Start));
        Assert.Equal(4, _actions.Count(x => x == LiveAction.Check));
        _workspace.Session.Published = null;
        _panel = null;
    }

    [Fact]
    public async Task ChangingTheReviewedAddressOrCodexCancelsApprovalAndAnEditDetachesTheOfficialFeed()
    {
        _allow = true;
        var series = _workspace.Session.Series!;
        var race = Assert.Single((await _workspace.SaveCompetitionAsync(null, new CompetitionValues("North", "SL",
            series.Values.StartDate, Discipline.Slalom, RaceType.Fis, 2, 0, "0034"), series.Revision)).Competitions);
        var competition = race.Id;
        await Change("live.open", new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition });
        _panel = _panel! with { PreDraw = false, Fis = _panel!.Fis with { Codex = "9999" } };
        foreach (var channel in new[] { "FIS", "Cloud" })
        {
            var id = Guid.NewGuid();
            var start = new { request_id = id, basis = await Basis("live.status"), competition, channel };
            Assert.Equal(ControlErrors.ApprovalRequired, (await Send("live.start", start, id)).Error?.Code);
            var card = _requests.First!;
            Assert.Contains(channel == "FIS" ? "9999" : "example.invalid", card.Preview, StringComparison.Ordinal);
            Assert.Contains("UTC", card.Preview, StringComparison.Ordinal);
            _panel = channel == "FIS" ? _panel with { Fis = _panel.Fis with { Codex = "0034" } }
                : _panel with { Cloud = _panel.Cloud with { Address = "https://other.invalid" } };
            Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(card.Key, true))!.Error?.Code);
        }
        var local = new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition, channel = "Local" };
        _panel = _panel with { Local = _panel.Local with { Address = "http://localhost:5046" } };
        Assert.Equal(ControlErrors.Conflict, (await Send("live.start", local, local.request_id)).Error?.Code);
        Assert.Null(_requests.First);
        _panel = _panel with { Radio = _panel.Radio with { LocalEnabled = true } };
        local = local with { request_id = Guid.NewGuid(), basis = await Basis("live.status") };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("live.start", local, local.request_id)).Error?.Code);
        Assert.Contains("budget USD", _requests.First!.Preview, StringComparison.Ordinal);
        await _requests.DecideAsync(_requests.First.Key, false);
        Assert.Empty(_actions);
        _panel = _panel with { Cloud = new("https://example.invalid", null, true, Guid.NewGuid()) };
        var radio = new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition, context = "Local youth race" };
        Assert.Equal(ControlErrors.Blocked, (await Send("live.radio", radio, radio.request_id)).Error?.Code);
        _panel = _panel with { Cloud = _panel.Cloud with { Publishing = false } };
        foreach (var models in new[] { (Llm: "unknown", Tts: "neural"), (Llm: "gpt-4.1-mini", Tts: "unknown") })
        {
            var invalid = new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition,
                llm_model = models.Llm, tts_model = models.Tts };
            Assert.Equal(ControlErrors.Invalid, (await Send("live.radio", invalid, invalid.request_id)).Error?.Code);
            Assert.Null(_requests.First);
            Assert.Empty(_actions);
        }
        radio = radio with { request_id = Guid.NewGuid(), basis = await Basis("live.status") };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("live.radio", radio, radio.request_id)).Error?.Code);
        Assert.Contains(radio.context, _requests.First!.Preview, StringComparison.Ordinal);
        Assert.DoesNotContain("private context", _requests.First.Preview, StringComparison.Ordinal);
        await _requests.DecideAsync(_requests.First.Key, false);
        _panel = _panel with { Fis = new("tcp://localhost:6000", "tcp://localhost:6000", true, null, "0034", "0034") };
        var edit = new { request_id = Guid.NewGuid(), basis = await Basis("competitions.show", new { competition }), competition, codex = "0056" };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("competitions.save", edit, edit.request_id)).Error?.Code);
        Assert.Contains("0034", _requests.First!.Preview, StringComparison.Ordinal);
        Assert.Contains("0056", _requests.First.Preview, StringComparison.Ordinal);
        Assert.Null((await _requests.DecideAsync(_requests.First.Key, true))!.Error);
        Assert.Equal(LiveAction.DetachFis, Assert.Single(_actions));
        Assert.Equal("0056", Assert.Single((await _workspace.ReadRaceIndexAsync()).Competitions).Values.FisCode);
    }

    [Fact]
    public async Task PendingTestImportCannotReopenTheFileWhileLiveIsWaitingForThePanel()
    {
        _allow = _advanced = true;
        var series = _workspace.Session.Series!;
        var race = Assert.Single((await _workspace.SaveCompetitionAsync(null, new CompetitionValues("North", "SL",
            series.Values.StartDate, Discipline.Slalom, RaceType.Club, 2, 0), series.Revision)).Competitions);
        var source = SkiAlpProTestEvent.TwoRuns().Write(Path.Combine(_root.FullName, "source"));
        var input = new { path = source, scope = "Run1Times" };
        var import = new { request_id = Guid.NewGuid(), basis = await Basis("skialp.preview", input), input.path, input.scope };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("skialp.import", import, import.request_id)).Error?.Code);
        var card = _requests.First!;
        var generation = _workspace.Session.Generation;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdPanel = () => { entered.TrySetResult(); return resume.Task.WaitAsync(TimeSpan.FromSeconds(15)); };
        var open = new { request_id = Guid.NewGuid(), basis = await Basis("live.status"), competition = race.Id };
        var waiting = Send("live.open", open, open.request_id);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ControlErrors.Blocked, (await _requests.DecideAsync(card.Key, true))!.Error?.Code);
            Assert.Equal(card, _requests.First);
            Assert.Equal(generation, _workspace.Session.Generation);
            Assert.Single((await _workspace.ReadRaceIndexAsync()).Competitions);
        }
        finally { resume.TrySetResult(); }
        Assert.Null((await waiting).Error);
        Assert.Null((await _requests.DecideAsync(card.Key, true))!.Error);
        Assert.Null(_requests.First);
        Assert.True(_workspace.Session.Generation > generation);
        Assert.Equal(2, (await _workspace.ReadRaceIndexAsync()).Competitions.Count);
    }

    [Fact]
    public async Task PanelWaitReleasesAdmissionAndCannotRunTwice()
    {
        _allow = true;
        var series = _workspace.Session.Series!;
        var race = Assert.Single((await _workspace.SaveCompetitionAsync(null, new CompetitionValues("North", "SL",
            series.Values.StartDate, Discipline.Slalom, RaceType.Club, 2, 0), series.Revision)).Competitions);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdPanel = () => { entered.TrySetResult(); return resume.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var id = Guid.NewGuid();
        var open = new { request_id = id, basis = await Basis("live.status"), competition = race.Id };
        var blocked = Send("live.open", open, id);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ControlErrors.Blocked, (await Send("live.open", open, id)).Error?.Code);
            await Change("series.edit", new { request_id = Guid.NewGuid(), series = series.Id, basis = await Basis("series.show"), name = "North" });
        }
        finally { resume.TrySetResult(); }
        Assert.Null((await blocked).Error);
    }
}
