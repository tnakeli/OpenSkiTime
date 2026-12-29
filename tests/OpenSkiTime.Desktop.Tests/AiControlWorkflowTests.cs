using System.IO.Pipes;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private static async Task<ControlReply> ControlCall(string local, string name, object? args = null, Guid? requestId = null)
    {
        var target = Assert.Single(InstanceRecord.ReadAll(local));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pipe = new NamedPipeClientStream(".", target.Pipe, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token);
        var wire = new MessageChannel(pipe);
        var json = ControlJson.Default;
        await wire.WriteAsync(new(target.Protocol, target.Instance, ControlProtocol.Build, "mcp", "Synthetic", "1"),
            json.ControlHello, 4096, timeout.Token);
        var welcome = await wire.ReadAsync(json.ControlWelcome, 4096, TimeSpan.FromSeconds(5), timeout.Token);
        Assert.Null(welcome!.Error);
        var id = requestId ?? Guid.NewGuid();
        await wire.WriteAsync(new(id, name, args is null ? null : JsonSerializer.SerializeToElement(args)), json.ControlRequest,
            ControlProtocol.MaxRequestBytes, timeout.Token);
        var answer = await wire.ReadAsync(json.ControlReply, ControlProtocol.MaxReplyBytes, TimeSpan.FromSeconds(5), timeout.Token);
        Assert.Equal(id, answer!.Id);
        return answer;
    }

    [AvaloniaFact]
    public async Task AiControlDrawRefreshesTheDisplayedRunAndCannotDiscardEditedBlocks()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var path = Path.Combine(root, "race.ost");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 1);
            var initial = await other.CreateAsync(path, new("Example", "Test", "Test", date, date, "FIN", "2026/27"));
            var saved = await other.SaveCompetitionAsync(null, new("Club", "SL", date, Discipline.Slalom, RaceType.Club, 2, 0), initial.Revision);
            var competition = saved.Competitions[0].Id;
            await other.SaveDeskRowAsync(null, new("Synthetic", "Athlete", 2005, "990301", "FIN", null, Gender.Female),
                competition, true, null, saved.Revision);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            async Task<ControlReply> Navigate(string view, int run)
            {
                var id = Guid.NewGuid();
                var basis = (await ControlCall(local, "app.status")).Basis;
                return await ControlCall(local, "app.navigate", new { request_id = id, basis, view, competition, run }, id);
            }
            Assert.Null((await Navigate("StartLists", 1)).Error);
            Assert.True(vm.Navigation.IsDrawSection);
            Assert.Null(vm.Draw.DrawRevision);
            async Task<ControlReply> Draw(string command)
            {
                var id = Guid.NewGuid();
                var preview = await ControlCall(local, "startlists.preview", new { competition, run = 1 });
                Assert.Null(preview.Error);
                return await ControlCall(local, command, new { request_id = id, basis = preview.Basis, competition, run = 1 }, id);
            }
            Assert.Null((await Draw("startlists.prepare")).Error);
            await vm.Edits.RefreshSavedDataAsync();
            var drawn = Assert.IsType<StartListRevision>(vm.Draw.DrawRevision);
            Assert.Single(vm.Draw.DrawEntries);
            Assert.Equal(ControlErrors.ApprovalRequired, (await Draw("startlists.redraw")).Error?.Code);
            vm.Control.RefreshApproval();
            Assert.NotNull(vm.Control.Approval);
            vm.Draw.DrawBlocks[0].FirstBib = "44";
            Assert.Equal(ControlErrors.Blocked, (await Draw("startlists.redraw")).Error?.Code);
            Assert.NotNull(workspace.Session.Edits.Blocking(new(EditorKind.StartList, Competition: competition)));
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            Assert.Null(vm.Control.Approval);
            Assert.Equal(drawn.Id, Assert.Single((await workspace.ReadStartListsAsync(competition)).Revisions).Id);
            Assert.Equal("44", vm.Draw.DrawBlocks[0].FirstBib);
            Assert.Equal(ControlErrors.Blocked, (await Navigate("StartLists", 1)).Error?.Code);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(saved.Competitions[0], 1));
            await other.MarkRunStartedAsync(drawn.Id, (await other.ReadAsync()).Revision, "Starter", DateTimeOffset.UtcNow);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Null((await Navigate("RunInput", 2)).Error);
            Assert.Equal(2, vm.Draw.DrawRun);
            Assert.True(vm.Draw.IsResultInputOpen);
            Assert.True(await vm.Window.PrepareWindowCloseAsync());
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlPointsUseTheSavedKeyAndRefreshTheOfflineListWithoutExposingTheArchive()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var calls = 0;
            var bytes = SyntheticFisArchive();
            using var http = new HttpClient(new CalendarUiHandler(request =>
            {
                Interlocked.Increment(ref calls);
                Assert.Equal("api.fis-ski.com", request.RequestUri!.Host);
                Assert.Equal("synthetic-key", Assert.Single(request.Headers.GetValues("X-CSRF-TOKEN")));
                return new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }));
            var cache = new FisLocalStore(local, new CalendarTestCredential());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: cache, informationHttp: http);
            vm.AuditTrail.LoadUiPreferences();
            vm.Competitors.FisApiKeyInput = "unsaved";
            var id = Guid.NewGuid();
            var basis = (await ControlCall(local, "app.status")).Basis;
            Assert.Null((await ControlCall(local, "points.download", new { request_id = id, basis, date = "2026-09-24" }, id)).Error);
            Assert.Null((await ControlCall(local, "requests.wait", new { request_id = id, seconds = 3 }, id)).Error);
            var page = await ControlCall(local, "lookups.show", new { operation = id });
            Assert.Null(page.Error);
            Assert.DoesNotContain("synthetic-key", page.Result!.Value.GetRawText());
            Assert.DoesNotContain("123456", page.Result!.Value.GetRawText());
            Assert.Null(cache.LoadList());
            var save = Guid.NewGuid();
            var result = await ControlCall(local, "points.store", new { request_id = save, basis = page.Basis, operation = id }, save);
            Assert.Null(result.Error);
            Assert.Equal(bytes, cache.LoadList());
            Assert.Contains("1327", vm.Competitors.FisListDisplay);
            vm.Competitors.FisSearchText = "123456";
            Assert.Single(vm.Competitors.FisSearchResults);
            Assert.Null((await ControlCall(local, "points.search", new { search = "123456" })).Error);
            Assert.Equal(1, calls);
            var other = new FisLocalStore(local, new CalendarTestCredential());
            var expected = FisPointsListReader.ArchiveId(bytes);
            await other.SaveListAsync([1, 2, 3]);
            await Assert.ThrowsAsync<SeriesConflictException>(() => cache.SaveCheckedListAsync(bytes, expected));
            Assert.Equal(new byte[] { 1, 2, 3 }, other.LoadList());
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlForerunnersRefreshTheOpenTimingViewAndRespectTheOperatorsDraft()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var (workspace, vm) = await CreateTimingRunAsync(root, uiPreferencesStore: preferences);
            await using var lifetime = workspace;
            using var window = vm;
            vm.AuditTrail.LoadUiPreferences();
            async Task<ControlReply> Add(string letter)
            {
                var race = new { competition = "SL" };
                var basis = (await ControlCall(local, "raceinfo.show", race)).Basis;
                var id = Guid.NewGuid();
                return await ControlCall(local, "raceinfo.forerunner",
                    new { request_id = id, basis, race.competition, run = 1, action = "add", letter }, id);
            }
            Assert.Null((await Add("A")).Error);
            await vm.Edits.RefreshSavedDataAsync();
            vm.Timing.RefreshTiming();
            Assert.Equal("Forerunners: A", vm.Timing.ForerunnerSummary);
            Assert.Equal("A", Assert.Single(vm.Timing.TimingForerunners).Letter);
            Assert.Equal("F · A", vm.Timing.AtStartRows[^1].BibText);
            vm.Timing.ShowForerunnerEditor = true;
            vm.Timing.TimingForerunners[0].FirstName = "Draft";
            Assert.Equal(ControlErrors.Blocked, (await Add("B")).Error?.Code);
            Assert.Equal("Draft", Assert.Single(vm.Timing.TimingForerunners).FirstName);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlCannotLeaveActiveTimingWithACompetitorOnCourse()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var (workspace, vm) = await CreateTimingRunAsync(root, uiPreferencesStore: preferences);
            await using var lifetime = workspace;
            using var window = vm;
            vm.AuditTrail.LoadUiPreferences();
            var timing = workspace.Timing!;
            var listId = timing.ListId!.Value;
            var simulator = new SimulatorTimingSource();
            await timing.StartAsync(simulator, new("Test", "Synthetic", new DateOnly(2026, 9, 27), Simulation: true), "Operator");
            var bib = timing.Snapshot!.StartOrder[0];
            await timing.ExpectAsync(0, bib);
            await simulator.PulseAsync(0, TimeSpan.FromHours(11).Ticks, bib);
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "On course");
            async Task<ControlReply> Navigate()
            {
                var id = Guid.NewGuid();
                var basis = (await ControlCall(local, "app.status")).Basis;
                return await ControlCall(local, "app.navigate", new { request_id = id, basis, view = "Competitors" }, id);
            }
            Assert.Equal(ControlErrors.Blocked, (await Navigate()).Error?.Code);
            var close = new { request_id = Guid.NewGuid(), basis = (await ControlCall(local, "app.status")).Basis, series = workspace.Session.Series!.Id };
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "series.close", close, close.request_id)).Error?.Code);
            Assert.True(vm.Navigation.IsTimingSection);
            Assert.True(timing.IsReceiving);
            Assert.False(vm.Control.HasApproval);
            await timing.ExpectAsync(1, bib);
            await simulator.PulseAsync(1, TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute, bib);
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 0);
            await timing.HoldAllAsync();
            await simulator.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
            await WaitTimingAsync(vm, () => timing.SavedPackets == 3);
            Assert.Null((await Navigate()).Error);
            Assert.True(vm.Navigation.IsCompetitorsSection);
            Assert.False(timing.IsActive);
            var saved = await workspace.ReadTimingAsync(listId);
            Assert.True(Assert.Single(saved.Sessions).CleanStop);
            Assert.Equal(3, saved.Packets.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task SavingANewRaceKeepsTheWindowResponsiveAndPreservesTheDraftOnFailure()
    {
        var root = Directory.CreateTempSubdirectory("ost-race-save-");
        try
        {
            var file = Path.Combine(root.FullName, "race.ost");
            var dialogs = new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".backup" };
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var fail = false;
            Guid NextId()
            {
                if (!fail) { return Guid.NewGuid(); }
                var onUi = Dispatcher.UIThread.CheckAccess();
                entered.TrySetResult(onUi);
                if (!onUi) { release.Wait(TimeSpan.FromSeconds(15)); }
                throw new SeriesFileException("Race save failed.");
            }
            var store = new SqliteSeriesFileStore(environment: RaceEnvironment.System with { NewId = NextId });
            await using var workspace = new SeriesWorkspace(store, new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, dialogs, uiPreferencesStore: new(root.FullName),
                recentSeriesStore: new(root.FullName), backupPreferencesStore: new(root.FullName), fisStore: new(root.FullName));
            vm.Series.Name = "Example";
            vm.Series.Organizer = "Test";
            vm.Series.Location = "Place";
            await vm.Series.CreateSeriesCommand.ExecuteAsync(null);
            Assert.True(vm.Competitions.IsCompetitionEditing, vm.Window.StatusMessage);
            vm.Competitions.CompetitionName = "Test slalom";
            vm.Competitions.CompetitionShortLabel = "SL";
            vm.Competitions.CompetitionFisCode = "1234";
            fail = true;
            var saving = vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            try
            {
                Assert.False(await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(vm.Series.IsSavingCompetition);
                Assert.False(vm.Series.CanChangeWorkspace);
                Assert.False(await vm.Window.PrepareWindowCloseAsync());
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                vm.Competitions.NewCompetitionCommand.Execute(null);
                Assert.Equal("SL", vm.Competitions.CompetitionShortLabel);
                Assert.Empty(vm.Series.Competitions);
                Assert.DoesNotContain("Competition saved", vm.Window.StatusMessage);
            }
            finally
            {
                release.Set();
                await saving;
            }
            Assert.True(vm.Window.IsError);
            Assert.True(vm.Series.CanChangeWorkspace);
            Assert.Empty((await workspace.ReadRaceIndexAsync()).Competitions);
            Assert.Equal("Test slalom", vm.Competitions.CompetitionName);
            fail = false;
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Series.CanChangeWorkspace);
            Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage);
            Assert.Equal("SL", Assert.Single((await workspace.OpenAsync(file)).Competitions).Values.ShortLabel);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task SeriesCreationKeepsTheCaptionAndProgressActiveAndRestoresEditingOnFailure()
    {
        var root = AuditFolder();
        Directory.CreateDirectory(root);
        try
        {
            var cache = new FisLocalStore(root, new ReportSettingsCredential());
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: new(root),
                recentSeriesStore: new(root), backupPreferencesStore: new(root), fisStore: cache);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            var fileButton = window.FindControl<DropDownButton>("FileMenuButton")!;
            var menu = Assert.IsType<MenuFlyout>(fileButton.Flyout);
            menu.ShowAt(fileButton);
            Assert.True(menu.IsOpen);
            vm.Series.Name = "Original";
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var creation = vm.Series.CreateAndShowSeriesAsync(async () =>
            {
                started.SetResult(Dispatcher.UIThread.CheckAccess());
                await release.Task;
                throw new SeriesFileException("Cannot create the test file.");
            });
            try
            {
                Assert.False(await started.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                var caption = window.FindControl<Border>("TitleBar")!;
                var editor = window.FindControl<TextBox>("SeriesStartDateInput")!;
                var progress = window.FindControl<TextBlock>("SeriesCreationProgress")!;
                Assert.True(caption.IsEffectivelyEnabled);
                Assert.True(progress.IsEffectivelyVisible);
                Assert.False(editor.IsEffectivelyEnabled);
                Assert.False(fileButton.IsEffectivelyEnabled);
                Assert.False(menu.IsOpen);
                await vm.Series.NewSeriesCommand.ExecuteAsync(null);
                Assert.Equal("Original", vm.Series.Name);
                release.SetResult();
                await Assert.ThrowsAsync<SeriesFileException>(() => creation);
                Assert.True(editor.IsEffectivelyEnabled);
                Assert.False(progress.IsVisible);
                Assert.NotNull(vm.Competitors.FisList);
                Assert.False(workspace.IsOpen);
            }
            finally
            {
                release.TrySetResult();
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopOpenKeepsEditingDisabledUntilTheCompetitorDeskIsReady(bool recent)
    {
        var root = AuditFolder();
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "first.ost");
            var date = new DateOnly(2026, 12, 1);
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                await seed.CreateAsync(file, new("Example", "Test", "Test", date, date, "FIN", "2026/27"));
            }
            var cache = new FisLocalStore(root, new ReportSettingsCredential());
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = file },
                uiPreferencesStore: new(root), recentSeriesStore: new(root), backupPreferencesStore: new(root), fisStore: cache);
            bool? editableDuringOpen = null;
            vm.Series.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SeriesViewModel.IsOpen)) { editableDuringOpen = vm.Series.CanChangeWorkspace; }
            };
            if (recent) { await vm.Series.OpenRecentSeriesCommand.ExecuteAsync(file); }
            else { await vm.Series.OpenSeriesCommand.ExecuteAsync(null); }
            Assert.False(editableDuringOpen);
            Assert.True(vm.Series.CanChangeWorkspace);
            Assert.NotNull(vm.Competitors.FisList);
            Assert.True(await vm.Window.PrepareWindowCloseAsync());
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlFileCommandsUpdateTheRunningWindowAndCannotDiscardEdits()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "first.ost");
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            async Task<string> Status() => (await ControlCall(local, "app.status")).Basis!;
            async Task<ControlReply> Navigate(string view)
            {
                var id = Guid.NewGuid();
                return await ControlCall(local, "app.navigate", new { request_id = id, basis = await Status(), view }, id);
            }
            var create = Guid.NewGuid();
            var values = new { request_id = create, basis = await Status(), path, name = "First", location = "Place", organizer = "Club",
                nation = "FIN", season = "2026/27", start_date = "2026-12-01", end_date = "2026-12-02" };
            var progress = new List<bool>();
            vm.Series.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SeriesViewModel.IsSavingNewSeries)) { progress.Add(vm.Series.IsSavingNewSeries); }
            };
            var made = await ControlCall(local, "series.create", values, create);
            Assert.Null(made.Error);
            Assert.Equal([true, false], progress);
            Assert.True(vm.Series.CanChangeWorkspace);
            Assert.True(vm.Series.IsOpen);
            Assert.Equal("First", vm.Series.Name);
            Assert.Equal(path, vm.Window.FileLabel);
            Assert.NotEmpty(vm.Competitors.CategoryRules);
            Assert.Null((await Navigate("Competitions")).Error);
            Assert.True(vm.Competitions.IsCompetitionEditing);
            Assert.Empty(vm.Competitions.CompetitionName);
            vm.Competitions.CompetitionRunCount = 1;
            Assert.Equal(ControlErrors.Blocked, (await Navigate("Series")).Error?.Code);
            Assert.Equal(1, vm.Competitions.CompetitionRunCount);
            vm.Competitions.CompetitionRunCount = 2;
            vm.Competitions.CompetitionTdLastName = "Synthetic";
            var unsaved = new { request_id = Guid.NewGuid(), basis = await Status(), series = workspace.Session.Series!.Id };
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "series.close", unsaved, unsaved.request_id)).Error?.Code);
            Assert.Equal("Synthetic", vm.Competitions.CompetitionTdLastName);
            vm.Competitions.CompetitionTdLastName = "";
            Assert.Null((await Navigate("Competitors")).Error);
            Assert.True(vm.Navigation.IsCompetitorsSection);
            vm.Edits.SetDialogOpen(true);
            Assert.Equal(ControlErrors.Blocked, (await Navigate("Settings")).Error?.Code);
            Assert.True(vm.Navigation.IsCompetitorsSection);
            vm.Edits.SetDialogOpen(false);
            Assert.Null((await Navigate("Series")).Error);
            Assert.True(vm.Navigation.IsSeriesSection);
            var series = workspace.Session.Series!.Id;
            var copy = Path.Combine(root, "copy.ost");
            var backup = new { request_id = Guid.NewGuid(), path = copy, basis = await Status(), series };
            Assert.Null((await ControlCall(local, "series.backup", backup, backup.request_id)).Error);
            var bytes = await File.ReadAllBytesAsync(copy);
            var overwrite = backup with { request_id = Guid.NewGuid() };
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "series.backup", overwrite, overwrite.request_id)).Error?.Code);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(copy));
            var close = new { request_id = Guid.NewGuid(), basis = await Status(), series };
            vm.Series.Name = "Unsaved";
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "series.close", close, close.request_id)).Error?.Code);
            Assert.Equal("Unsaved", vm.Series.Name);
            vm.Series.Name = "First";
            vm.Navigation.ActiveSection = WorkspaceSection.Timing;
            Assert.Null((await Navigate("Competitors")).Error);
            Assert.True(vm.Navigation.IsCompetitorsSection);
            vm.Navigation.ActiveSection = WorkspaceSection.Timing;
            var open = new { request_id = Guid.NewGuid(), path = copy, basis = await Status() };
            Assert.Null((await ControlCall(local, "series.open", open, open.request_id)).Error);
            Assert.False(vm.Navigation.IsTimingSection);
            Assert.Equal(copy, workspace.FilePath);
            close = close with { request_id = Guid.NewGuid(), basis = await Status() };
            Assert.Null((await ControlCall(local, "series.close", close, close.request_id)).Error);
            Assert.False(vm.Series.IsOpen);
            Assert.False(workspace.IsOpen);
            var reopen = open with { request_id = Guid.NewGuid(), basis = await Status() };
            Assert.Null((await ControlCall(local, "series.open", reopen, reopen.request_id)).Error);
            Assert.Equal(copy, vm.Window.FileLabel);
            Assert.Equal("First", vm.Series.Name);
            Assert.False(vm.Control.ChangingEventFromClient);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlTestImportReopensTheEventAndCanRecoverTheOriginalReceipt()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var path = Path.Combine(root, "event.ost");
            var date = new DateOnly(2026, 3, 21);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            await workspace.CreateAsync(path, new("Synthetic", "Slope", "Club", date, date, "FIN", "2025/26"));
            using var vm = new DesktopViewModels(workspace,
                new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".backup" },
                uiPreferencesStore: preferences, recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowSeriesCommand.ExecuteAsync(null);
            var generation = workspace.Session.Generation;
            var file = SkiAlpProTestEvent.TwoRuns().Write(Path.Combine(root, "source"));
            var input = new { path = file, scope = "Run1Starters" };
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "skialp.preview", input)).Error?.Code);
            vm.AuditTrail.AdvancedMode = true;
            var read = await ControlCall(local, "skialp.preview", input);
            Assert.Null(read.Error);
            var id = Guid.NewGuid();
            var args = new { request_id = id, basis = read.Basis, input.path, input.scope };
            Assert.Equal(ControlErrors.ApprovalRequired, (await ControlCall(local, "skialp.import", args, id)).Error?.Code);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var editor = window.FindControl<TextBox>("SeriesStartDateInput")!;
                Assert.True(editor.Focus());
                vm.Control.RefreshApproval();
                Assert.True(vm.Control.IsEditingText!());
                PressSettingsControl(window, window.FindControl<Button>("ApproveRequestButton")!);
                await vm.Control.ApproveRequestCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(15));
                var result = await ControlCall(local, "requests.wait", new { request_id = id }, id);
                Assert.Null(result.Error);
                Assert.True(workspace.Session.Generation > generation);
                Assert.Single(vm.Series.Competitions);
                Assert.Equal(6, vm.Competitors.VisibleCompetitors.Count(x => !x.IsPlaceholder));
                Assert.Equal(result.Result!.Value.GetRawText(), (await ControlCall(local, "skialp.import", args, id)).Result!.Value.GetRawText());
                Assert.Single((await workspace.ReadRaceIndexAsync()).Competitions);
            }
            finally
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlPreferencesUseTheDesktopStoresAndNeverReadASettingsDraft()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var backup = new AutomaticBackupPreferencesStore(local);
            var presets = new CategoryRulePresetStore(local);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: backup, categoryRulePresetStore: presets, fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            var path = Path.Combine(root, "race.ost");
            var create = Guid.NewGuid();
            var values = new { request_id = create, basis = (await ControlCall(local, "app.status")).Basis, path,
                name = "First", location = "Place", organizer = "Club", nation = "FIN", season = "2026/27",
                start_date = "2026-12-01", end_date = "2026-12-02" };
            Assert.Null((await ControlCall(local, "series.create", values, create)).Error);
            var store = Guid.NewGuid();
            var set = new { request_id = store, basis = (await ControlCall(local, "categories.preset")).Basis };
            Assert.Equal(ControlErrors.ApprovalRequired, (await ControlCall(local, "categories.store", set, store)).Error?.Code);
            Assert.Null((await vm.Control.Requests!.DecideAsync(vm.Control.Requests.First!.Key, true))!.Error);
            Assert.Equal(vm.Competitors.CategoryRules.Select(x => x.Values), await presets.LoadAsync());
            var saved = backup.Load();
            vm.Window.AutomaticBackupFolder = "unfinished";
            var read = await ControlCall(local, "backups.settings");
            Assert.Equal(saved.Directory, read.Result!.Value.GetProperty("directory").GetString());
            var update = new { request_id = Guid.NewGuid(), basis = read.Basis,
                directory = Directory.CreateDirectory(Path.Combine(root, "safety")).FullName };
            Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "backups.configure", update, update.request_id)).Error?.Code);
            Assert.Equal("unfinished", vm.Window.AutomaticBackupFolder);
            vm.Window.AutomaticBackupFolder = saved.Directory;
            Assert.Equal(ControlErrors.ApprovalRequired, (await ControlCall(local, "backups.configure", update, update.request_id)).Error?.Code);
            Assert.Null((await vm.Control.Requests.DecideAsync(vm.Control.Requests.First!.Key, true))!.Error);
            Assert.Equal(update.directory, vm.Window.AutomaticBackupFolder);
            Assert.Equal(saved with { Directory = update.directory }, backup.Load());
            Assert.Null(await workspace.FindRequestAsync(update.request_id));
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlLocalHistorySeparatesFileAndPreferenceActionsFromThePortableEvent()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "synthetic-private-path.ost");
            var local = Path.Combine(root, "local");
            var ids = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
            var environment = RaceEnvironment.System with
            {
                AccountName = "Test",
                NewRequestId = () => { var id = Guid.NewGuid(); ids.Enqueue(id); return id; }
            };
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), environment: environment);
            var dialogs = new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" };
            using var vm = new DesktopViewModels(workspace, dialogs, uiPreferencesStore: new(local),
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.Series.Name = "Synthetic private event"; vm.Series.Location = "Place"; vm.Series.Organizer = "Club";
            await vm.Series.CreateSeriesCommand.ExecuteAsync(null);
            Assert.True(vm.Series.IsOpen, vm.Window.StatusMessage);
            await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            await vm.Control.ToggleAiChangesCommand.ExecuteAsync(null);
            await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Window.LocalHistorySaved;
            var history = new LocalCommandHistory(local);
            var actions = new List<string>();
            foreach (var id in ids)
            {
                if (await history.FindRequestAsync(id) is not { } entry) { continue; }
                Assert.Equal(RequestEvent.Committed, entry.Last);
                actions.Add(entry.Command);
                var portable = await workspace.FindRequestAsync(id);
                if (entry.Command == "series.create") { Assert.Equal(RequestEvent.Committed, portable!.Last); }
                else { Assert.Null(portable); }
            }
            Assert.Equal(["series.create", "access.readOnly", "access.requireApprovals", "access.off", "series.close", "series.open"], actions);
            var bytes = await File.ReadAllBytesAsync(Path.Combine(local, "local-history.sqlite3"));
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(vm.Series.Name, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Path.GetFileName(path), text, StringComparison.Ordinal);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlBrokenLocalHistoryWarnsAndStillLetsTheOperatorRevokeAccess()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "local-history.sqlite3"));
            var preferences = new UiPreferencesStore(root);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences);
            vm.AuditTrail.LoadUiPreferences();
            await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            await vm.Window.LocalHistorySaved;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Window.LocalHistoryWarning);
            Assert.False(vm.Control.AiControlEnabled);
            Assert.False(preferences.Load().AiControl);
            Assert.Empty(InstanceRecord.ReadAll(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlRaceInformationMergesUnrelatedFieldsAndStopsAutosaveOnAConflict()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "race.ost");
            var local = Path.Combine(root, "local");
            var date = new DateOnly(2026, 10, 3);
            await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await other.CreateAsync(path, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            series = await other.SaveCompetitionAsync(null, new("Test", "SL", date, Discipline.Slalom, RaceType.Fis, 1, 0, "0034"), series.Revision);
            var race = Assert.Single(series.Competitions);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            var editor = Assert.Single(vm.RaceSetup.ResultsRuns);
            editor.Gates = "4x";
            Assert.NotNull(workspace.Session.Edits.Blocking(new(EditorKind.RaceInformation, Competition: race.Id)));
            var blank = RaceInformation.Empty(race.Values);
            var first = blank with { Runs = [blank.Runs.Single() with { Weather = new(Snow: "Hard") }] };
            await other.SaveRaceInformationAsync(race.Id, first, series.Revision, DateTimeOffset.UnixEpoch);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Same(editor, vm.RaceSetup.ResultsRuns.Single());
            Assert.Equal("4x", editor.Gates);
            Assert.Equal("Hard", editor.Snow);
            Assert.False(vm.Edits.HasEditConflict);
            var second = first with { Runs = [first.Runs.Single() with { Gates = 48, StartTime = "10:00" }] };
            var outside = await other.SaveRaceInformationAsync(race.Id, second, (await other.ReadAsync()).Revision, DateTimeOffset.UnixEpoch);
            editor.Gates = "46";
            // Save before any notification. Reading the latest series revision alone used to overwrite 48.
            Assert.False(await vm.RaceSetup.FlushRaceInformationAsync());
            Assert.Equal(outside, (await other.ReadAsync()).Revision);
            Assert.True(vm.Edits.HasEditConflict);
            Assert.Contains("48", vm.Edits.EditConflict, StringComparison.Ordinal);
            Assert.Contains("46", vm.Edits.EditConflict, StringComparison.Ordinal);
            Assert.Equal("10:00", editor.StartTime);
            vm.Edits.ResolveEditCommand.Execute("mine");
            Assert.True(await vm.RaceSetup.FlushRaceInformationAsync(), vm.RaceSetup.RaceInformationStatus);
            var saved = (await other.ReadRaceInformationAsync(race.Id))!.Values.Runs.Single();
            Assert.Equal(46, saved.Gates);
            Assert.Equal("10:00", saved.StartTime);
            Assert.Equal("Hard", saved.Weather!.Snow);
            Assert.Null(workspace.Session.Edits.Blocking(new(EditorKind.RaceInformation, Competition: race.Id)));
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public Task AiControlPreDrawRefusesAChangedLiveDestinationBeforeRefresh() =>
        WithSelectedRaceAsync(async (vm, workspace, local) =>
        {
            var selector = new { competition = vm.Competitions.SelectedCompetition!.Id };
            var read = await ControlCall(local, "competitions.show", selector);
            var edit = new { request_id = Guid.NewGuid(), basis = read.Basis, selector.competition, codex = "0099" };
            Assert.Null((await ControlCall(local, "competitions.save", edit, edit.request_id)).Error);
            Assert.Equal("1234", vm.Competitions.SelectedCompetition.Values.FisCode);
            await vm.Live.OpenCompetitionLiveTimingCommand.ExecuteAsync(null);
            Assert.Contains("changed", vm.Live.LiveTimingError, StringComparison.Ordinal);
            Assert.Null(vm.Live.LiveControlPanelProcessId);
            Assert.Null(workspace.Session.Published);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal("0099", vm.Competitions.SelectedCompetition.Values.FisCode);
            var retry = edit with { request_id = Guid.NewGuid(), basis = (await ControlCall(local, "competitions.show", selector)).Basis,
                codex = "0100" };
            Assert.Null((await ControlCall(local, "competitions.save", retry, retry.request_id)).Error);
        });

    [AvaloniaFact]
    public Task AiControlNewCategoryFollowsRuleCountWithoutOverwritingAnEditedOrder() =>
        WithSelectedRaceAsync(async (vm, workspace, local) =>
        {
            async Task<ControlReply> Add(string label, int year)
            {
                var id = Guid.NewGuid();
                var basis = (await ControlCall(local, "categories.list")).Basis;
                return await ControlCall(local, "categories.save", new { request_id = id, basis, label, min_year = year, max_year = year }, id);
            }
            Assert.Null((await Add("First", 2001)).Error);
            await vm.Edits.RefreshSavedDataAsync();
            vm.Competitors.NewCategoryRuleCommand.Execute(null);
            Assert.Equal("1", vm.Competitors.CategoryOrderText);
            Assert.Null((await Add("Second", 2002)).Error);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal("2", vm.Competitors.CategoryOrderText);
            Assert.DoesNotContain(EditorKind.Categories, workspace.Session.Edits.Kinds);
            Assert.Null((await Add("Third", 2003)).Error);
            vm.Competitors.CategoryOrderText = "0";
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal("0", vm.Competitors.CategoryOrderText);
            Assert.Contains(EditorKind.Categories, workspace.Session.Edits.Kinds);
            Assert.Equal(ControlErrors.Blocked, (await Add("Fourth", 2004)).Error?.Code);
            vm.Competitors.NewCategoryRuleCommand.Execute(null);
            Assert.Equal("3", vm.Competitors.CategoryOrderText);
            Assert.Null((await Add("Fourth", 2004)).Error);
        });

    [AvaloniaFact]
    public Task AiControlSeriesChangesMergeInheritedCalendarFieldsAndKeepRealDrafts() =>
        WithSelectedRaceAsync(async (vm, workspace, local) =>
        {
            Assert.Null(vm.Competitions.SelectedCompetition!.Values.Calendar);
            async Task<ControlReply> Edit(string location)
            {
                var id = Guid.NewGuid();
                var basis = (await ControlCall(local, "series.show")).Basis;
                return await ControlCall(local, "series.edit", new { request_id = id, basis, series = workspace.Session.Series!.Id,
                    location, nation = "NOR", season = "2027/28" }, id);
            }
            Assert.Null((await Edit("North")).Error);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal("North", vm.Competitions.CompetitionLocation);
            Assert.Equal("NOR", vm.Competitions.CompetitionNation);
            Assert.Equal("2028", vm.Competitions.CompetitionSeason);
            Assert.DoesNotContain(EditorKind.Competition, workspace.Session.Edits.Kinds);
            Assert.Null((await Edit("East")).Error);
            vm.Competitions.CompetitionLocation = "My draft";
            await vm.Edits.RefreshSavedDataAsync();
            Assert.True(vm.Edits.HasEditConflict);
            Assert.Equal("My draft", vm.Competitions.CompetitionLocation);
            vm.Edits.ResolveEditCommand.Execute("saved");
            Assert.Equal("East", vm.Competitions.CompetitionLocation);
            Assert.DoesNotContain(EditorKind.Competition, workspace.Session.Edits.Kinds);
        });

    private static async Task WithSelectedRaceAsync(Func<DesktopViewModels, SeriesWorkspace, string, Task> test)
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var path = Path.Combine(root, "race.ost");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 12, 1);
            var series = await workspace.CreateAsync(path, new("Example", "Test", "Test", date, date, "FIN", "2026/27"));
            await workspace.SaveCompetitionAsync(null, new("Race", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Navigation.ShowCompetitionsCommand.Execute(null);
            vm.Competitions.SelectedCompetition = Assert.Single(vm.Series.Competitions);
            try { await test(vm, workspace, local); }
            finally { Assert.True(await vm.Window.PrepareWindowCloseAsync()); }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlDoesNotLendTheRevisionOfAnotherViewToAnOldEditor()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "race.ost");
            var local = Path.Combine(root, "local");
            var date = new DateOnly(2026, 10, 3);
            await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await other.CreateAsync(path, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            series = await other.SaveCompetitionAsync(null, new("Club", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0), series.Revision);
            var race = Assert.Single(series.Competitions);
            var first = await other.SaveDeskRowAsync(null, new("First", "Athlete", 2001, null, "FIN", "Original", Gender.Female),
                null, false, null, series.Revision);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Competitions.SelectedCompetition = vm.Series.Competitions.Single();
            vm.Competitions.CompetitionName = "My race";
            Assert.NotNull(workspace.Session.Edits.Blocking(new(EditorKind.Competition, race.Id, race.Id)));
            var changed = await other.SaveCompetitionAsync(race.Id, race.Values with { Name = "Updated elsewhere" }, first.Revision);
            workspace.Session.AdoptRevision(changed.Revision);
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.Equal("Updated elsewhere", (await other.ReadAsync()).Competitions.Single().Values.Name);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.True(vm.Edits.HasEditConflict);
            vm.Edits.ResolveEditCommand.Execute("saved");
            Assert.Equal("Updated elsewhere", vm.Competitions.CompetitionName);
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var row = vm.Competitors.VisibleCompetitors.Single(x => x.Id == first.Value.Id);
            row.Club = "My club";
            var outside = await other.SaveDeskRowAsync(first.Value.Id, first.Value.Values with { Club = "Other club" },
                null, false, null, changed.Revision);
            workspace.Session.AdoptRevision(outside.Revision);
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.Equal("Other club", (await other.ReadCompetitorDeskAsync()).Competitors.Single().Values.Club);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.True(vm.Edits.HasEditConflict);
            vm.Edits.ResolveEditCommand.Execute("mine");
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            Assert.Equal("My club", (await other.ReadCompetitorDeskAsync()).Competitors.Single().Values.Club);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaTheory]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task AiControlPointsOnlyImportUsesTheExactPreviewWithoutAnApprovalCard(string channel)
    {
        var root = Directory.CreateTempSubdirectory("ost-matched-points-");
        try
        {
            var file = Path.Combine(root.FullName, "race.ost");
            var date = new DateOnly(2026, 10, 3);
            var codes = Enumerable.Range(1001, 20).ToArray();
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
                var entries = "Code\tSurname\n" + string.Join("\n", codes.Select(code => $"{code}\tNORTH"));
                var rows = TsvExchange.Preview(entries, series, await seed.ReadCompetitorDeskAsync());
                await seed.ApplyImportAsync(new(series.Id, series.Revision, rows.SourceHash,
                    rows.Rows.Select(x => new ImportCommitRow(null, x.Values, [])).ToArray()));
            }

            var local = Path.Combine(root.FullName, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = file }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            try
            {
                await using var client = new RaceClient(local, channel);
                await client.InitializeAsync();
                var path = Path.Combine(root.FullName, "points.tsv");
                await File.WriteAllTextAsync(path, "Code\tPoints\n" + string.Join("\n", codes.Select(code => $"{code}\t42.80")));
                var preview = await client.CallAsync("import.preview", new { path });
                Assert.Equal(20, preview.Result!.Value.GetProperty("context").GetProperty("matches").GetInt32());
                await File.AppendAllTextAsync(path, "\n");
                await client.CallAsync("import.apply", new { path, basis = preview.Basis, request_id = Guid.NewGuid() },
                    expectedError: ControlErrors.Conflict);
                preview = await client.CallAsync("import.preview", new { path });
                await client.CallAsync("import.apply", new { path, basis = preview.Basis, request_id = Guid.NewGuid() });
                vm.Control.RefreshApproval();
                Assert.Null(vm.Control.Approval);
                var desk = await workspace.ReadCompetitorDeskAsync();
                Assert.Equal(20, desk.Competitors.Count);
                Assert.All(desk.Competitors, c => Assert.Equal(42.80m, desk.FisPointsOf(c.Id)!.All));
            }
            finally { Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage); }
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task AiControlApprovedPointsImportClearsTheHighlightOnTheVisibleCell()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "race.ost");
            var date = new DateOnly(2026, 10, 3);
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
                await seed.SaveDeskRowAsync(null, new("NORTH", "Example", 2004, "9999901", "FIN", "Test", Gender.Female),
                    null, false, null, series.Revision);
            }

            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = file }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var row = Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder);
            var window = new MainWindow { DataContext = vm, Width = 1500, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var grid = window.FindControl<DataGrid>("CompetitorGrid")!;
                var column = grid.Columns.Single(c => c.SortMemberPath == nameof(CompetitorGridRow.PointsText));
                TextBlock PointsCell()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    return Assert.IsType<TextBlock>(column.GetCellContent(row));
                }
                Assert.DoesNotContain("changed", PointsCell().Classes);
                var path = Path.Combine(root, "points.tsv");
                await File.WriteAllTextAsync(path, "Code\tPoints\tClub\n9999901\t42.80\tNew club");
                var preview = await ControlCall(local, "import.preview", new { path });
                Assert.Null(preview.Error);
                var id = Guid.NewGuid();
                var apply = await ControlCall(local, "import.apply", new { path, basis = preview.Basis, request_id = id }, id);
                Assert.Equal(ControlErrors.ApprovalRequired, apply.Error?.Code);
                vm.Control.RefreshApproval();
                Assert.Equal(id, vm.Control.Approval!.RequestId);
                PressSettingsControl(window, window.FindControl<Button>("ApproveRequestButton")!);
                await vm.Control.ApproveRequestCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Null((await ControlCall(local, "requests.wait", new { request_id = id }, id)).Error);
                await vm.Edits.RefreshSavedDataAsync();

                Assert.False(vm.Competitors.HasDeskChangeLog);
                Assert.Equal(42.80m, (await workspace.ReadCompetitorDeskAsync()).FisPointsOf(row.Id!.Value)!.All);
                Assert.Equal("42.80", PointsCell().Text);
                Assert.DoesNotContain("changed", PointsCell().Classes);
                row.PointsText = "51.35";
                Assert.Contains("changed", PointsCell().Classes);
                row.PointsText = "42.80";
                Assert.DoesNotContain("changed", PointsCell().Classes);
            }
            finally
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlRefreshPreservesSelectionDraftAndOriginalValuesUntilAConflictIsResolved()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "race.ost");
            var local = Path.Combine(root, "local");
            await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 10, 3);
            var initial = await other.CreateAsync(path, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            var first = await other.SaveDeskRowAsync(null, new("First", "Athlete", 2001, null, "FIN", "Original", Gender.Female),
                null, false, null, initial.Revision);
            var second = await other.SaveDeskRowAsync(null, new("Second", "Athlete", 2002, null, "FIN", "Original", Gender.Male),
                null, false, null, first.Revision);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var row = vm.Competitors.VisibleCompetitors.Single(x => x.Id == first.Value.Id);
            vm.Competitors.SelectedCompetitorRow = row;
            row.Club = "My edit";
            row.BirthYearText = "20x";
            Assert.NotNull(workspace.Session.Edits.Blocking(new(EditorKind.Competitor, row.Id)));
            Assert.Null(workspace.Session.Edits.Blocking(new(EditorKind.Competitor, second.Value.Id)));
            var status = (await ControlCall(local, "app.status")).Result!.Value;
            Assert.Equal("change", status.GetProperty("access").GetString());
            Assert.Contains("Competitor", status.GetProperty("openEditors").EnumerateArray().Select(e => e.GetString()));
            Assert.DoesNotContain("My edit", status.GetRawText(), StringComparison.Ordinal);
            async Task<ControlReply> Edit(Guid id, string club)
            {
                var read = await ControlCall(local, "competitors.show", new { id });
                Assert.Null(read.Error);
                var request = Guid.NewGuid();
                return await ControlCall(local, "competitors.save", new { id, club, basis = read.Basis, request_id = request }, request);
            }
            Assert.Equal(ControlErrors.Blocked, (await Edit(first.Value.Id, "Overwrite")).Error?.Code);
            var changed = await Edit(second.Value.Id, "Other club");
            Assert.Null(changed.Error);
            var updated = await other.ReadAsync();
            Assert.Equal(second.Revision + 1, updated.Revision);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Same(row, vm.Competitors.SelectedCompetitorRow);
            Assert.Contains(vm.Competitors.VisibleCompetitors, x => x.Id == second.Value.Id && x.Club == "Other club");
            Assert.Equal("20x", row.BirthYearText);
            Assert.False(vm.Edits.HasEditConflict);
            var elsewhere = await other.SaveDeskRowAsync(first.Value.Id, first.Value.Values with { Club = "Saved club", Nation = "NOR" },
                null, false, null, updated.Revision);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Same(row, vm.Competitors.SelectedCompetitorRow);
            Assert.Equal("My edit", row.Club);
            Assert.Equal("NOR", row.Nation);
            Assert.True(vm.Edits.HasEditConflict);
            Assert.Contains("Saved club", vm.Edits.EditConflict, StringComparison.Ordinal);
            Assert.Contains("My edit", vm.Edits.EditConflict, StringComparison.Ordinal);
            row.BirthYearText = "2003";
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            Assert.Equal(elsewhere.Revision, (await other.ReadAsync()).Revision);
            vm.Edits.ResolveEditCommand.Execute("saved");
            Assert.False(vm.Edits.HasEditConflict);
            Assert.Equal("Saved club", row.Club);
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            var saved = (await other.ReadCompetitorDeskAsync()).Competitors.Single(x => x.Id == first.Value.Id);
            Assert.Equal(elsewhere.Value.Values with { BirthYear = 2003 }, saved.Values);
            var toRemove = second.Value.Id;
            var read = await ControlCall(local, "competitors.show", new { id = toRemove });
            var removal = Guid.NewGuid();
            var request = await ControlCall(local, "competitors.remove",
                new { id = toRemove, basis = read.Basis, request_id = removal }, removal);
            Assert.Equal(ControlErrors.ApprovalRequired, request.Error?.Code);
            vm.Control.RefreshApproval();
            Assert.Equal(removal, vm.Control.Approval!.RequestId);
            Assert.Contains(toRemove.ToString(), vm.Control.Approval.Preview, StringComparison.Ordinal);
            Assert.Equal(2, (await other.ReadCompetitorDeskAsync()).Competitors.Count);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            Assert.Null((await ControlCall(local, "requests.wait", new { request_id = removal }, removal)).Error);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.DoesNotContain(vm.Competitors.VisibleCompetitors, x => x.Id == toRemove);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlApprovalLeavesKeysWithTheEditorAndDisablingChangesLapsesTheRequest()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var preferences = new UiPreferencesStore(root);
            preferences.SaveAiControl(true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 10, 3);
            var series = await workspace.CreateAsync(Path.Combine(root, "race.ost"), new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                recentSeriesStore: new(root), backupPreferencesStore: new(root));
            vm.AuditTrail.LoadUiPreferences();
            Assert.True(vm.Control.AiControlEnabled);
            Assert.Null(vm.Control.Requests);
            await vm.Control.ToggleAiChangesCommand.ExecuteAsync(null);
            Assert.True(preferences.Load().AiChanges);
            Assert.False(preferences.Load().SkipAiApprovals);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var editor = window.FindControl<TextBox>("SeriesStartDateInput")!;
                Assert.True(editor.Focus());
                var navigation = Guid.NewGuid();
                var status = await ControlCall(root, "app.status");
                var show = await ControlCall(root, "app.navigate", new { request_id = navigation, basis = status.Basis, view = "Settings" }, navigation);
                Assert.Equal(ControlErrors.Blocked, show.Error?.Code);
                Assert.True(editor.IsFocused);
                var record = Assert.Single(InstanceRecord.ReadAll(root));
                var hello = new ControlHello(record.Protocol, record.Instance, ControlProtocol.Build, "cli", "Client", "1");
                var id = Guid.NewGuid();
                var reply = await vm.Control.Requests!.SubmitAsync(hello, new(id, "test.edit", System.Text.Json.JsonSerializer.SerializeToElement(new { series.Id })),
                    _ => Task.FromResult(new PreparedChange(new(workspace.Session.Generation, series.Id), RiskClass.Approval,
                        "Test change", "Test preview", "one", new(EditorKind.Competitor, Guid.NewGuid()), (_, _) => throw new InvalidOperationException())));
                Assert.Equal(ControlErrors.ApprovalRequired, reply.Error!.Code);
                vm.Control.RefreshApproval();
                window.UpdateLayout();
                var card = vm.Control.Approval!;
                Assert.True(editor.IsFocused);
                foreach (var name in new[] { "ApproveRequestButton", "RejectRequestButton" })
                {
                    var button = window.FindControl<Button>(name)!;
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.False(button.Focusable);
                    Assert.False(button.IsTabStop);
                    Assert.Same(card, button.CommandParameter);
                }
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(card, vm.Control.Approval);
                Assert.Equal(RequestEvent.ApprovalAsked, (await workspace.FindRequestAsync(id))!.Last);
                await vm.Control.ToggleAiApprovalsCommand.ExecuteAsync(null);
                Assert.True(preferences.Load().SkipAiApprovals);
                Assert.Same(card, vm.Control.Requests.First);
                await vm.Control.ToggleAiChangesCommand.ExecuteAsync(null);
                Assert.Null(vm.Control.Approval);
                Assert.Null(vm.Control.Requests);
                Assert.True(vm.Control.AiControlEnabled);
                Assert.False(preferences.Load().SkipAiApprovals);
                Assert.Equal(RequestEvent.Lapsed, (await workspace.FindRequestAsync(id))!.Last);
            }
            finally
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlDoesNotSaveConsentWhenTheDiscoveryFolderIsBlocked()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(InstanceRecord.Folder(root), "Unavailable");
            var preferences = new UiPreferencesStore(root);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences);
            await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.False(vm.Control.AiControlEnabled);
            Assert.False(preferences.Load().AiControl);
            Assert.Contains("Could not start", vm.Control.AiControlStatus, StringComparison.Ordinal);
            File.Delete(InstanceRecord.Folder(root));
            await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.True(vm.Control.AiControlEnabled);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlCheckBoxesReflectActiveAccessEvenWhenSavingFails()
    {
        var root = AuditFolder();
        try
        {
            var preferences = new UiPreferencesStore(root);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                deviceCatalog: new FakeDeviceCatalog());
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 680, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                await vm.Navigation.ShowSettingsTabAsync(Array.IndexOf(MainWindow.SettingsTabs, "AI control"));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
                var names = settings.FindControl<CheckBox>("ToggleAiPseudonymsButton")!;
                var read = settings.FindControl<CheckBox>("ToggleAiControlButton")!;
                var edit = settings.FindControl<CheckBox>("ToggleAiChangesButton")!;
                var skip = settings.FindControl<CheckBox>("ToggleAiApprovalsButton")!;
                var retry = settings.FindControl<Button>("RetryAiDisableButton")!;
                var details = settings.FindControl<Expander>("AiWindowDetails")!;
                var link = settings.FindControl<HyperlinkButton>("AiSetupLink")!;
                Assert.Equal(new Uri("https://github.com/tnakeli/openskitime-ai"), link.NavigateUri);
                Assert.Equal("Set up OpenSkiTime AI from github.com/tnakeli/openskitime-ai.",
                    settings.FindControl<SelectableTextBlock>("AiSetupPrompt")!.Text);
                Assert.Contains(settings.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.IsEffectivelyVisible && text.Text?.Contains("CLI by default", StringComparison.Ordinal) == true);
                Assert.False(details.IsEffectivelyVisible);
                Assert.False(names.IsChecked);
                Assert.False(read.IsChecked);
                Assert.False(edit.IsEffectivelyVisible);
                Assert.False(skip.IsEffectivelyVisible);
                Assert.False(retry.IsEffectivelyVisible);

                vm.Window.ChangingSeriesFile = true;
                PressSettingsControl(window, names);
                await vm.Control.ToggleAiPseudonymsCommand.ExecutionTask!;
                Assert.False(names.IsChecked);
                vm.Window.ChangingSeriesFile = false;
                PressSettingsControl(window, names);
                await vm.Control.ToggleAiPseudonymsCommand.ExecutionTask!;
                Assert.True(names.IsChecked);
                Assert.True(preferences.Load().AiPseudonyms);
                PressSettingsControl(window, read);
                await vm.Control.ToggleAiControlCommand.ExecutionTask!;
                Assert.True(read.IsChecked);
                Assert.True(details.IsEffectivelyVisible);
                Assert.False(details.IsExpanded);
                Assert.True(edit.IsEffectivelyVisible);
                Assert.False(edit.IsChecked);
                PressSettingsControl(window, edit);
                await vm.Control.ToggleAiChangesCommand.ExecutionTask!;
                Assert.True(edit.IsChecked);
                Assert.True(skip.IsEffectivelyVisible);
                Assert.False(skip.IsChecked);
                PressSettingsControl(window, skip);
                await vm.Control.ToggleAiApprovalsCommand.ExecutionTask!;
                Assert.True(skip.IsChecked);
                Assert.True(preferences.Load().SkipAiApprovals);
                window.UpdateLayout();
                Assert.Equal(Assert.IsType<StackPanel>(details.Parent).Bounds.Width, details.Bounds.Width);
                CaptureSettingsWindow(window, 980, 680, "AI-enabled");
                details.IsExpanded = true;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var id = settings.FindControl<SelectableTextBlock>("AiWindowId")!;
                Assert.True(id.IsEffectivelyVisible);
                Assert.Equal(Assert.Single(InstanceRecord.ReadAll(root)).Instance.ToString(), id.Text);
                PressSettingsControl(window, edit);
                await vm.Control.ToggleAiChangesCommand.ExecutionTask!;
                Assert.False(edit.IsChecked);
                Assert.False(skip.IsChecked);
                Assert.False(skip.IsEffectivelyVisible);

                // A failed save must leave the listener off and offer a retry that cannot enable it.
                using (File.Open(Path.Combine(root, "ui-preferences.json.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    PressSettingsControl(window, read);
                    await vm.Control.ToggleAiControlCommand.ExecutionTask!;
                }
                Assert.False(read.IsChecked);
                Assert.False(details.IsEffectivelyVisible);
                Assert.Empty(InstanceRecord.ReadAll(root));
                Assert.True(preferences.Load().AiControl);
                Assert.False(read.IsEffectivelyEnabled);
                Assert.True(retry.IsEffectivelyVisible);
                PressSettingsControl(window, retry);
                await vm.Control.ToggleAiControlCommand.ExecutionTask!;
                Assert.False(retry.IsEffectivelyVisible);
                Assert.False(preferences.Load().AiControl);
                Assert.True(read.IsEffectivelyEnabled);
                Assert.False(read.IsChecked);
                Assert.True(names.IsChecked);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlRequiresOptInAndDisablingItRemovesTheListenerAndLocalConsent()
    {
        var root = AuditFolder();
        try
        {
            var preferences = new UiPreferencesStore(root);
            preferences.SaveTimingDetails(true);
            var catalog = new FakeDeviceCatalog();
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            DesktopViewModels WindowModel() => new(workspace, new AuditFileDialogs(), recentSeriesStore: new(root),
                timingPreferencesStore: new(root), reportDefaultsStore: new(root), uiPreferencesStore: preferences, deviceCatalog: catalog);
            using (var vm = WindowModel())
            {
                vm.AuditTrail.LoadUiPreferences();
                Assert.False(vm.Control.AiControlEnabled);
                Assert.False(Directory.Exists(InstanceRecord.Folder(root)));
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
                window.Show();
                try
                {
                    vm.Settings.SelectedSettingsTab = Array.IndexOf(MainWindow.SettingsTabs, "AI control");
                    await vm.Navigation.ShowSettingsCommand.ExecuteAsync(null);
                    window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    var button = window.GetVisualDescendants().OfType<CheckBox>().Single(x => x.Name == "ToggleAiControlButton");
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.Same(vm.Control.ToggleAiControlCommand, button.Command);
                    PressSettingsControl(window, button);
                    await vm.Control.ToggleAiControlCommand.ExecutionTask!;
                    Assert.True(button.IsChecked);
                    Assert.True(vm.Control.AiControlEnabled);
                    var record = Assert.Single(InstanceRecord.ReadAll(root));
                    Assert.Contains(record.Instance.ToString(), vm.Control.AiControlInstance, StringComparison.Ordinal);
                    Assert.True(preferences.Load().AiControl);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    async Task<System.Text.Json.JsonElement> Read(string name)
                    {
                        await using var client = new NamedPipeClientStream(".", record.Pipe, PipeDirection.InOut,
                            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                        await client.ConnectAsync(timeout.Token);
                        var wire = new MessageChannel(client);
                        var json = ControlJson.Default;
                        await wire.WriteAsync(new(record.Protocol, record.Instance, ControlProtocol.Build, "cli", "test", "1"),
                            json.ControlHello, 4096, timeout.Token);
                        var welcome = await wire.ReadAsync(json.ControlWelcome, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                        Assert.Null(welcome!.Error);
                        await wire.WriteAsync(new(Guid.NewGuid(), name), json.ControlRequest, 4096, timeout.Token);
                        var reply = await wire.ReadAsync(json.ControlReply, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                        Assert.Null(reply!.Error);
                        return reply.Result!.Value;
                    }
                    var alge = new TimingConnection(TimingSourceType.AlgeResults) { AlgeUsername = "Synthetic account", AlgeDeviceId = "4711" };
                    new TimingPreferencesStore(root).Save(new([new(TimingRole.Start, alge, 0), new(TimingRole.Finish, alge, 1)]));
                    var settings = Path.Combine(root, "timing-roles.json");
                    var before = File.ReadAllBytes(settings);
                    Assert.Equal(record.Instance, (await Read("app.status")).GetProperty("instance").GetGuid());
                    var savedDevices = await Read("devices.list");
                    Assert.Equal("COM3", savedDevices.GetProperty("ports")[0].GetString());
                    catalog.Ports.Clear();
                    Assert.Empty((await Read("devices.list")).GetProperty("ports").EnumerateArray());
                    var devices = savedDevices.GetProperty("devices");
                    Assert.Equal(2, devices.GetArrayLength());
                    Assert.DoesNotContain("Synthetic account", devices.GetRawText(), StringComparison.Ordinal);
                    Assert.DoesNotContain("4711", devices.GetRawText(), StringComparison.Ordinal);
                    Assert.False(devices[0].GetProperty("receiving").GetBoolean());
                    Assert.Equal(before, File.ReadAllBytes(settings));
                }
                finally { window.Close(); }
            }
            Assert.Empty(InstanceRecord.ReadAll(root));
            using var reopened = WindowModel();
            reopened.AuditTrail.LoadUiPreferences();
            Assert.True(reopened.Control.AiControlEnabled);
            await reopened.Control.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.False(reopened.Control.AiControlEnabled);
            Assert.Empty(InstanceRecord.ReadAll(root));
            Assert.False(preferences.Load().AiControl);
            Assert.True(preferences.Load().TimingDetails);
            using var last = WindowModel();
            last.AuditTrail.LoadUiPreferences();
            Assert.False(last.Control.AiControlEnabled);
        }
        finally { Directory.Delete(root, true); }
    }
}
