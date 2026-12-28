using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private static readonly DateOnly s_fissiDate = new(2026, 11, 28);

    private static CompetitionValues FissiRace(string label, string? codex, string gender)
        => new("Synthetic " + label, label, s_fissiDate, Discipline.Slalom, RaceType.Fis, 2, 0, codex, Calendar: new(2027, "Test place", "FIN", "FIS", gender));

    private const string FissiKey = "fissi_synthetic";

    private static FissiTestApi.Site FissiSite()
    {
        var site = new FissiTestApi.Site(FissiKey);
        site.Races["0507", s_fissiDate] = FissiTestApi.Race("0507", "2026-11-28", "Slalom", "Men", new("Testi ESIMERKKI", "100001"), new("Uusi TULOKAS", "100002"));
        site.Races["5489", s_fissiDate] = FissiTestApi.Race("5489", "2026-11-28", "Slalom", "Women", new FissiTestApi.Athlete("Tiina ESIMERKKI", "200001"));
        return site;
    }

    // Two men entered in the men's race: one registered with another birth year, one no longer registered.
    private static async Task<SeriesDetails> CreateFissiSeriesAsync(SeriesWorkspace workspace, string path)
    {
        var series = await workspace.CreateAsync(path, new("Synthetic series", "Test place", "Test club", s_fissiDate, s_fissiDate, "FIN", "2026/27"),
            [FissiRace("SL M", "0507", "M"), FissiRace("SL W", "5489", "W"), FissiRace("SL X", null, "M")]);
        var men = series.Competitions.Single(x => x.Values.ShortLabel == "SL M").Id;
        var saved = await workspace.SaveDeskRowAsync(null, new("ESIMERKKI", "Testi", 2007, "100001", "FIN", "Saved Club", Gender.Male), men, true, null, series.Revision);
        await workspace.SaveDeskRowAsync(null, new("POISTUVA", "Testi", 2008, "100009", "FIN", "Synthetic Club", Gender.Male), men, true, null, saved.Revision);
        return await workspace.ReadAsync();
    }

    private static DesktopViewModels FissiViewModel(SeriesWorkspace workspace, string folder, string path, HttpClient http, string? key = FissiKey, ICredentialStore? store = null)
    {
        store ??= new ReportSettingsCredential();
        if (key is not null) { store.Save(key); }
        return new(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
            fisStore: new FisLocalStore(folder, new ReportSettingsCredential(), fissiCredential: store), recentSeriesStore: new RecentSeriesStore(folder), informationHttp: http);
    }

    private static async Task InFissiFolderAsync(Func<string, string, Task> test)
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-fissi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { await test(folder, Path.Combine(folder, "test.ost")); }
        finally { Directory.Delete(folder, true); }
    }

    private static bool IsEntered(CompetitorDeskDetails desk, string code, Guid competition)
        => desk.Participations.Any(x => x.Participates && x.CompetitionId == competition
            && x.CompetitorId == desk.Competitors.Single(y => y.Values.FederationCode == code).Id);

    [AvaloniaFact]
    public Task RegistrationsAreStagedReviewedAndSaved() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await CreateFissiSeriesAsync(workspace, path);
        var men = series.Competitions.Single(x => x.Values.ShortLabel == "SL M").Id;
        var women = series.Competitions.Single(x => x.Values.ShortLabel == "SL W").Id;
        using var vm = FissiViewModel(workspace, folder, path, http);
        var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 900 };
        window.Show();
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        window.FindControl<Expander>("FissiApiSection")!.IsExpanded = true;
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Assert.True(vm.Competitors.IsFissiApiPanelOpen);
        Assert.False(window.FindControl<DataGrid>("FissiApiRacesGrid")!.IsVisible);
        // The section header has the same text, so the button is found by name.
        var button = window.FindControl<Button>("UpdateFromFissiApiButton")!;
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        button.Command!.Execute(null);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecutionTask!;
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);

        // Every competition has its outcome.
        Assert.Equal(["SL M", "SL W", "SL X"], vm.Competitors.FissiApiRaces.Select(x => x.Race));
        Assert.Equal(("0507", "28.11.2026", "2", "1", "1", "1", "Review and save"), (vm.Competitors.FissiApiRaces[0].Codex, vm.Competitors.FissiApiRaces[0].Date,
            vm.Competitors.FissiApiRaces[0].Registered, vm.Competitors.FissiApiRaces[0].New, vm.Competitors.FissiApiRaces[0].Added, vm.Competitors.FissiApiRaces[0].Removed, vm.Competitors.FissiApiRaces[0].Status));
        Assert.Equal(("—", "—", "—", "No codex"), (vm.Competitors.FissiApiRaces[2].Codex, vm.Competitors.FissiApiRaces[2].Registered, vm.Competitors.FissiApiRaces[2].Added, vm.Competitors.FissiApiRaces[2].Status));
        Assert.True(window.FindControl<DataGrid>("FissiApiRacesGrid")!.IsVisible);

        // Staged only: the file still has the earlier entries.
        var before = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(2, before.Competitors.Count); Assert.True(IsEntered(before, "100009", men));
        Assert.Equal(4, vm.Competitors.VisibleCompetitors.Count(x => !x.IsPlaceholder));
        var changed = vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "100001");
        // The API has no club: the saved one stays.
        Assert.True(changed.IsYearChanged); Assert.False(changed.IsClubChanged);
        Assert.Equal("Women", vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "200001").GenderText);
        // Pending edits are saved or discarded before another update.
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError); Assert.Contains("Save or discard", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(4, vm.Competitors.VisibleCompetitors.Count(x => !x.IsPlaceholder));

        // The operator keeps one removed entry (a late registration at the race office).
        vm.Competitors.RestoreDeskChangeCommand.Execute(vm.Competitors.DeskChangeLog.Single(x => x.Kind == DeskChangeKind.Entry && x.DisplayLabel.Contains("POISTUVA", StringComparison.Ordinal)));
        await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        await workspace.CloseAsync();
        await workspace.OpenAsync(path);
        var saved = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(["100001", "100002", "100009", "200001"], saved.Competitors.Select(x => x.Values.FederationCode!).Order());
        Assert.Equal(new CompetitorValues("ESIMERKKI", "Testi", 2008, "100001", "FIN", "Saved Club", Gender.Male), saved.Competitors.Single(x => x.Values.FederationCode == "100001").Values);
        Assert.True(IsEntered(saved, "100002", men)); Assert.True(IsEntered(saved, "200001", women)); Assert.True(IsEntered(saved, "100009", men));
        window.Close();
    });

    [AvaloniaFact]
    public Task UpdateAfterSaveProposesNothingAndRemovedEntriesAreSaved() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await CreateFissiSeriesAsync(workspace, path);
        using var vm = FissiViewModel(workspace, folder, path, http);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        var desk = await workspace.ReadCompetitorDeskAsync();
        Assert.False(IsEntered(desk, "100009", series.Competitions.Single(x => x.Values.ShortLabel == "SL M").Id));
        Assert.Equal(4, desk.Competitors.Count);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.Empty(vm.Competitors.DeskChangeLog);
        Assert.Contains("Nothing to save", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Equal("Up to date", vm.Competitors.FissiApiRaces[0].Status);
    });

    [AvaloniaFact]
    public Task AFailureOnTheLastRaceStagesNothing() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        site.Races["5489", s_fissiDate] = "{}";
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await CreateFissiSeriesAsync(workspace, path);
        using var vm = FissiViewModel(workspace, folder, path, http);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError); Assert.False(vm.Competitors.IsFissiBusy);
        Assert.Empty(vm.Competitors.DeskChangeLog); Assert.Empty(vm.Competitors.FissiApiRaces);
        site.Intercept = () => throw new HttpRequestException("offline");
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError); Assert.Contains("cannot be reached", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(vm.Competitors.DeskChangeLog);
    });

    [AvaloniaTheory]
    [InlineData("edit")]
    [InlineData("competition")]
    [InlineData("close")]
    [InlineData("section")]
    public Task ChangesDuringTheDownloadStageNothing(string change) => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Intercept = async () => { await release.Task; return null; };
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await CreateFissiSeriesAsync(workspace, path);
        using var vm = FissiViewModel(workspace, folder, path, http);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        var update = vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Competitors.IsFissiBusy);
        if (change == "edit") { vm.Competitors.VisibleCompetitors.First(x => !x.IsPlaceholder).Club = "Typed Club"; }
        else if (change == "competition")
        {
            vm.Competitions.SelectedCompetition = vm.Series.Competitions[0];
            vm.Competitions.CompetitionName = "Renamed";
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        }
        else if (change == "section") { vm.Navigation.ShowCompetitionsCommand.Execute(null); Assert.True(vm.Navigation.IsCompetitionsSection); }
        else { await vm.Series.CloseSeriesCommand.ExecuteAsync(null); }
        release.SetResult();
        await update;
        Assert.False(vm.Competitors.IsFissiBusy);
        Assert.Empty(vm.Competitors.FissiApiRaces);
        Assert.Equal(change == "edit" ? 1 : 0, vm.Competitors.DeskChangeLog.Count);
        if (change != "close") { Assert.True(vm.Window.IsError); }
    });

    // A later run needs the entries and details of Run 1: the update leaves a drawn competition alone.
    [AvaloniaFact]
    public Task ADrawnCompetitionIsNotChangedAndItsSecondRunCanStillBePrepared() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await CreateFissiSeriesAsync(workspace, path);
        var men = series.Competitions.Single(x => x.Values.ShortLabel == "SL M");
        var desk = await workspace.ReadCompetitorDeskAsync();
        var plan = FisStartOrder.FirstRun(men.Id, men.Values, Gender.Male, desk.Competitors.Select((x, i) => new DrawEntrant(x.Id, x.Values, 10 + i)).ToArray(),
            new("1327", s_fissiDate, s_fissiDate), new(), "fissi-draw");
        var lists = await workspace.SaveStartListAsync(new(plan, desk.Revision, "Operator", "Synthetic draw", DateTimeOffset.UnixEpoch));
        using var vm = FissiViewModel(workspace, folder, path, http);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.Equal("Start list saved, not updated", vm.Competitors.FissiApiRaces[0].Status);
        Assert.DoesNotContain(site.Requests, x => x.Contains("codex=0507", StringComparison.Ordinal));
        Assert.Equal(DeskChangeKind.Add, Assert.Single(vm.Competitors.DeskChangeLog).Kind);
        await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        var runOne = Assert.Single(lists.Revisions);
        lists = await workspace.MarkRunStartedAsync(runOne.Id, (await workspace.ReadAsync()).Revision, "Operator", DateTimeOffset.UnixEpoch);
        runOne = Assert.Single(lists.Revisions);
        var second = FisStartOrder.SecondRun(runOne, runOne.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray());
        lists = await workspace.SaveStartListAsync(new(second, lists.SeriesRevision, "Operator", "Synthetic second run", DateTimeOffset.UnixEpoch));
        Assert.Contains(lists.Revisions, x => x.Plan.RunNumber == 2);
    });

    [AvaloniaFact]
    public Task AStartListSavedDuringTheDownloadLocksItsCompetition() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Intercept = async () => { await release.Task; return null; };
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await CreateFissiSeriesAsync(workspace, path);
        var men = series.Competitions.Single(x => x.Values.ShortLabel == "SL M");
        using var vm = FissiViewModel(workspace, folder, path, http);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        var update = vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        using (var requested = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        { while (site.Requests.Count == 0) { await Task.Delay(10, requested.Token); } }
        var desk = await workspace.ReadCompetitorDeskAsync();
        var plan = FisStartOrder.FirstRun(men.Id, men.Values, Gender.Male, desk.Competitors.Select((x, i) => new DrawEntrant(x.Id, x.Values, 10 + i)).ToArray(),
            new("1327", s_fissiDate, s_fissiDate), new(), "fissi-draw");
        await workspace.SaveStartListAsync(new(plan, desk.Revision, "Operator", "Synthetic draw", DateTimeOffset.UnixEpoch));
        release.SetResult();
        await update;
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.Equal("Start list saved, not updated", vm.Competitors.FissiApiRaces[0].Status);
        Assert.Equal(DeskChangeKind.Add, Assert.Single(vm.Competitors.DeskChangeLog).Kind);
        await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.Equal(3, (await workspace.ReadCompetitorDeskAsync()).Competitors.Count);
    });

    [AvaloniaFact]
    public Task TheKeyIsSavedInSettingsAndARejectedKeyStagesNothing() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await CreateFissiSeriesAsync(workspace, path);
        var store = new ReportSettingsCredential();
        using var vm = FissiViewModel(workspace, folder, path, http, key: null, store);
        var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 1000 };
        window.Show();
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        // Without a key nothing is sent.
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError); Assert.Contains("Settings → API keys", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(site.Requests);

        // The key has its own field, last in Settings > API keys, and its own credential.
        vm.Settings.SelectedSettingsTab = 0; vm.Navigation.ShowSettingsCommand.Execute(null);
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        var settings = window.GetVisualDescendants().OfType<SettingsView>().Single();
        Assert.Equal("API keys", ((TabItem)settings.FindControl<TabControl>("SettingsTabs")!.SelectedItem!).Header);
        TextBox Box(string name) => settings.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == name);
        double Y(string name) => Box(name).TranslatePoint(default, window)!.Value.Y;
        Assert.True(Y("FisApiKeyInputBox") < Y("FisMemberTokenInputBox") && Y("FisMemberTokenInputBox") < Y("FissiApiKeyInputBox"));
        Assert.Equal('•', Box("FissiApiKeyInputBox").PasswordChar);
        Box("FissiApiKeyInputBox").Text = " fissi_wrong ";
        Click(window, "Save regs.fissi.fi key");
        Assert.Equal("fissi_wrong", store.Read()); Assert.Equal("Not configured", vm.Competitors.FisApiKeyStatus);
        Assert.Empty(vm.Competitors.FissiApiKeyInput); Assert.Equal("Saved for this Windows user", vm.Competitors.FissiApiKeyStatus);

        // A rejected key stages nothing and is never shown.
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError); Assert.Contains("rejected the API key", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("fissi_wrong", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(vm.Competitors.DeskChangeLog); Assert.Empty(vm.Competitors.FissiApiRaces);
        vm.Competitors.RemoveFissiApiKeyCommand.Execute(null);
        Assert.Null(store.Read()); Assert.Equal("Not configured", vm.Competitors.FissiApiKeyStatus);
        window.Close();
    });

    private static void CaptureFissi(MainWindow window, string file)
    {
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(1366, 1000), new Avalonia.Vector(96, 96));
        bitmap.Render(window); bitmap.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    [AvaloniaFact]
    public Task TheUpdateSectionSharesThePageEdges() => InFissiFolderAsync(async (folder, path) =>
    {
        using var site = FissiSite(); using var http = new HttpClient(site);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await CreateFissiSeriesAsync(workspace, path);
        using var vm = FissiViewModel(workspace, folder, path, http);
        var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 1000 };
        window.Show();
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        vm.Navigation.ShowCompetitorsCommand.Execute(null);
        vm.Competitors.IsFissiApiPanelOpen = true;
        await vm.Competitors.UpdateFromFissiApiCommand.ExecuteAsync(null);
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        var section = window.FindControl<Expander>("FissiApiSection")!;
        var fis = window.GetVisualDescendants().OfType<Expander>().Single(x => Equals(x.Header, "Update from FIS"));
        Assert.Equal(fis.Bounds.X, section.Bounds.X); Assert.Equal(fis.Bounds.Width, section.Bounds.Width);
        Assert.Equal("Update from fissi.fi", section.Header);
        Assert.True(section.Bounds.Y > fis.Bounds.Y);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Expander>(), x => x.Header is string header && header.Contains("deprecated", StringComparison.OrdinalIgnoreCase));
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_M7_VISUAL_DIR");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            section.BringIntoView(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            CaptureFissi(window, Path.Combine(output, "fissi-update.png"));
        }
        window.Close();
    });
}
