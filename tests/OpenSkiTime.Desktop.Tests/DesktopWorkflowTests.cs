using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.IO.Compression;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(OpenSkiTime.Tests.HeadlessAppBuilder))]

namespace OpenSkiTime.Tests;

public sealed class HeadlessAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task ResultsPickerOffersOnlyFisCompetitions()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-m7-picker", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "test.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 9, 28);
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null,
                new("Club Slalom", "SL2", date, Discipline.Slalom, RaceType.Club, 2, 0), series.Revision);
            var club = Assert.Single(series.Competitions);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub
                { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            Assert.Empty(vm.Series.FisCompetitions);
            Assert.Null(vm.Results.ResultsCompetition);
            Assert.Contains("No FIS competition", vm.Results.ResultsState, StringComparison.Ordinal);

            series = await workspace.ReadAsync();
            series = await workspace.SaveCompetitionAsync(null,
                new("FIS Slalom", "FIS", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Series.Competitions.Count);
            Assert.Equal(RaceType.Fis, Assert.Single(vm.Series.FisCompetitions).Values.RaceType);
            Assert.Equal("FIS", vm.Results.ResultsCompetition?.Values.ShortLabel);
            Assert.NotEqual(club.Id, vm.Results.ResultsCompetition?.Id);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 800 };
            window.Show(); Dispatcher.UIThread.RunJobs();
            Assert.Equal("FIS Slalom", window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
            Assert.Equal("FIS", window.FindControl<TextBlock>("ActiveRaceTitleText")!.Text);
            Assert.Equal(path + " — OpenSkiTime " + ProductInfo.Version + " · FIS rules 2026-27", window.Title);
            window.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task CompetitionDrawUsesAllMenAndRejectsMixedEntriesWithoutFiltering()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-draw-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "men.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Test", new(2026, 9, 27), new(2026, 9, 27), "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Men Slalom", "MSL", new(2026, 9, 27), Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            await workspace.SaveDeskRowAsync(null, new("TEST", "Athlete", 2000, "555001", "FIN", "Test", Gender.Male), competition.Id, true, null, series.Revision);
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".backup" }, fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(Gender.Male, Assert.Single(vm.Draw.DrawEntries).Entrant.Athlete.Gender);
            series = await workspace.ReadAsync();
            await workspace.SaveDeskRowAsync(null, new("SECOND", "Athlete", 2000, "555002", "FIN", "Test", Gender.Female), competition.Id, true, null, series.Revision);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Draw.CanPrepareDraw);
            Assert.Contains("nobody has been filtered out", vm.Draw.DrawHelp, StringComparison.Ordinal);
        }
        finally
        {
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "openskitime-draw-ui"));
            if (Path.GetFullPath(root).StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, recursive: true); }
        }
    }

    [AvaloniaFact]
    public async Task DrawWorkspaceSavesAndReopensBothRunsWithoutApproval()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-draw-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club",
                new(2026, 9, 27), new(2026, 9, 27), "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", new(2026, 9, 27), Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 36; i++)
            {
                var saved = await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Synthetic club", Gender.Female),
                    competition.Id, true, null, revision);
                revision = saved.Revision;
            }
            var dialogs = new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".backup" };
            var exchange = new EntryExchangeStub();
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, dialogs, exchange, cache, recentSeriesStore: new RecentSeriesStore(root));
            vm.Series.OpenSeriesCommand.Execute(null);
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 800 };
            window.Show();
            var competitionGrid = window.GetVisualDescendants().OfType<DataGrid>()
                .Single(x => ReferenceEquals(x.ItemsSource, vm.Competitions.CompetitionView));
            Assert.Contains(competitionGrid.Columns, x => Equals(x.Header, "EVENT NAME"));
            CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_M4_VISUAL_DIR"), "competitions-public-name.png");
            // Without an active race the title bar shows only the product name.
            Assert.False(window.FindControl<TextBlock>("ActiveRaceTitleText")!.IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "RACE OFFICE  /  LOCAL WORKSPACE");
            Assert.Equal("Start lists", window.FindControl<Button>("DrawMenuButton")!.Content);
            var drawButton = window.FindControl<Button>("DrawMenuButton")!;
            drawButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.Draw.RefreshDrawMenuCommand.ExecutionTask!;
            Dispatcher.UIThread.RunJobs();
            var menu = Assert.IsType<MenuFlyout>(drawButton.Flyout);
            var raceMenu = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
            Assert.Equal("SL1", raceMenu.Header);
            var runMenu = Assert.IsType<MenuItem>(Assert.Single(raceMenu.Items));
            Assert.Equal("Run 1", runMenu.Header);
            runMenu.Command!.Execute(runMenu.CommandParameter);
            await vm.Draw.OpenDrawRunCommand.ExecutionTask!;
            menu.Hide();
            Assert.True(vm.Navigation.IsDrawSection);
            var heading = window.FindControl<TextBlock>("ActiveRaceTitleText")!;
            Assert.Equal("SL1 / Run 1", heading.Text);
            // The Start lists menu marks the active race and opens it.
            drawButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.Draw.RefreshDrawMenuCommand.ExecutionTask!;
            Dispatcher.UIThread.RunJobs();
            var activeMenu = Assert.IsType<MenuItem>(Assert.Single(Assert.IsType<MenuFlyout>(drawButton.Flyout).Items));
            Assert.Equal("SL1  ·  ACTIVE", activeMenu.Header);
            Assert.True(activeMenu.IsSubMenuOpen);
            CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_M4_VISUAL_DIR"), "active-start-menu.png");
            Assert.IsType<MenuFlyout>(drawButton.Flyout).Hide();
            foreach (var navigation in new[] { vm.Navigation.ShowSeriesCommand, vm.Navigation.ShowCompetitorsCommand, vm.Navigation.ShowSettingsCommand, vm.Navigation.ShowCompetitionsCommand })
            {
                navigation.Execute(null); Dispatcher.UIThread.RunJobs();
                Assert.Equal(competition.Values.Name, window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
                Assert.Contains(competition.Values.ShortLabel, heading.Text, StringComparison.Ordinal);
            }
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(vm.Navigation.ActiveRaceDestination);
            Assert.True(vm.Navigation.IsDrawSection);
            Assert.Equal(vm.Window.FileLabel + " — OpenSkiTime " + ProductInfo.Version + " · FIS rules 2026-27", vm.Window.WindowTitle);
            Assert.Equal(competition.Values.Name, window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
            Assert.Equal("Waiting for draw", vm.Draw.DrawState);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<ComboBox>(), x => x.Name is "DrawRunPicker" or "DrawCompetitionPicker");
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.Equal(1, vm.Draw.DrawRun);
            Assert.False(window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "DrawReversePicker").IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Approve list"));
            Click(window, "Draw");
            await vm.Draw.PrepareDrawCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(36, vm.Draw.DrawEntries.Count);
            Assert.True(vm.Draw.CanExportDraw);
            Assert.All(vm.Draw.DrawStartListRows, row => Assert.Empty(row.RunOneTime));
            Assert.False(window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "DrawStartListGrid")
                .Columns.Single(x => Equals(x.Header, "RUN 1 TIME")).IsVisible);
            var first = vm.Draw.DrawRevision!;
            var output = Environment.GetEnvironmentVariable("OPENSKITIME_M4_VISUAL_DIR");
            CaptureDraw(window, output, "run1.png");
            var current = await workspace.ReadAsync();
            var renamed = await workspace.SaveCompetitionAsync(competition.Id, competition.Values with { Name = "Corrected Slalom", ShortLabel = "SL NEW" }, current.Revision);
            competition = renamed.Competitions[0];
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.Equal(first.Plan.Entries, vm.Draw.DrawEntries);
            await vm.Draw.RefreshDrawMenuCommand.ExecuteAsync(null);
            Assert.Equal([1], Assert.Single(vm.Draw.DrawMenu).Runs);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Mark run started"));
            await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", DateTimeOffset.UtcNow);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Draw.DrawRunStarted);
            Assert.False(vm.Draw.CanPrepareDraw);
            await vm.Draw.RefreshDrawMenuCommand.ExecuteAsync(null);
            Assert.Equal([1, 2], Assert.Single(vm.Draw.DrawMenu).Runs);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            await WaitForDrawAsync(vm);
            Assert.True(vm.Draw.HasDrawSource);
            Assert.Equal(36, vm.Draw.DrawResults.Count);
            exchange.ClipboardText = "Bib\tTime\tStatus\n" + string.Join('\n', first.Plan.Entries.Select((x, i) => $"{x.Bib}\t{60 + i}.00\tFinished"));
            Click(window, "Paste results (Bib / Time / Status)");
            await vm.Draw.PasteDrawResultsCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Draw.HasUnsavedRunInput);
            vm.Navigation.ShowCompetitorsCommand.Execute(null);
            Assert.True(vm.Navigation.IsDrawSection);
            vm.Draw.DrawRun = 1;
            Assert.Equal(2, vm.Draw.DrawRun);
            window.UpdateLayout();
            var reverse = window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "DrawReversePicker");
            Assert.True(reverse.IsEffectivelyVisible);
            reverse.SelectedItem = 15;
            Assert.Equal(15, vm.Draw.DrawReverseCount);
            Click(window, "Create start list");
            await vm.Draw.PrepareDrawCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.False(vm.Draw.HasUnsavedRunInput);
            Assert.Equal(15, vm.Draw.DrawEntries[0].Bib);
            Assert.Equal(30, first.Plan.Options.ReverseCount);
            Assert.Equal(15, vm.Draw.DrawRevision!.Plan.Options.ReverseCount);
            Assert.All(vm.Draw.DrawStartListRows, row => Assert.Equal(
                RunResultInput.FormatTime(vm.Draw.DrawRevision.Plan.SourceResults.Single(x => x.CompetitorId == row.Entry.Entrant.CompetitorId).Hundredths),
                row.RunOneTime));
            Assert.True(window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "DrawStartListGrid")
                .Columns.Single(x => Equals(x.Header, "RUN 1 TIME")).IsVisible);
            // A pending reversal change must be applied or discarded before the start order is edited; nothing is lost.
            var runTwo = vm.Draw.DrawRevision!;
            vm.Draw.DrawReverseCount = 30;
            Assert.True(vm.Draw.HasUnsavedRunInput);
            vm.Draw.SelectedDrawRow = vm.Draw.DrawStartListRows[0]; vm.Draw.DrawMoveToPosition = "2"; vm.Draw.DrawMoveReason = "Synthetic penalty"; vm.Draw.DrawMoveJuryReference = "J-1"; vm.Draw.DrawMoveOperator = "Jury secretary";
            await vm.Draw.MoveDrawEntryCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.True(vm.Draw.HasUnsavedRunInput);
            Assert.Equal(30, vm.Draw.DrawReverseCount);
            Assert.Equal(runTwo.Id, vm.Draw.DrawRevision!.Id);
            var confirmDiscard = dialogs.ConfirmDiscardResult;
            dialogs.ConfirmDiscardResult = true;
            await vm.Draw.DiscardRunInputCommand.ExecuteAsync(null);
            dialogs.ConfirmDiscardResult = confirmDiscard;
            Assert.False(vm.Draw.HasUnsavedRunInput);
            Assert.Equal(15, vm.Draw.DrawReverseCount);
            vm.Draw.IsResultInputOpen = true;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(competition, vm.Draw.DrawCompetition);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == vm.Draw.DrawContext);
            Assert.Equal("Corrected Slalom", window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
            Assert.Contains("SL NEW", vm.Navigation.ActiveRaceLabel, StringComparison.Ordinal);
            Assert.DoesNotContain("Corrected Slalom", vm.Draw.DrawContext, StringComparison.Ordinal);
            Assert.Equal(vm.Window.FileLabel + " — OpenSkiTime " + ProductInfo.Version + " · FIS rules 2026-27", vm.Window.WindowTitle);
            // Start lists are printed from PDF Factory; the draw view has no separate TSV or HTML export.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => x.Content is "Export TSV" or "Print view…");
            vm.Draw.ShowDrawListCommand.Execute(null);
            window.UpdateLayout();
            CaptureDraw(window, output, "run2.png");
            window.Width = 980; window.Height = 680;
            CaptureDraw(window, output, "run2-compact.png");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                await workspace.BackupAsync(Path.Combine(output, "Synthetic-M4-" + Guid.NewGuid().ToString("N") + ".ost"));
                await File.WriteAllTextAsync(Path.Combine(output, "start-list.html"), StartListExchange.ToPrintHtml(vm.Draw.DrawRevision!));
            }
            await workspace.OpenAsync(file);
            Assert.Equal(2, (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Count);
            await vm.Draw.RefreshDrawMenuCommand.ExecuteAsync(null);
            Assert.Equal([1, 2], Assert.Single(vm.Draw.DrawMenu).Runs);
            window.Close();
        }
        finally
        {
            var full = Path.GetFullPath(root);
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "openskitime-draw-ui"));
            if (full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(full, recursive: true); }
        }
    }

    private static async Task WaitForDrawAsync(DesktopViewModels vm)
    {
        for (var i = 0; vm.Draw.IsDrawBusy && i < 200; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Assert.False(vm.Draw.IsDrawBusy);
    }

    private static void CaptureDraw(Window window, string? directory, string name, int? captureHeight = null)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout(); // Apply queued DataGrid scrolling before the headless screenshot.
        if (string.IsNullOrEmpty(directory)) { return; }
        Directory.CreateDirectory(directory);
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)window.Width, captureHeight ?? (int)window.Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(directory, name), PngBitmapEncoderOptions.Default);
    }

    [Fact]
    public void RecentSeriesStoreKeepsTenExistingFilesInOpenOrder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-recent-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new RecentSeriesStore(folder);
            var files = Enumerable.Range(0, 12).Select(index => Path.Combine(folder, $"series-{index}.ost")).ToArray();
            foreach (var file in files)
            {
                File.WriteAllText(file, string.Empty);
                store.Record(file);
            }
            Assert.Equal(files.Reverse().Take(10), new RecentSeriesStore(folder).Load());
            store.Record(files[5]);
            Assert.Equal(files[5], store.Load()[0]);
            Assert.Equal(10, store.Load().Count);
            File.Delete(files[5]);
            Assert.DoesNotContain(files[5], store.Load());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task CategoryRulePresetCanBeSavedAndLoadedLocally()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-rules-ui", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CategoryRulePresetStore(folder);
            var rules = new[] { new CategoryRuleValues("Women U16", 2010, 2011, Gender.Female, 1) };
            await store.SaveAsync(rules);
            Assert.Equal(rules, await store.LoadAsync());
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }
    }

    [Fact]
    public async Task LoadingSavedRulesReplacesSeriesRulesAndUpdatesCompetitorCategories()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-rules-workflow", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "series.ost");
            var preset = new CategoryRulePresetStore(folder);
            await preset.SaveAsync([new CategoryRuleValues("Women 2002", 2002, 2002, Gender.Female, 0)]);
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new SeriesValues("Race", "Levi", "Club",
                    new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 25), "FIN", "2026/27"));
                var old = await seed.SaveCategoryRuleAsync(null,
                    new CategoryRuleValues("Old", 2002, 2002, null, 0), series.Revision);
                await seed.SaveDeskRowAsync(null, new CompetitorValues("NORD", "Ada", 2002,
                    "123456", "FIN", "Club", Gender.Female), null, false, null, old.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var vm = new DesktopViewModels(workspace, new FileDialogsStub
            {
                NewPath = file, OpenPath = file, BackupPath = file + ".bak"
            },
                categoryRulePresetStore: preset, recentSeriesStore: new RecentSeriesStore(folder));
            vm.Series.OpenSeriesCommand.Execute(null);
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            vm.Competitors.LoadCategoryRulesPresetCommand.Execute(null);
            await vm.Competitors.LoadCategoryRulesPresetCommand.ExecutionTask!;
            Assert.Equal("Women 2002", Assert.Single(vm.Competitors.CategoryRules).Values.Label);
            Assert.Equal("Women 2002", Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder).Category);
            vm.Competitors.UpdateCategoriesCommand.Execute(null);
            Assert.Contains("1 competitor", vm.Window.StatusMessage);
            vm.Competitors.SaveCategoryRulesPresetCommand.Execute(null);
            await vm.Competitors.SaveCategoryRulesPresetCommand.ExecutionTask!;
            Assert.Equal("Women 2002", Assert.Single(await preset.LoadAsync()).Label);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task FisDownloaderUsesEffectiveDateAndCredentialHeader()
    {
        var handler = new FisHttpHandler();
        using var client = new HttpClient(handler);
        var bytes = await new FisPointsDownloader(client).DownloadAsync(new DateOnly(2026, 9, 27), "synthetic-key");
        Assert.Equal([1, 2, 3], bytes);
        Assert.Equal("https://api.fis-ski.com/data-feeds/fis-points-lists/normal/AL/download?effectiveDate=2026-09-27",
            handler.RequestUri);
        Assert.Equal("synthetic-key", handler.Token);
    }

    [Fact]
    public async Task CodeOnlyCompetitorCanBeFilledFromCachedFisList()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-code", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "series.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new SeriesValues("Race", "Levi", "Club",
                    new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 25), "FIN", "2026/27"));
                await seed.SaveDeskRowAsync(null, new CompetitorValues("", "", null,
                    "123456", null, null, null), null, false, null, series.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var vm = new DesktopViewModels(workspace, new FileDialogsStub
            {
                NewPath = file, OpenPath = file, BackupPath = file + ".bak"
            }, fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            vm.Series.OpenSeriesCommand.Execute(null);
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            vm.Competitors.StageFisUpdatesCommand.Execute(null);
            Assert.Equal("NORD", Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder).Surname);
            Assert.Contains(vm.Competitors.DeskChangeLog, x => x.Field == nameof(CompetitorGridRow.Surname));
            vm.Competitors.CommitDeskChangesCommand.Execute(null);
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.Equal("NORD", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors).Values.Surname);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UpdateFromFisListNeverPassesTypedPointsToAnotherAthlete()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-owner", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "series.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new SeriesValues("Race", "Levi", "Club",
                    new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 25), "FIN", "2026/27"));
                await seed.SaveDeskRowAsync(null, new CompetitorValues("NORD", "Ada", 2002,
                    "123456", "FIN", "North Club", Gender.Female), null, false, null, series.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".bak" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            vm.Series.OpenSeriesCommand.Execute(null);
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            var row = Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder);
            row.PointsText = "50.00";
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            row = Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder);
            // Another athlete's Code, then only the points change undone: the saved points of 123456 are back on the row.
            row.FederationCode = "654321";
            vm.Competitors.RestoreDeskChangeCommand.Execute(vm.Competitors.DeskChangeLog.Single(x => x.Field == nameof(CompetitorGridRow.FisPoints)));
            Assert.Equal("50.00", row.PointsText);

            vm.Competitors.StageFisUpdatesCommand.Execute(null);
            Assert.Equal(("WEST", "", 24.68m), (row.Surname, row.PointsText, row.FisGs));
            await vm.Competitors.CommitDeskChangesCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var desk = await workspace.ReadCompetitorDeskAsync();
            var saved = Assert.Single(desk.Competitors);
            Assert.Equal("654321", saved.Values.FederationCode);
            Assert.Null(desk.FisPointsOf(saved.Id)?.All);
            Assert.Equal(24.68m, desk.FisPointsOf(saved.Id)?.Gs);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UnsavedRowsAreFilledFromTheFisListAndANameNoteDoesNotBlockSave()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-unsaved", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "series.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new SeriesValues("Race", "Levi", "Club",
                    new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 25), "FIN", "2026/27"));
                await seed.SaveDeskRowAsync(null, new CompetitorValues("NORD", "Ada", 2002,
                    "123456", "FIN", "Old Club", Gender.Female), null, false, null, series.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var exchange = new EntryExchangeStub();
            var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".bak" },
                entryExchange: exchange, fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            vm.Series.OpenSeriesCommand.Execute(null);
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            // A saved competitor with an unsaved edit, and new competitors whose names in capitals cannot be split.
            var nord = Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder);
            nord.BirthYearText = "20";
            exchange.ClipboardText = "Name\tCode\nWEST ELI\t654321\nKOLMAS TESTI\t\n";
            vm.Competitors.PasteFromExcelCommand.Execute(null);
            await vm.Competitors.PasteFromExcelCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var west = vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "654321");
            var other = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "TESTI");
            Assert.Equal(("ELI", "WEST"), (west.Surname, west.FirstName));
            Assert.All(new[] { west, other }, x => { Assert.True(x.HasReviewText); Assert.False(x.NeedsApproval); });
            // A typed Points value stays, also when the update normalizes the Code (here a trailing space).
            west.FederationCode = "654321 ";
            west.PointsText = "5.00";

            vm.Competitors.StageFisUpdatesCommand.Execute(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(("654321", "5.00"), (west.FederationCode, west.PointsText));
            // The unsaved rows take the list's values; the note about the name split no longer applies.
            Assert.Equal(("WEST", "Eli", "West Club", 24.68m), (west.Surname, west.FirstName, west.Club, west.FisGs));
            Assert.False(west.HasReviewText);
            Assert.Equal(("2002", "North Club", 12.34m), (nord.BirthYearText, nord.Club, nord.FisSl));
            Assert.True(other.HasReviewText);

            vm.Competitors.CommitDeskChangesCommand.Execute(null);
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var desk = await workspace.ReadCompetitorDeskAsync();
            Assert.Equal(3, desk.Competitors.Count);
            var savedWest = desk.Competitors.Single(x => x.Values.FederationCode == "654321");
            Assert.Equal(("WEST", "Eli"), (savedWest.Values.Surname, savedWest.Values.FirstName));
            Assert.Equal(24.68m, desk.FisPointsOf(savedWest.Id)?.Gs);
            Assert.Equal(5.00m, desk.FisPointsOf(savedWest.Id)?.All);
            Assert.Contains(desk.Competitors, x => x.Values.Surname == "TESTI" && x.Values.FirstName == "KOLMAS");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task CachedFisListStagesUpdatesAndNewAthletesOnlyUntilCommit()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "series.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new SeriesValues("Race", "Levi", "Club",
                    new DateOnly(2026, 9, 25), new DateOnly(2026, 9, 25), "FIN", "2026/27"));
                var race = await seed.SaveCompetitionAsync(null, new CompetitionValues("Slalom", "SL",
                    new DateOnly(2026, 9, 26), Discipline.Slalom, RaceType.Club, 2, 0), series.Revision);
                await seed.SaveDeskRowAsync(null, new CompetitorValues("NORD", "Ada", 2002,
                    "123456", "FIN", "Old Club", Gender.Female), null, false, null, race.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var dialogs = new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".bak" };
            var vm = new DesktopViewModels(workspace, dialogs, fisStore: cache,
                recentSeriesStore: new RecentSeriesStore(root));
            var window = new MainWindow { DataContext = vm };
            window.WindowState = WindowState.Normal;
            window.Width = 1200;
            window.Height = 800;
            window.Show();
            Click(window, "Open file");
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            Assert.Equal(file + " — OpenSkiTime " + ProductInfo.Version + " · FIS rules 2026-27", window.Title);
            Click(window, "Competitors");
            window.UpdateLayout();
            var sections = window.GetVisualDescendants().OfType<Expander>()
                .Where(x => Equals(x.Header, "Update from FIS")
                    || x.Header?.ToString()?.StartsWith("Category rules", StringComparison.Ordinal) == true)
                .ToArray();
            var fisSection = sections.Single(x => Equals(x.Header, "Update from FIS"));
            var categorySection = sections.Single(x => !Equals(x.Header, "Update from FIS"));
            var fisPosition = fisSection.TranslatePoint(new Point(0, 0), window)!.Value;
            var categoryPosition = categorySection.TranslatePoint(new Point(0, 0), window)!.Value;
            Assert.True(fisPosition.Y < categoryPosition.Y);
            Assert.True(categoryPosition.Y < window.Bounds.Height - 35);
            var grid = window.FindControl<DataGrid>("CompetitorGrid")!;
            var menu = grid.ContextMenu!;
            Assert.All(menu.Items.OfType<MenuItem>(), item => Assert.NotNull(item.InputGesture));
            Assert.Contains(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Select all"));
            Assert.True(grid.CanUserSortColumns);
            Assert.All(grid.Columns.Skip(1), column => Assert.False(string.IsNullOrWhiteSpace(column.SortMemberPath)));
            Assert.Equal(5, grid.Columns.Count(column => column.SortMemberPath?.StartsWith("Fis", StringComparison.Ordinal) == true));
            // Points are saved with the series, not read live from the downloaded list: none are saved yet.
            var nord = Assert.Single(vm.Competitors.VisibleCompetitors, x => !x.IsPlaceholder);
            Assert.Null(nord.FisSl);
            fisSection.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Competitors.IsFisPanelOpen);
            Assert.Equal("1327: 13th FIS points list 2026/27 (22-09-2026)", vm.Competitors.FisListDisplay);
            Assert.Equal("2026-09-26", vm.Competitors.FisEffectiveDateText);
            var fisDateButton = window.FindControl<Button>("FisDatePickerButton")!;
            fisDateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var fisDatePopup = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(fisDateButton.Flyout).Content);
            Assert.IsType<Avalonia.Controls.Calendar>(fisDatePopup.Children[1]).SelectedDate = new DateTime(2026, 10, 2);
            Assert.Equal("2026-10-02", window.FindControl<TextBox>("FisEffectiveDateInput")!.Text);
            Click(window, "Update from FIS list");
            Assert.Contains(vm.Competitors.DeskChangeLog, x => x.Field == nameof(CompetitorGridRow.Club));
            // The list's points are a staged (highlighted) change like the club.
            Assert.Equal(12.34m, nord.FisSl);
            Assert.True(nord.IsSlChanged);
            Assert.Contains(vm.Competitors.DeskChangeLog, x => x.Field == nameof(CompetitorGridRow.FisPoints) && x.DisplayLabel.Contains("SL 12.34", StringComparison.Ordinal));
            Assert.Null((await workspace.ReadCompetitorDeskAsync()).FisPoints?.Values.SingleOrDefault());
            Assert.Equal("Old Club", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors).Values.Club);
            vm.Competitors.FisSearchText = "654321";
            Click(window, "×");
            Assert.Empty(vm.Competitors.FisSearchText);
            vm.Competitors.FisSearchText = "FIN";
            var fisResults = window.FindControl<ListBox>("FisSearchResultsList")!;
            foreach (var result in vm.Competitors.FisSearchResults.Where(x => x.Athlete.Code != "123456"))
            {
                fisResults.SelectedItems!.Add(result);
            }
            Assert.Equal(2, fisResults.SelectedItems!.Count);
            Click(window, "Add selected competitors");
            Assert.Equal(3, vm.Competitors.VisibleCompetitors.Count(x => !x.IsPlaceholder));
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, grid.SelectedItems.OfType<CompetitorGridRow>().Count(x => !x.IsPlaceholder));
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            var savedDesk = await workspace.ReadCompetitorDeskAsync();
            var saved = savedDesk.Competitors;
            Assert.Equal(3, saved.Count);
            // Save keeps the points and the list they came from; the row is no longer highlighted.
            var savedNord = saved.Single(x => x.Values.FederationCode == "123456");
            Assert.Equal(new CompetitorFisPoints("1327", null, null, 12.34m, null, null), savedDesk.FisPointsOf(savedNord.Id));
            Assert.Equal("1327", Assert.Single(savedDesk.PointsLists!).Code);
            Assert.False(vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "123456").IsSlChanged);
            Assert.Equal("North Club", saved.Single(x => x.Values.FederationCode == "123456").Values.Club);
            Assert.Equal("WEST", saved.Single(x => x.Values.FederationCode == "654321").Values.Surname);
            Assert.Equal("SOUTH", saved.Single(x => x.Values.FederationCode == "777777").Values.Surname);
            window.FindControl<ScrollViewer>("WorkspaceScroll")!.Offset = Vector.Zero;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var codeHeader = window.GetVisualDescendants().OfType<DataGridColumnHeader>()
                .Single(x => Equals(x.Content, "CODE"));
            var sortButton = codeHeader.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "CompetitorSort_FederationCode");
            var headerPoint = sortButton.TranslatePoint(new Point(sortButton.Bounds.Width / 2, sortButton.Bounds.Height / 2), window)!.Value;
            Assert.True(codeHeader.IsVisible && codeHeader.Bounds.Width > 0 && codeHeader.Bounds.Height > 0,
                $"Header not visible: window={window.Bounds}, header={codeHeader.Bounds}, point={headerPoint}");
            window.MouseDown(headerPoint, MouseButton.Left);
            window.MouseUp(headerPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.EndsWith("↑", codeHeader.Content?.ToString());
            window.MouseDown(headerPoint, MouseButton.Left);
            window.MouseUp(headerPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.EndsWith("↓", codeHeader.Content?.ToString());
            Assert.Equal("777777", vm.Competitors.VisibleCompetitors[0].FederationCode);
            Assert.True(vm.Competitors.VisibleCompetitors[^1].IsPlaceholder);
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, vm.Competitors.DeskChangeLog.Count(x => x.Kind == DeskChangeKind.Delete));
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.Empty((await workspace.ReadCompetitorDeskAsync()).Competitors);
            window.Close();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] SyntheticFisArchive()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "AL1327hdr.csv", "Listid\tSeasoncode\tListnumber\tListname\tCalculationdate\tStartracedate\tEndracedate\tValidfrom\tValidto\tLastupdate\n"
                + "465\t2027\t13\t13th FIS points list 2026/27\t2026-09-22\t2026-07-01\t2026-09-20\t2026-09-24\t2026-09-30\t2026-09-22 04:19:38\n");
            Write(zip, "AL1327com.csv", "Competitorid\tSectorcode\tFiscode\tLastname\tFirstname\tGender\tBirthdate\tNationcode\tNationalcode\tSkiclub\tAssociation\tStatus\n"
                + "1\tAL\t123456\tNORD\tAda\tW\t2002-02-03\tFIN\t\tNorth Club\t\tA\n"
                + "2\tAL\t654321\tWEST\tEli\tM\t2001-01-02\tFIN\t\tWest Club\t\tA\n"
                + "3\tAL\t777777\tSOUTH\tSam\tM\t2000-01-02\tFIN\t\tSouth Club\t\tA\n");
            Write(zip, "AL1327pts.csv", "Recid\tListid\tCompetitorid\tDisciplinecode\tFispoints\tPosition\tPenalty\tLastupdate\n"
                + "7\t465\t1\tSL\t12.34\t2\t\t2026-09-22\n"
                + "8\t465\t2\tGS\t24.68\t3\t\t2026-09-22\n");
        }
        return output.ToArray();
    }

    private static void Write(ZipArchive zip, string name, string contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(contents);
    }

    private sealed class FisHttpHandler : HttpMessageHandler
    {
        public string? RequestUri { get; private set; }
        public string? Token { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri?.ToString();
            Token = request.Headers.GetValues("X-CSRF-TOKEN").Single();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
            });
        }
    }

    [AvaloniaFact]
    public async Task DesktopStagesGridAndPasteChangesTogetherAndPersistsOnlyOnCommit()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-grid-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "series.ost");
            var backup = Path.Combine(root, "transfer.ost");
            var dialogs = new FileDialogsStub { NewPath = file, OpenPath = backup, BackupPath = backup };
            var exchange = new EntryExchangeStub();
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var vm = new DesktopViewModels(workspace, dialogs, entryExchange: exchange,
                recentSeriesStore: new RecentSeriesStore(root));
            var window = new MainWindow { DataContext = vm };
            window.Show();

            vm.Series.Name = "Levi Weekend";
            vm.Series.Location = "Levi";
            vm.Series.Organizer = "Test Club";
            vm.Series.Season = "2025/26";
            vm.Series.StartDateText = "06.05.2026";
            vm.Series.EndDateText = "07.05.2026";
            AssertNumericDates(window);
            Click(window, "Create series file");
            await vm.Series.CreateSeriesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(File.Exists(file));
            // A new series starts with the age classes of its season (2025/26 here); this test brings its own rule.
            Assert.Equal(14, vm.Competitors.CategoryRules.Count);
            foreach (var rule in vm.Competitors.CategoryRules.ToArray())
            {
                vm.Competitors.SelectedCategoryRule = rule;
                await vm.Competitors.RemoveCategoryRuleCommand.ExecuteAsync(null);
            }
            Assert.Empty(vm.Competitors.CategoryRules);

            Click(window, "Event series");
            vm.Series.StartDateText = "31.02.2026";
            Click(window, "Save series");
            await vm.Series.SaveSeriesCommand.ExecutionTask!;
            Assert.True(vm.Window.IsError);
            vm.Series.StartDateText = "6.5.2026";
            Click(window, "Save series");
            await vm.Series.SaveSeriesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Click(window, "Races");
            Assert.Equal("Races", window.FindControl<TabItem>("CompetitionsTab")!.Header);
            Click(window, "Add competition");
            vm.Competitions.CompetitionName = "Slalom";
            vm.Competitions.CompetitionShortLabel = "3.1 SL";
            vm.Competitions.CompetitionFisCode = "1234";
            AssertNumericDates(window);
            window.Width = 980;
            AssertFieldSpacing(window);
            window.Width = 1280;
            AssertFieldSpacing(window);
            Click(window, "Save competition");
            await vm.Competitions.SaveCompetitionCommand.ExecutionTask!;
            Click(window, "Add competition");
            vm.Competitions.CompetitionName = "Giant slalom";
            vm.Competitions.CompetitionShortLabel = "3.2 GS";
            vm.Competitions.CompetitionFisCode = "1235";
            Click(window, "Save competition");
            await vm.Competitions.SaveCompetitionCommand.ExecutionTask!;
            Assert.Equal(2, vm.Series.Competitions.Count);

            Click(window, "Competitors");
            var grid = window.FindControl<DataGrid>("CompetitorGrid")!;
            Assert.Contains(grid.Columns, column => Equals(column.Header, "3.1 SL"));
            Assert.Contains(grid.Columns, column => Equals(column.Header, "3.2 GS"));
            Assert.Equal("CODE", grid.Columns[1].Header);
            Assert.Equal("SURNAME", grid.Columns[2].Header);
            Assert.DoesNotContain(grid.Columns, column => Equals(column.Header, "BIB REF") || Equals(column.Header, "STATUS"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button =>
                Equals(button.Content, "Save row") || Equals(button.Content, "Add competitor")
                || Equals(button.Content, "Export selection TSV") || Equals(button.Content, "Undo saved"));
            Assert.Single(vm.Competitors.VisibleCompetitors);
            var row = vm.Competitors.VisibleCompetitors.Single();
            Assert.True(row.IsPlaceholder);
            grid.SelectedIndex = 0;
            grid.CurrentColumn = grid.Columns[1];
            grid.Focus();
            window.KeyTextInput("F");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("F", row.FederationCode);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyTextInput("M");
            Dispatcher.UIThread.RunJobs();
            window.KeyTextInput("a");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Ma", row.Surname);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyTextInput("A");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("A", row.FirstName);
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyTextInput("2");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("2", row.BirthYearText);
            row.FederationCode = "FIN123";
            row.Surname = "Makela";
            row.FirstName = "Aino";
            row.BirthYearText = "2010";
            row.GenderText = "Women";
            row.Nation = "FIN";
            var sl = row.GridEntries.Single(x => x.Label == "3.1 SL");
            sl.IsParticipating = true;
            Assert.True(row.IsSurnameChanged);
            Assert.True(sl.IsChanged);
            Assert.Equal(2, vm.Competitors.VisibleCompetitors.Count);
            Assert.True(vm.Competitors.VisibleCompetitors.Last().IsPlaceholder);
            Assert.Single(vm.Competitors.DeskChangeLog);
            Assert.Equal(DeskChangeKind.Add, vm.Competitors.DeskChangeLog.Single().Kind);
            Assert.Empty((await workspace.ReadCompetitorDeskAsync()).Competitors);
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors);
            Assert.Empty(vm.Competitors.DeskChangeLog);
            row = vm.Competitors.VisibleCompetitors.Single(x => !x.IsPlaceholder);
            Assert.False(row.IsSurnameChanged);
            Assert.False(row.GridEntries.Single(x => x.Label == "3.1 SL").IsChanged);
            Assert.Equal("Women", row.GenderText);
            Assert.Equal(["Women", "Men"], row.AvailableGenders);
            grid.SelectedItem = row;
            grid.CurrentColumn = grid.Columns[5];
            Assert.True(grid.BeginEdit());
            window.UpdateLayout();
            var genderCombo = grid.GetVisualDescendants().OfType<ComboBox>()
                .Single(x => ReferenceEquals(x.ItemsSource, row.AvailableGenders));
            genderCombo.SelectedItem = "Men";
            Assert.Equal("Men", row.GenderText);
            genderCombo.SelectedItem = "Women";
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            Assert.False(row.IsGenderChanged);
            vm.Competitors.CategoryLabel = "Women U16";
            vm.Competitors.CategoryMinYearText = "2010";
            vm.Competitors.CategoryMaxYearText = "2011";
            vm.Competitors.CategoryGenderText = "Women";
            window.GetVisualDescendants().OfType<Expander>()
                .Single(x => x.Header?.ToString()?.StartsWith("Category rules", StringComparison.Ordinal) == true).IsExpanded = true;
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<ComboBox>(),
                x => ReferenceEquals(x.ItemsSource, vm.Competitors.CategoryGenderOptions));
            Click(window, "Save rule");
            await vm.Competitors.SaveCategoryRuleCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal("Women U16", vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "MAKELA").Category);
            Assert.Equal(["Any", "Women", "Men"], vm.Competitors.CategoryGenderOptions);
            row = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "MAKELA");
            grid.SelectedItem = row;
            grid.CurrentColumn = grid.Columns[7];
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyTextInput("X");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("X", row.Club);
            row.Club = "Manual edit";
            var clubChange = vm.Competitors.DeskChangeLog.Single(x => x.Field == nameof(CompetitorGridRow.Club));
            Assert.Contains("FIN123 MAKELA", clubChange.DisplayLabel);
            Assert.Contains("Club: — → Manual edit", clubChange.DisplayLabel);
            vm.Competitors.RestoreDeskChangeCommand.Execute(clubChange);
            Assert.Empty(vm.Competitors.DeskChangeLog);
            Assert.Equal(string.Empty, row.Club);
            Assert.False(row.IsClubChanged);

            row.Club = "Manual edit";
            exchange.ClipboardText = "Surname\tFirst name\tYear\tGender\tClub\t3.1 SL\t3.2 GS\n"
                + "Makela\tAino\t2010\tWomen\tPaste club\tX\tX\n"
                + "Laine\tLea\t2011\tMen\tNew club\tX\t\n";
            vm.Competitors.PasteFromExcelCommand.Execute(null);
            await vm.Competitors.PasteFromExcelCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(3, vm.Competitors.VisibleCompetitors.Count); // two competitors and the perpetual blank row
            Assert.True(row.IsClubChanged);
            Assert.True(row.GridEntries.Single(x => x.Label == "3.2 GS").IsChanged);
            Assert.Contains(vm.Competitors.DeskChangeLog, x => x.Kind == DeskChangeKind.Add);
            Assert.Contains(vm.Competitors.DeskChangeLog, x => x.Kind == DeskChangeKind.Entry);
            Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors);
            var gsEntry = row.GridEntries.Single(x => x.Label == "3.2 GS");
            vm.Competitors.RestoreDeskChangeCommand.Execute(vm.Competitors.DeskChangeLog.Single(x =>
                x.Kind == DeskChangeKind.Entry && x.CompetitionId == gsEntry.CompetitionId));
            Assert.False(gsEntry.IsChanged);
            gsEntry.IsParticipating = true;
            clubChange = vm.Competitors.DeskChangeLog.Single(x => x.Field == nameof(CompetitorGridRow.Club));
            vm.Competitors.RestoreDeskChangeCommand.Execute(clubChange);
            Assert.False(row.IsClubChanged);
            Assert.True(row.GridEntries.Single(x => x.Label == "3.2 GS").IsChanged);
            row.Club = "Reviewed club";
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var desk = await workspace.ReadCompetitorDeskAsync();
            Assert.Equal(2, desk.Competitors.Count);
            Assert.Equal("Reviewed club", desk.Competitors.Single(x => x.Values.Surname == "MAKELA").Values.Club);
            Assert.Equal(Gender.Male, desk.Competitors.Single(x => x.Values.Surname == "LAINE").Values.Gender);
            Assert.Empty(vm.Competitors.DeskChangeLog);
            Assert.All(vm.Competitors.VisibleCompetitors.Where(x => !x.IsPlaceholder), x => Assert.False(x.HasPendingChanges));

            var selectedRows = vm.Competitors.VisibleCompetitors.Where(x => !x.IsPlaceholder).ToArray();
            grid.SelectedItems.Clear();
            foreach (var selected in selectedRows) { grid.SelectedItems.Add(selected); }
            var selectedSl = selectedRows[0].GridEntries.Single(x => x.Label == "3.1 SL");
            window.FindControl<ScrollViewer>("WorkspaceScroll")!.Offset = Vector.Zero;
            window.UpdateLayout();
            var selectedCheck = grid.GetVisualDescendants().OfType<CheckBox>().First(x =>
                ReferenceEquals(x.DataContext, selectedRows[0]) && x.Classes.Contains("entryCell"));
            var checkPoint = selectedCheck.TranslatePoint(new Point(selectedCheck.Bounds.Width / 2,
                selectedCheck.Bounds.Height / 2), window)!.Value;
            window.MouseDown(checkPoint, MouseButton.Left);
            window.MouseUp(checkPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.All(selectedRows, x => Assert.False(x.GridEntries.Single(y => y.Label == "3.1 SL").IsParticipating));
            Assert.Equal(selectedRows.Length, grid.SelectedItems.Count);
            Assert.All(selectedRows, x => Assert.Contains(x, grid.SelectedItems.Cast<object>()));
            // Repeat the actual pointer click: the retained selection must remain usable.
            window.MouseDown(checkPoint, MouseButton.Left);
            window.MouseUp(checkPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.All(selectedRows, x => Assert.True(x.GridEntries.Single(y => y.Label == "3.1 SL").IsParticipating));
            Assert.Equal(selectedRows.Length, grid.SelectedItems.Count);
            window.MouseDown(checkPoint, MouseButton.Left);
            window.MouseUp(checkPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(selectedRows.Length, grid.SelectedItems.Count);
            Assert.Equal(2, vm.Competitors.DeskChangeLog.Count(x => x.Kind == DeskChangeKind.Entry));
            Assert.All(vm.Competitors.DeskChangeLog, x => Assert.Contains(" → ", x.DisplayLabel));
            selectedSl.IsParticipating = true;
            await vm.Competitors.StageGridEntryAsync(selectedRows[0], selectedSl, selectedRows);
            Assert.Empty(vm.Competitors.DeskChangeLog);

            exchange.ClipboardText = "Code\t3.1 SL\nFIN123\t";
            vm.Competitors.PasteFromExcelCommand.Execute(null);
            await vm.Competitors.PasteFromExcelCommand.ExecutionTask!;
            Assert.False(vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "FIN123")
                .GridEntries.Single(x => x.Label == "3.1 SL").IsParticipating);
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            var pastedRemoval = await workspace.ReadCompetitorDeskAsync();
            var removedEntryCompetitor = pastedRemoval.Competitors.Single(x => x.Values.FederationCode == "FIN123");
            Assert.False(pastedRemoval.Participations.Single(x => x.CompetitorId == removedEntryCompetitor.Id
                && x.CompetitionId == vm.Series.Competitions.Single(y => y.Values.ShortLabel == "3.1 SL").Id).Participates);

            // A Code change on a name match is a match to confirm; a new competitor without an identifier only gets a note.
            exchange.ClipboardText = "Code\tSurname\tFirst name\tYear\nFIN999\tMakela\tAino\t2010\n\tUnknown\t\t\n";
            vm.Competitors.PasteFromExcelCommand.Execute(null);
            await vm.Competitors.PasteFromExcelCommand.ExecutionTask!;
            var recoded = vm.Competitors.VisibleCompetitors.Single(x => x.FederationCode == "FIN999");
            var uncertain = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "UNKNOWN");
            Assert.True(recoded.NeedsApproval);
            Assert.False(uncertain.NeedsApproval);
            Assert.True(uncertain.HasReviewText);
            // A filter hides the row to confirm: Save shows it, selects it and says who, why and what to do.
            vm.Competitors.SetCompetitorColumnFilter(nameof(CompetitorGridRow.Surname), "UNKNOWN");
            Assert.DoesNotContain(recoded, vm.Competitors.VisibleCompetitors);
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.True(vm.Window.IsError);
            Assert.Contains("confirm the match of MAKELA Aino (FIN999)", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("Code changes from FIN123 to FIN999", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("Match checked", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.Contains("filters were cleared", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.Equal("", vm.Competitors.CompetitorColumnFilter(nameof(CompetitorGridRow.Surname)));
            Assert.Same(recoded, vm.Competitors.SelectedCompetitorRow);
            Assert.Same(recoded, grid.SelectedItem);
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            var matchChecked = window.FindControl<CheckBox>("MatchCheckedBox")!;
            Assert.True(matchChecked.IsEffectivelyVisible);
            var matchRight = matchChecked.TranslatePoint(new Point(matchChecked.Bounds.Width, matchChecked.Bounds.Height), window)!.Value;
            Assert.True(matchRight.X <= window.Bounds.Width && matchRight.Y <= window.Bounds.Height, $"Match checked is at {matchRight}.");
            Assert.Equal(2, (await workspace.ReadCompetitorDeskAsync()).Competitors.Count);
            while (vm.Competitors.DeskChangeLog.Count > 0) { vm.Competitors.RestoreDeskChangeCommand.Execute(vm.Competitors.DeskChangeLog[0]); }
            Assert.Empty(vm.Competitors.ImportWarnings);

            vm.Competitors.SelectedCompetitorRow = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "LAINE");
            vm.Competitors.CopySelectedCompetitorCommand.Execute(null);
            await vm.Competitors.CopySelectedCompetitorCommand.ExecutionTask!;
            Assert.DoesNotContain("Bib", exchange.CopiedText);
            var copied = TsvExchange.Parse(exchange.CopiedText);
            Assert.Equal(2, copied.Count);
            Assert.Equal("Code", copied[0][0]);
            Assert.Equal("Surname", copied[0][1]);
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Assert.True(vm.Competitors.SelectedCompetitorRow!.IsPendingDelete);
            Assert.Equal(2, (await workspace.ReadCompetitorDeskAsync()).Competitors.Count);
            vm.Competitors.RestoreDeskChangeCommand.Execute(vm.Competitors.DeskChangeLog.Single(x => x.Kind == DeskChangeKind.Delete));
            Assert.False(vm.Competitors.SelectedCompetitorRow.IsPendingDelete);

            Click(window, "Backup / transfer");
            await vm.Series.BackupCommand.ExecutionTask!;
            Click(window, "Close file");
            await vm.Series.CloseSeriesCommand.ExecutionTask!;
            Click(window, "Open file");
            await vm.Series.OpenSeriesCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(backup, vm.Window.FileLabel);
            Assert.Equal(2, vm.Competitors.VisibleCompetitors.Count(x => !x.IsPlaceholder));
            Click(window, "Event series");
            var startDateInput = window.FindControl<TextBox>("SeriesStartDateInput")!;
            startDateInput.Text = "07.05.2026";
            var pickerButton = window.FindControl<Button>("SeriesStartDatePickerButton")!;
            pickerButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var pickerContent = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(pickerButton.Flyout).Content);
            var picker = Assert.IsType<Avalonia.Controls.Calendar>(pickerContent.Children[1]);
            Assert.Contains("05", Assert.IsType<TextBlock>(pickerContent.Children[0]).Text);
            picker.SelectedDate = new DateTime(2026, 5, 6);
            Assert.Equal("06.05.2026", startDateInput.Text);

            Click(window, "Competitors");
            grid.SelectedItem = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "MAKELA");
            grid.CurrentColumn = grid.Columns[2];
            grid.SelectedItem = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "LAINE");
            grid.CurrentColumn = grid.Columns[4];
            grid.SelectedItem = vm.Competitors.VisibleCompetitors.Single(x => x.IsPlaceholder);
            grid.CurrentColumn = grid.Columns[7];
            window.UpdateLayout();
            var selectedColor = ((ISolidColorBrush)Avalonia.Application.Current!.FindResource("SelectionBrush")!).Color;
            var renderedCells = grid.GetVisualDescendants().OfType<DataGridCell>().ToArray();
            Assert.NotEmpty(renderedCells);
            Assert.DoesNotContain(renderedCells, cell =>
                cell.Background is ISolidColorBrush brush && brush.Color == selectedColor);
            vm.Competitors.SelectedCompetitorRow = vm.Competitors.VisibleCompetitors.Single(x => x.Surname == "LAINE");
            vm.Competitors.RemoveCompetitorCommand.Execute(null);
            Click(window, "Save");
            await vm.Competitors.CommitDeskChangesCommand.ExecutionTask!;
            Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors);
            Assert.Empty(vm.Competitors.DeskChangeLog);
            var savedRow = vm.Competitors.VisibleCompetitors.Single(x => !x.IsPlaceholder);
            var savedClub = savedRow.Club;
            savedRow.Club = "Unsaved club";
            vm.Competitors.VisibleCompetitors.Single(x => x.IsPlaceholder).FederationCode = "DRAFT999";
            Assert.Equal("2 unsaved changes", vm.Competitors.UnsavedChangesText);
            var reviewPanel = window.FindControl<Border>("ChangeReviewPanel")!;
            Assert.False(reviewPanel.IsVisible);
            Click(window, "Undo");
            Assert.True(reviewPanel.IsVisible);
            Click(window, "Discard all changes");
            await vm.Competitors.DiscardDeskChangesCommand.ExecutionTask!;
            Assert.Equal(2, dialogs.RequestedDiscardCount);
            Assert.Equal(2, vm.Competitors.DeskChangeLog.Count);
            dialogs.ConfirmDiscardResult = true;
            Click(window, "Discard all changes");
            await vm.Competitors.DiscardDeskChangesCommand.ExecutionTask!;
            Assert.Empty(vm.Competitors.DeskChangeLog);
            Assert.Equal("All changes saved", vm.Competitors.UnsavedChangesText);
            Assert.False(reviewPanel.IsVisible);
            Assert.Equal(savedClub, vm.Competitors.VisibleCompetitors.Single(x => !x.IsPlaceholder).Club);
            Assert.Single((await workspace.ReadCompetitorDeskAsync()).Competitors);
            var recentMenu = FileMenu(window).Items.OfType<MenuItem>().Single(x => x.Name == "RecentFilesMenu");
            Assert.Equal(2, recentMenu.Items.Count);
            var mostRecent = Assert.IsType<MenuItem>(recentMenu.Items[0]);
            Assert.Equal(backup, mostRecent.CommandParameter);
            Click(window, "Close file");
            await vm.Series.CloseSeriesCommand.ExecutionTask!;
            mostRecent.Command!.Execute(mostRecent.CommandParameter);
            await vm.Series.OpenRecentSeriesCommand.ExecutionTask!;
            Assert.Equal(backup, vm.Window.FileLabel);
            window.Close();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static MenuFlyout FileMenu(Window window) => Assert.IsType<MenuFlyout>(window.FindControl<DropDownButton>("FileMenuButton")!.Flyout);

    private static void Click(Window window, string label)
    {
        window.UpdateLayout();
        // File actions are items of the title bar's File menu.
        if (FileMenu(window).Items.OfType<MenuItem>().SingleOrDefault(x => Equals(x.Header, label)) is { } fileItem)
        {
            Assert.True(fileItem.IsEffectivelyEnabled, $"{label} was disabled");
            fileItem.Command!.Execute(fileItem.CommandParameter);
            return;
        }
        var split = window.GetVisualDescendants().OfType<SplitButton>()
            .SingleOrDefault(button => Equals(button.Content, label) && button.IsVisible);
        if (split is not null)
        {
            Assert.True(split.IsEnabled, $"{label} was disabled");
            split.Command?.Execute(split.CommandParameter);
            return;
        }
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Content, label) && b.IsVisible);
        Assert.True(button.IsEnabled, $"{label} was disabled");
        button.Command?.Execute(button.CommandParameter);
    }

    private static void AssertNumericDates(Window window)
    {
        window.UpdateLayout();
        foreach (var name in new[] { "SeriesStartDateInput", "SeriesEndDateInput", "CompetitionDateInput" })
        {
            var input = window.FindControl<TextBox>(name);
            Assert.NotNull(input);
            var expected = name switch
            {
                "SeriesStartDateInput" => ((DesktopViewModels)window.DataContext!).Series.StartDateText,
                "SeriesEndDateInput" => ((DesktopViewModels)window.DataContext!).Series.EndDateText,
                _ => ((DesktopViewModels)window.DataContext!).Competitions.CompetitionDateText,
            };
            Assert.Equal(expected, input.Text);
        }
    }

    private static void AssertFieldSpacing(Window window)
    {
        window.UpdateLayout();
        foreach (var field in window.GetVisualDescendants().OfType<StackPanel>()
            .Where(panel => panel.IsEffectivelyVisible && panel.Classes.Contains("field")))
        {
            var children = field.Children.OfType<Control>().ToArray();
            Assert.Equal(2, children.Length);
            Assert.True(children[1].Bounds.Top >= children[0].Bounds.Bottom + 4);
            Assert.True(children[1].Bounds.Width >= 100);
        }
        foreach (var grid in window.GetVisualDescendants().OfType<Grid>())
        {
            var fields = grid.Children.OfType<StackPanel>()
                .Where(panel => panel.IsEffectivelyVisible && panel.Classes.Contains("field"))
                .OrderBy(panel => panel.Bounds.Left).ToArray();
            for (var i = 1; i < fields.Length; i++)
            {
                Assert.True(fields[i - 1].Bounds.Right + 8 <= fields[i].Bounds.Left);
            }
        }
    }

    private sealed class FileDialogsStub : IFileDialogs
    {
        public required string NewPath { get; init; }
        public required string OpenPath { get; set; }
        public required string BackupPath { get; init; }
        public bool ConfirmDiscardResult { get; set; }
        public Func<string, Task<bool>>? ConfirmReplaceCategoryPreset { get; set; }
        public Task<bool> ConfirmReplaceCategoryPresetAsync(string name) => ConfirmReplaceCategoryPreset?.Invoke(name) ?? Task.FromResult(false);
        public Func<string, Task<bool>>? ConfirmReturnToStart { get; set; }
        public Func<string, Task<bool>>? ConfirmLeaveTiming { get; set; }
        public string? ExportPath { get; set; }
        public string? CategoryFileName { get; private set; }
        public Func<string, Task<bool>>? ConfirmRulesFile { get; set; }
        public Task<bool> ConfirmReplaceCategoryRulesFileAsync(string name) => ConfirmRulesFile?.Invoke(name) ?? Task.FromResult(false);
        public IOException? RulesPickerFailure { get; set; }
        public Func<CopyFromViewModel, Task<bool>>? ReviewRules { get; set; }
        public Task<string?> ChooseCategoryRulesSaveAsync(string suggestedName)
        {
            CategoryFileName = suggestedName;
            return Task.FromResult(ExportPath);
        }
        public Task<string?> ChooseCategoryRulesOpenAsync() => RulesPickerFailure is { } failure
            ? Task.FromException<string?>(failure) : Task.FromResult(ExportPath);
        public Task<bool> ReviewCategoryRulesAsync(CopyFromViewModel preview) => ReviewRules?.Invoke(preview) ?? Task.FromResult(false);
        public int? RequestedDiscardCount { get; private set; }
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(NewPath);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(OpenPath);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(BackupPath);
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(true);
        public Task<bool> ConfirmReturnToStartAsync(string racer) => ConfirmReturnToStart?.Invoke(racer) ?? Task.FromResult(false);
        public Task<bool> ConfirmLeaveTimingAsync(string warning) => ConfirmLeaveTiming?.Invoke(warning) ?? Task.FromResult(true);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult(ExportPath);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult(ExportPath);
        public string? PdfTitle { get; private set; }
        public string? PdfSuggestedName { get; private set; }
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName)
        {
            PdfTitle = title; PdfSuggestedName = suggestedName;
            return Task.FromResult(ExportPath);
        }
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount)
        {
            RequestedDiscardCount = changeCount;
            return Task.FromResult(ConfirmDiscardResult);
        }
    }

    private sealed class EntryExchangeStub : IEntryExchange
    {
        public string ClipboardText { get; set; } = string.Empty;
        public string CopiedText { get; private set; } = string.Empty;
        public Task<string?> ReadClipboardAsync() => Task.FromResult<string?>(ClipboardText);
        public Task WriteClipboardAsync(string text) { CopiedText = text; return Task.CompletedTask; }
    }
}
