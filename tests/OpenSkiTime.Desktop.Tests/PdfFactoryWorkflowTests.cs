using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task PdfFactoryNavigatesGeneratesOpensAndRefreshesAfterSourceAndProfileChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-PdfUI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "race.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 12);
            await workspace.CreateAsync(path, new("Synthetic series", "Levi", "Test club", date, date, "FIN", "2026/27"),
                [new("Test race", "Levi FIS", date, Discipline.Slalom, RaceType.Club, 3, 0)]);
            var opener = new RecordingPdfOpener();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" }, recentSeriesStore: new RecentSeriesStore(root), pdfOpener: opener);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 820 };
            window.Show();
            var navigation = window.FindControl<Button>("PdfFactoryButton")!;
            PressSettingsControl(window, navigation);
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecutionTask!;
            for (var attempt = 0; attempt < 100 && navigation.Flyout is not MenuFlyout { IsOpen: true }; attempt++)
            { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            var competitionMenu = Assert.IsType<MenuFlyout>(navigation.Flyout);
            Assert.True(competitionMenu.IsOpen);
            var clubChoice = Assert.Single(competitionMenu.Items.OfType<MenuItem>());
            Assert.Equal("Levi FIS  ·  ACTIVE", clubChoice.Header);
            Assert.Same(vm.Results.SelectActiveCompetitionCommand, clubChoice.Command);
            competitionMenu.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Navigation.IsPdfFactorySection);
            Assert.False(vm.Navigation.IsFormSection);
            // Club race: seven entry lists, two reports per run, Run 1 and overall results, and a timing report.
            Assert.Equal(16, vm.PdfFactory.PdfReports.Count);
            var results = vm.PdfFactory.PdfReports.Where(x => x.Descriptor.Type == PdfReportType.ClassResults).ToArray();
            Assert.Equal(["Results - Run 1", "Results"], results.Select(x => x.Name));
            Assert.All(results, row => Assert.False(row.CanGenerate));
            var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "PdfReportGrid");
            Assert.Equal(6, grid.Columns.Count);
            Assert.Contains(grid.Columns, column => Equals("LIVE", column.Header));
            Assert.True(grid.Bounds.Width > 800);
            // Like the Competitors grid: resizable columns, a sort button and a filter funnel on every column with data.
            Assert.True(grid.CanUserResizeColumns);
            Assert.True(grid.CanUserSortColumns);
            foreach (var key in new[] { "Name", "RelativePath", "Status", "Live", "LiveStatus" })
            {
                Assert.Contains(grid.GetVisualDescendants().OfType<Button>(), x => x.Name == "GridSort_" + key);
                Assert.Contains(grid.GetVisualDescendants().OfType<Button>(), x => x.Name == "GridFilterButton_" + key);
            }
            GridColumnFilters.SetFilter(grid, "Name", "start list");
            Assert.Equal(3, grid.CollectionView.Cast<object>().Count());
            Assert.All(grid.CollectionView.Cast<PdfFactoryRow>(), x => Assert.Equal(PdfReportType.StartList, x.Descriptor.Type));
            GridColumnFilters.SetFilter(grid, "Name", "");
            Assert.Equal(vm.PdfFactory.PdfReports.Count, grid.CollectionView.Cast<object>().Count());
            // A row whose filtered value changes is filtered again.
            Assert.All(vm.PdfFactory.PdfReports, x => Assert.False(x.Live));
            GridColumnFilters.SetFilter(grid, "Live", "Yes");
            Assert.Empty(grid.CollectionView.Cast<object>());
            vm.PdfFactory.PdfReports[0].Live = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([vm.PdfFactory.PdfReports[0]], grid.CollectionView.Cast<PdfFactoryRow>());
            vm.PdfFactory.PdfReports[0].Live = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(grid.CollectionView.Cast<object>());
            GridColumnFilters.SetFilter(grid, "Live", "");
            var sortName = grid.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "GridSort_Name");
            // A sort orders the rows within each group; the event series group stays first.
            sortName.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var sorted = grid.CollectionView.Cast<PdfFactoryRow>().ToArray();
            Assert.Equal([PdfReportScope.Series, PdfReportScope.Competition], sorted.Select(x => x.Group.Scope).Distinct());
            Assert.All(sorted.GroupBy(x => x.Group), group => Assert.Equal(group.Select(x => x.Name).Order(StringComparer.CurrentCulture), group.Select(x => x.Name)));
            Assert.Equal("↑", Assert.IsType<TextBlock>(sortName.Content).Text);
            sortName.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            sorted = grid.CollectionView.Cast<PdfFactoryRow>().ToArray();
            Assert.Equal([PdfReportScope.Series, PdfReportScope.Competition], sorted.Select(x => x.Group.Scope).Distinct());
            Assert.All(sorted.GroupBy(x => x.Group), group => Assert.Equal(group.Select(x => x.Name).OrderDescending(StringComparer.CurrentCulture), group.Select(x => x.Name)));
            Assert.Equal("↓", Assert.IsType<TextBlock>(sortName.Content).Text);
            // Every visit starts in the logical report order again.
            await vm.Navigation.ShowCompetitionsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Navigation.IsPdfFactorySection);
            Assert.Equal(vm.PdfFactory.PdfReports, grid.CollectionView.Cast<PdfFactoryRow>());
            Assert.Equal("↕", Assert.IsType<TextBlock>(sortName.Content).Text);
            var customGrid = window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "CustomPdfGrid");
            Assert.True(customGrid.CanUserResizeColumns);
            Assert.Equal(["Title", "ScopeLabel", "FileLabel", "Bytes", "Live", "LiveStatus"],
                customGrid.Columns.Where(x => x.CanUserSort).Select(x => x.SortMemberPath));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Refresh"));
            var factoryView = window.GetVisualDescendants().OfType<PdfFactoryView>().Single();
            // The only choice list of the view is the scope of a new custom PDF.
            Assert.Equal("CustomPdfScopeInput", Assert.Single(factoryView.GetVisualDescendants().OfType<ComboBox>()).Name);
            Assert.Equal(7, factoryView.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "CustomPdfGrid").Columns.Count);
            Assert.NotNull(factoryView.GetVisualDescendants().OfType<Button>().SingleOrDefault(x => x.Name == "AddCustomPdfButton"));
            var profile = factoryView.GetVisualDescendants().OfType<Expander>().Single(x => Equals(x.Header, "PDF settings"));
            profile.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            var margin = window.GetVisualDescendants().OfType<NumericUpDown>().Single(x => x.Name == "PdfTopMarginInput");
            var input = margin.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.Equal("15", input.Text);
            Assert.True(input.Bounds.Width >= 48, "Margin values must remain visible beside the spinner buttons.");
            var preview = window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Preview"));
            Assert.Same(vm.PdfFactory.PreviewPdfProfileCommand, preview.Command);
            vm.PdfFactory.PdfTopMargin = 28;
            vm.PdfFactory.PdfBottomMargin = 25;
            vm.PdfFactory.PdfLeftMargin = 18;
            vm.PdfFactory.PdfRightMargin = 22;
            var settingsBeforePreview = await workspace.ReadPdfFactoryAsync();
            var seriesBeforePreview = await workspace.ReadAsync();
            await vm.PdfFactory.PreviewPdfProfileCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError);
            Assert.False(vm.PdfFactory.IsPdfBusy);
            var previewPath = Assert.Single(opener.Paths);
            Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(previewPath) + Path.DirectorySeparatorChar);
            Assert.Equal(settingsBeforePreview.Profile, (await workspace.ReadPdfFactoryAsync()).Profile);
            Assert.Empty((await workspace.ReadPdfFactoryAsync()).Reports);
            Assert.Equal(seriesBeforePreview.Revision, (await workspace.ReadAsync()).Revision);
            Assert.Equal(28, vm.PdfFactory.PdfTopMargin);
            opener.Paths.Clear();
            vm.PdfFactory.PdfTopMargin = 15; vm.PdfFactory.PdfBottomMargin = 15; vm.PdfFactory.PdfLeftMargin = 12; vm.PdfFactory.PdfRightMargin = 12;
            profile.IsExpanded = false;
            Assert.Equal(3, vm.PdfFactory.PdfReports.Count(x => x.Descriptor.Type == PdfReportType.RefereeReport));
            Assert.All(vm.PdfFactory.PdfReports.Where(x => x.Descriptor.Type == PdfReportType.StartList), x => Assert.False(x.CanGenerate));
            var entry = vm.PdfFactory.PdfReports[0];
            Assert.False(entry.Live);
            var checkbox = grid.GetVisualDescendants().OfType<CheckBox>().Single(x => ReferenceEquals(x.DataContext, entry));
            PressSettingsControl(window, checkbox);
            await entry.ToggleLiveCommand.ExecutionTask!;
            Assert.True(entry.Live);
            Assert.True(checkbox.IsChecked);
            Assert.Equal("Generate this report to share it.", entry.LiveStatus);
            Assert.False(File.Exists(entry.OutputPath));
            Assert.Equal(entry.Descriptor.Id, Assert.Single((await workspace.ReadPdfFactoryAsync()).LiveReports));
            // No report has an Open button yet; the first one must appear in full, inside the visible part of the list.
            Assert.DoesNotContain(vm.PdfFactory.PdfReports, x => x.CanOpen);
            await entry.GenerateCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Generated", vm.PdfFactory.PdfReports[0].Status);
            AssertOpenButtonIsUsable(grid);
            Assert.True(vm.PdfFactory.PdfReports[0].Live);
            vm.PdfFactory.PdfReports[0].OpenCommand.Execute(null);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, entry.RelativePath)), Assert.Single(opener.Paths));
            var current = await workspace.ReadAsync();
            await workspace.SaveSeriesAsync(current.Values with { Organizer = "Edited club" }, current.Revision);
            vm.Navigation.ShowSeriesCommand.Execute(null);
            await workspace.SavePrintProfileAsync(new(TopMm: 20));
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.Equal(20, vm.PdfFactory.PdfTopMargin);
            Assert.Equal("Outdated", vm.PdfFactory.PdfReports[0].Status);
            Assert.Equal("Open old", vm.PdfFactory.PdfReports[0].OpenLabel);
            Assert.True(vm.PdfFactory.PdfReports[0].Live);
            Assert.True(vm.PdfFactory.PdfReports[0].CanOpen);
            await vm.PdfFactory.PdfReports[0].GenerateCommand.ExecuteAsync(null);
            Assert.Equal("Generated", vm.PdfFactory.PdfReports[0].Status);
            vm.PdfFactory.PdfTopMargin = 25;
            await vm.PdfFactory.SavePdfProfileCommand.ExecuteAsync(null);
            Assert.Equal(25, (await workspace.ReadPdfFactoryAsync()).Profile.TopMm);
            Assert.Equal("Outdated", vm.PdfFactory.PdfReports[0].Status);
            await vm.PdfFactory.GenerateAllPdfsCommand.ExecuteAsync(null);
            Assert.Contains("7 report(s) generated", vm.PdfFactory.PdfSummary, StringComparison.Ordinal);
            Assert.Contains("6 unavailable skipped", vm.PdfFactory.PdfSummary, StringComparison.Ordinal);
            // No run is complete, so Generate All makes no referee report; each can still be generated on its own.
            Assert.Contains("3 referee report(s) skipped until the run is complete.", vm.PdfFactory.PdfSummary, StringComparison.Ordinal);
            Assert.All(vm.PdfFactory.PdfReports.Where(x => x.Descriptor.Type == PdfReportType.RefereeReport), x => { Assert.True(x.CanGenerate); Assert.False(x.CanOpen); });
            Assert.False(vm.PdfFactory.IsPdfBusy);
            var qa = Environment.GetEnvironmentVariable("OST_PDF_QA_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(qa))
            {
                Dispatcher.UIThread.RunJobs();
                using var screenshot = window.CaptureRenderedFrame();
                screenshot?.Save(Path.Combine(qa, "pdf-factory-ui.png"), PngBitmapEncoderOptions.Default);
            }
            window.Close();
            vm.Dispose();
            Assert.False(File.Exists(previewPath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task PdfFactoryGroupsSeriesAndCompetitionReportsAndRemembersFoldedGroups()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-PdfGroups-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "race.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 12);
            await workspace.CreateAsync(path, new("Synthetic series", "Test location", "Test club", date, date, "FIN", "2026/27"),
                [new("First race", "First", date, Discipline.Slalom, RaceType.Club, 1, 0),
                 new("Second race", "Second", date, Discipline.GiantSlalom, RaceType.Club, 1, 0)]);
            var preferences = new UiPreferencesStore(root);
            var dialogs = new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" };

            async Task<(DesktopViewModels Vm, Window Window, DataGrid Grid)> OpenAsync()
            {
                var vm = new DesktopViewModels(workspace, dialogs, recentSeriesStore: new RecentSeriesStore(root), uiPreferencesStore: preferences);
                vm.AuditTrail.LoadUiPreferences();
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                Assert.True(workspace.IsOpen, vm.Window.StatusMessage);
                var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 820 };
                window.Show();
                await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
                Settle(window);
                return (vm, window, window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "PdfReportGrid"));
            }
            static void Settle(Window window)
            {
                for (var i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
            }
            static async Task CloseAsync(Window window, DesktopViewModels vm)
            {
                // Closing finishes the backup and releases the shared workspace before it can be reopened.
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                window.Close();
                try { await closed.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                finally { vm.Dispose(); }
            }
            static DataGridRowGroupHeader Header(DataGrid grid, PdfReportScope scope) => grid.GetVisualDescendants().OfType<DataGridRowGroupHeader>()
                .Single(x => x.IsVisible && x.DataContext is Avalonia.Collections.DataGridCollectionViewGroup { Key: PdfReportGroup group } && group.Scope == scope);
            static Avalonia.Controls.Primitives.ToggleButton Expander(DataGridRowGroupHeader header)
                => header.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(x => x.Name == "PART_ExpanderButton");
            static PdfReportScope[] Shown(DataGrid grid) => grid.GetVisualDescendants().OfType<DataGridRow>()
                .Where(x => x.IsVisible && x.DataContext is PdfFactoryRow).Select(x => ((PdfFactoryRow)x.DataContext!).Group.Scope).Distinct().Order().ToArray();

            var (vm, window, grid) = await OpenAsync();
            try
            {
                // The series reports come first under "Event series: name", then the competition's under "Competition: name".
                var groups = Assert.IsType<Avalonia.Collections.DataGridCollectionView>(grid.CollectionView).Groups
                    .OfType<Avalonia.Collections.DataGridCollectionViewGroup>().Select(x => (PdfReportGroup)x.Key).ToArray();
                Assert.Equal([new(PdfReportScope.Series, "Synthetic series"), new PdfReportGroup(PdfReportScope.Competition, "First race")], groups);
                Assert.Equal(3, vm.PdfFactory.PdfReports.Count(x => x.Group.Scope == PdfReportScope.Series));
                Assert.All(vm.PdfFactory.PdfReports, x => Assert.Equal(x.Descriptor.CompetitionId is null ? PdfReportScope.Series : PdfReportScope.Competition, x.Group.Scope));
                string[] Texts(PdfReportScope scope) => Header(grid, scope).GetVisualDescendants().OfType<TextBlock>()
                    .Where(x => x.IsEffectivelyVisible && !string.IsNullOrEmpty(x.Text)).Select(x => x.Text!).ToArray();
                Assert.Equal(["Event series: Synthetic series"], Texts(PdfReportScope.Series));
                Assert.Equal(["Competition: First race"], Texts(PdfReportScope.Competition));
                Assert.Equal([PdfReportScope.Series, PdfReportScope.Competition], Shown(grid));

                // Folding the series group with its expander is remembered outside the series file.
                PressSettingsControl(window, Expander(Header(grid, PdfReportScope.Series)));
                Settle(window);
                Assert.Equal([PdfReportScope.Competition], Shown(grid));
                Assert.False(vm.PdfFactory.IsPdfGroupExpanded(groups[0]));
                if (Environment.GetEnvironmentVariable("OST_PDF_QA_DIRECTORY") is { Length: > 0 } qa)
                {
                    using var screenshot = window.CaptureRenderedFrame();
                    screenshot?.Save(Path.Combine(qa, "pdf-factory-groups.png"), PngBitmapEncoderOptions.Default);
                }
                Assert.Equal([PdfReportScope.Series], preferences.Load().CollapsedPdfGroups);

                // It stays folded when the list is built again: a sort, generation and another competition.
                var sortName = grid.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "GridSort_Name");
                sortName.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                Assert.Equal([PdfReportScope.Competition], Shown(grid));
                await vm.PdfFactory.GenerateAllPdfsCommand.ExecuteAsync(null);
                Settle(window);
                Assert.Equal([PdfReportScope.Competition], Shown(grid));
                var second = vm.Series.Competitions.Single(x => x.Values.ShortLabel == "Second");
                await vm.Results.SelectActiveCompetitionCommand.ExecuteAsync(second);
                Settle(window);
                Assert.Contains(vm.PdfFactory.PdfReports, x => x.Group == new PdfReportGroup(PdfReportScope.Competition, "Second race"));
                Assert.Equal([PdfReportScope.Competition], Shown(grid));
                Assert.False(Expander(Header(grid, PdfReportScope.Series)).IsChecked);

                // Folding the competition group too, then opening the series group again.
                PressSettingsControl(window, Expander(Header(grid, PdfReportScope.Competition)));
                Settle(window);
                Assert.Empty(Shown(grid));
                PressSettingsControl(window, Expander(Header(grid, PdfReportScope.Series)));
                Settle(window);
                Assert.Equal([PdfReportScope.Series], Shown(grid));
                Assert.Equal([PdfReportScope.Competition], preferences.Load().CollapsedPdfGroups);
            }
            finally { await CloseAsync(window, vm); }

            // The next start shows the groups as they were left; the advanced mode saved with them is untouched.
            preferences.SaveAdvancedMode(true);
            Assert.Equal([PdfReportScope.Competition], preferences.Load().CollapsedPdfGroups);
            (vm, window, grid) = await OpenAsync();
            try
            {
                Assert.True(vm.AuditTrail.AdvancedMode);
                Assert.Equal([PdfReportScope.Series], Shown(grid));
                Assert.False(Expander(Header(grid, PdfReportScope.Competition)).IsChecked);
                Assert.True(Expander(Header(grid, PdfReportScope.Series)).IsChecked);
            }
            finally { await CloseAsync(window, vm); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Shard", "2")]
    public void UiPreferencesReadOlderFilesAndSkipUnknownGroups()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-UiPreferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new UiPreferencesStore(root);
            var file = Path.Combine(root, "ui-preferences.json");
            Assert.Equal(UiPreferences.Default.AdvancedMode, store.Load().AdvancedMode);
            Assert.Empty(store.Load().CollapsedPdfGroups);
            // A file from before folded groups were remembered.
            File.WriteAllText(file, """{"Version":1,"AdvancedMode":true}""");
            Assert.True(store.Load().AdvancedMode);
            Assert.Empty(store.Load().CollapsedPdfGroups);
            // Unknown names (from a newer version) are skipped; known ones and the other preferences still apply.
            File.WriteAllText(file, """{"Version":1,"AdvancedMode":true,"CollapsedPdfGroups":["Series","Custom","1","series"]}""");
            Assert.True(store.Load().AdvancedMode);
            Assert.Equal([PdfReportScope.Series], store.Load().CollapsedPdfGroups);
            store.SaveCollapsedPdfGroups([PdfReportScope.Competition, PdfReportScope.Series, PdfReportScope.Competition]);
            Assert.True(store.Load().AdvancedMode);
            Assert.Equal([PdfReportScope.Series, PdfReportScope.Competition], store.Load().CollapsedPdfGroups);
            store.SaveAdvancedMode(false);
            Assert.False(store.Load().AdvancedMode);
            Assert.Equal([PdfReportScope.Series, PdfReportScope.Competition], store.Load().CollapsedPdfGroups);
            // An unreadable file is replaced by the value being saved.
            File.WriteAllText(file, "{ not json");
            store.SaveAdvancedMode(true);
            Assert.True(store.Load().AdvancedMode);
            Assert.Empty(store.Load().CollapsedPdfGroups);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Shard", "2")]
    public async Task UiPreferencesSavesOfTwoWindowsDoNotOverwriteEachOther()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-UiPreferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new UiPreferencesStore(root);
            var file = Path.Combine(root, "ui-preferences.json");
            store.SaveAdvancedMode(false);
            // Another window is saving its folded groups: it holds the lock while it reads and writes the file.
            Task save;
            using (new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                save = Task.Run(() => store.SaveAdvancedMode(true), TestContext.Current.CancellationToken);
                await Task.Delay(300, TestContext.Current.CancellationToken);
                Assert.False(save.IsCompleted);
                File.WriteAllText(file, """{"Version":1,"AdvancedMode":false,"CollapsedPdfGroups":["Series"]}""");
            }
            await save;
            Assert.True(store.Load().AdvancedMode);
            Assert.Equal([PdfReportScope.Series], store.Load().CollapsedPdfGroups);

            // A lock that is never released fails the save like any write error and leaves the file as it was.
            using (new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            { Assert.Throws<IOException>(() => store.SaveCollapsedPdfGroups([])); }
            Assert.Equal([PdfReportScope.Series], store.Load().CollapsedPdfGroups);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task LivePdfSelectionIncludesSeriesReportsAndOnlyTheRequestedCompetition()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-PdfScope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "race.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 12);
            await workspace.CreateAsync(path, new("Synthetic series", "Test location", "Test club", date, date, "FIN", "2026/27"),
                [new("First race", "First", date, Discipline.Slalom, RaceType.Club, 1, 0),
                 new("Second race", "Second", date, Discipline.Slalom, RaceType.Club, 1, 0)]);
            var series = await workspace.ReadAsync();
            var first = series.Competitions.Single(x => x.Values.ShortLabel == "First").Id;
            var second = series.Competitions.Single(x => x.Values.ShortLabel == "Second").Id;
            await workspace.SetPdfLiveForFileAsync(path, $"{series.Id:N}/EventSeriesEntries/0", true);
            await workspace.SetPdfLiveForFileAsync(path, $"{first:N}/CompetitionEntries/0", true);
            var builder = new PdfReportSourceBuilder(new Devices.AlgeDecoderFactory());
            var firstSelection = PdfFactoryViewModel.BuildPdfSelection(await builder.BuildAsync(workspace, first), first);
            var secondSelection = PdfFactoryViewModel.BuildPdfSelection(await builder.BuildAsync(workspace, second), second);
            Assert.Collection(firstSelection.Reports,
                x => Assert.Equal("EventSeriesEntries.pdf", x.FileName),
                x => Assert.Equal("CompetitionEntries.pdf", x.FileName));
            Assert.Equal("EventSeriesEntries.pdf", Assert.Single(secondSelection.Reports).FileName);
            Assert.All(firstSelection.Reports, x => Assert.Null(x.Path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task PdfFactoryWaitsForReportOperationsThenSavesPendingTimingMetadataBeforeGeneration()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-PdfReportFlush-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "race.ost");
            var date = new DateOnly(2026, 12, 12);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Synthetic series", "Levi", "Test club", date, date, "FIN", "2026/27"),
                [new("Synthetic race", "Levi FIS", date, Discipline.Downhill, RaceType.Club, 1, 0)]);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(root), recentSeriesStore: new RecentSeriesStore(root), reportDefaultsStore: new(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync(series.Competitions[0]);
            vm.TimingReport.IsReportBusy = true;
            vm.TimingReport.ReportLevel = 3;
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.False(vm.Navigation.IsPdfFactorySection);
            Assert.True(vm.TimingReport.HasTimingReportEdits);
            Assert.True(vm.Window.IsError);
            vm.TimingReport.IsReportBusy = false;
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.True(vm.Navigation.IsPdfFactorySection);
            Assert.False(vm.TimingReport.HasTimingReportEdits);
            Assert.Equal(3, (await workspace.ReadTimingReportAsync(series.Competitions[0].Id))!.Values.Header.TimingLevel);
            var report = vm.PdfFactory.PdfReports.Single(x => x.Descriptor.Type == PdfReportType.TimingReport);
            Assert.True(report.CanGenerate);
            await report.GenerateCommand.ExecuteAsync(null);
            Assert.Equal("Generated", vm.PdfFactory.PdfReports.Single(x => x.Descriptor.Type == PdfReportType.TimingReport).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task OpenRefereeUsesGeneratedFileBesideSeriesOutsideTemporaryDirectory()
    {
        var root = Path.GetFullPath(Path.Combine("artifacts", "pdf-open-tests", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "synthetic.ost");
            var date = new DateOnly(2026, 12, 12);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            await workspace.CreateAsync(path, new("Synthetic PDF path", "Test slope", "Test club", date, date, "FIN", "2026/27"),
                [new("Synthetic race", "SL1", date, Discipline.Slalom, RaceType.Club, 1, 0)]);
            var opener = new RecordingPdfOpener();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                recentSeriesStore: new(root), pdfOpener: opener);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            var referee = vm.PdfFactory.PdfReports.Single(row => row.Descriptor.Type == PdfReportType.RefereeReport);
            await referee.GenerateCommand.ExecuteAsync(null);
            referee = vm.PdfFactory.PdfReports.Single(row => row.Descriptor.Type == PdfReportType.RefereeReport);
            var expected = Path.GetFullPath(Path.Combine(root, referee.RelativePath));
            Assert.Equal(expected, referee.OutputPath);
            Assert.False(expected.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
            var generated = await File.ReadAllBytesAsync(expected);
            referee.OpenCommand.Execute(null);
            Assert.Equal(expected, Assert.Single(opener.Paths));
            Assert.Equal(generated, await File.ReadAllBytesAsync(opener.Paths[0]));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task PrintProfilePreviewRejectsInvalidMarginsAndRecoversAfterReaderFailure()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var opener = new RecordingPdfOpener { Fail = true };
        using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = "", NewPath = "", BackupPath = "" }, pdfOpener: opener);
        vm.PdfFactory.PdfLeftMargin = 80;
        vm.PdfFactory.PdfRightMargin = 80;
        await vm.PdfFactory.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError);
        Assert.Contains("margins", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(opener.Paths);
        Assert.False(vm.PdfFactory.IsPdfBusy);
        vm.PdfFactory.PdfLeftMargin = 12; vm.PdfFactory.PdfRightMargin = 12;
        await vm.PdfFactory.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError);
        Assert.Contains("default PDF reader", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.PdfFactory.IsPdfBusy);
        opener.Fail = false;
        await vm.PdfFactory.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError);
        Assert.False(vm.PdfFactory.IsPdfBusy);
        Assert.Empty(vm.PdfFactory.PdfReports);
        Assert.False(workspace.IsOpen);
    }
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task UnsavedPdfFactoryShowsSaveInstructionWithoutThrowing()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = "", NewPath = "", BackupPath = "" });
        await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
        Assert.True(vm.Navigation.IsPdfFactorySection);
        Assert.Contains("Save", vm.PdfFactory.PdfSummary, StringComparison.Ordinal);
        Assert.Empty(vm.PdfFactory.PdfReports);
        await vm.PdfFactory.GenerateAllPdfsCommand.ExecuteAsync(null);
        Assert.False(vm.PdfFactory.IsPdfBusy);
    }
    private static void AssertOpenButtonIsUsable(DataGrid grid)
    {
        var open = grid.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Open") && x.IsEffectivelyVisible);
        var cell = open.GetVisualAncestors().OfType<DataGridCell>().First();
        var bar = grid.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Single(x => x.Name == "PART_VerticalScrollbar");
        double Right(Visual visual, Visual within) => visual.TranslatePoint(new(visual.Bounds.Width, 0), within)!.Value.X;
        Assert.True(open.Bounds.Width > 30, "The Open button must have its full width.");
        Assert.True(Right(open, cell) <= cell.Bounds.Width, $"The Open button ends at {Right(open, cell)} in a cell of {cell.Bounds.Width}.");
        var visible = grid.Bounds.Width - (bar.IsVisible ? bar.Bounds.Width : 0);
        Assert.True(Right(open, grid) <= visible, $"The Open button ends at {Right(open, grid)}, outside the visible {visible}.");
    }
    private sealed class RecordingPdfOpener : IPdfOpener
    {
        public List<string> Paths { get; } = [];
        public bool Fail { get; set; }
        public void Open(string path)
        {
            Assert.True(File.Exists(path));
            if (Fail) { throw new InvalidOperationException("Synthetic PDF reader failure"); }
            Paths.Add(path);
        }
    }
}
