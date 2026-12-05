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
            using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" }, recentSeriesStore: new RecentSeriesStore(root), pdfOpener: opener);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 820 };
            window.Show();
            var navigation = window.FindControl<Button>("PdfFactoryButton")!;
            PressSettingsControl(window, navigation);
            await vm.ShowPdfFactoryCommand.ExecutionTask!;
            for (var attempt = 0; attempt < 100 && navigation.Flyout is not MenuFlyout { IsOpen: true }; attempt++)
            { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            var competitionMenu = Assert.IsType<MenuFlyout>(navigation.Flyout);
            Assert.True(competitionMenu.IsOpen);
            var clubChoice = Assert.Single(competitionMenu.Items.OfType<MenuItem>());
            Assert.Equal("Levi FIS  ·  ACTIVE", clubChoice.Header);
            Assert.Same(vm.SelectActiveCompetitionCommand, clubChoice.Command);
            competitionMenu.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsPdfFactorySection);
            Assert.False(vm.IsFormSection);
            // Club race: entries (7), start list and referee report per run (6), Results and Timing Report; the FIS penalty and official results do not apply.
            Assert.Equal(15, vm.PdfReports.Count);
            Assert.Contains(vm.PdfReports, x => x.Descriptor.Type == PdfReportType.ClassResults);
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
            Assert.Equal(vm.PdfReports.Count, grid.CollectionView.Cast<object>().Count());
            // A row whose filtered value changes is filtered again.
            Assert.All(vm.PdfReports, x => Assert.False(x.Live));
            GridColumnFilters.SetFilter(grid, "Live", "Yes");
            Assert.Empty(grid.CollectionView.Cast<object>());
            vm.PdfReports[0].Live = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([vm.PdfReports[0]], grid.CollectionView.Cast<PdfFactoryRow>());
            vm.PdfReports[0].Live = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(grid.CollectionView.Cast<object>());
            GridColumnFilters.SetFilter(grid, "Live", "");
            var sortName = grid.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "GridSort_Name");
            sortName.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var sortedNames = grid.CollectionView.Cast<PdfFactoryRow>().Select(x => x.Name).ToArray();
            Assert.Equal(sortedNames.Order(StringComparer.CurrentCulture), sortedNames);
            Assert.Equal("↑", Assert.IsType<TextBlock>(sortName.Content).Text);
            sortName.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            sortedNames = grid.CollectionView.Cast<PdfFactoryRow>().Select(x => x.Name).ToArray();
            Assert.Equal(sortedNames.OrderDescending(StringComparer.CurrentCulture), sortedNames);
            Assert.Equal("↓", Assert.IsType<TextBlock>(sortName.Content).Text);
            // Every visit starts in the logical report order again.
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsPdfFactorySection);
            Assert.Equal(vm.PdfReports, grid.CollectionView.Cast<PdfFactoryRow>());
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
            Assert.Same(vm.PreviewPdfProfileCommand, preview.Command);
            vm.PdfTopMargin = 28;
            vm.PdfBottomMargin = 25;
            vm.PdfLeftMargin = 18;
            vm.PdfRightMargin = 22;
            var settingsBeforePreview = await workspace.ReadPdfFactoryAsync();
            var seriesBeforePreview = await workspace.ReadAsync();
            await vm.PreviewPdfProfileCommand.ExecuteAsync(null);
            Assert.False(vm.IsError);
            Assert.False(vm.IsPdfBusy);
            var previewPath = Assert.Single(opener.Paths);
            Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(previewPath) + Path.DirectorySeparatorChar);
            Assert.Equal(settingsBeforePreview.Profile, (await workspace.ReadPdfFactoryAsync()).Profile);
            Assert.Empty((await workspace.ReadPdfFactoryAsync()).Reports);
            Assert.Equal(seriesBeforePreview.Revision, (await workspace.ReadAsync()).Revision);
            Assert.Equal(28, vm.PdfTopMargin);
            opener.Paths.Clear();
            vm.PdfTopMargin = 15; vm.PdfBottomMargin = 15; vm.PdfLeftMargin = 12; vm.PdfRightMargin = 12;
            profile.IsExpanded = false;
            Assert.Equal(3, vm.PdfReports.Count(x => x.Descriptor.Type == PdfReportType.RefereeReport));
            Assert.All(vm.PdfReports.Where(x => x.Descriptor.Type == PdfReportType.StartList), x => Assert.False(x.CanGenerate));
            var entry = vm.PdfReports[0];
            Assert.False(entry.Live);
            var checkbox = grid.GetVisualDescendants().OfType<CheckBox>().Single(x => ReferenceEquals(x.DataContext, entry));
            PressSettingsControl(window, checkbox);
            await entry.ToggleLiveCommand.ExecutionTask!;
            Assert.True(entry.Live);
            Assert.True(checkbox.IsChecked);
            Assert.Equal("Generate this report to share it.", entry.LiveStatus);
            Assert.False(File.Exists(entry.OutputPath));
            Assert.Equal(entry.Descriptor.Id, Assert.Single((await workspace.ReadPdfFactoryAsync()).LiveReports));
            await entry.GenerateCommand.ExecuteAsync(null);
            Assert.Equal("Generated", vm.PdfReports[0].Status);
            Assert.True(vm.PdfReports[0].Live);
            vm.PdfReports[0].OpenCommand.Execute(null);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, entry.RelativePath)), Assert.Single(opener.Paths));
            var current = await workspace.ReadAsync();
            await workspace.SaveSeriesAsync(current.Values with { Organizer = "Edited club" }, current.Revision);
            vm.ShowSeriesCommand.Execute(null);
            await workspace.SavePrintProfileAsync(new(TopMm: 20));
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.Equal(20, vm.PdfTopMargin);
            Assert.Equal("Outdated", vm.PdfReports[0].Status);
            Assert.Equal("Open old", vm.PdfReports[0].OpenLabel);
            Assert.True(vm.PdfReports[0].Live);
            Assert.True(vm.PdfReports[0].CanOpen);
            await vm.PdfReports[0].GenerateCommand.ExecuteAsync(null);
            Assert.Equal("Generated", vm.PdfReports[0].Status);
            vm.PdfTopMargin = 25;
            await vm.SavePdfProfileCommand.ExecuteAsync(null);
            Assert.Equal(25, (await workspace.ReadPdfFactoryAsync()).Profile.TopMm);
            Assert.Equal("Outdated", vm.PdfReports[0].Status);
            await vm.GenerateAllPdfsCommand.ExecuteAsync(null);
            Assert.Contains("10 report(s) generated", vm.PdfSummary, StringComparison.Ordinal);
            Assert.Contains("5 unavailable skipped", vm.PdfSummary, StringComparison.Ordinal);
            Assert.False(vm.IsPdfBusy);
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
            var firstSelection = MainViewModel.BuildPdfSelection(await builder.BuildAsync(workspace, first), first);
            var secondSelection = MainViewModel.BuildPdfSelection(await builder.BuildAsync(workspace, second), second);
            Assert.Collection(firstSelection.Reports,
                x => Assert.Equal("EventSeriesEntries.pdf", x.FileName),
                x => Assert.Equal("CompetitionEntries.pdf", x.FileName));
            Assert.Equal("EventSeriesEntries.pdf", Assert.Single(secondSelection.Reports).FileName);
            Assert.All(firstSelection.Reports, x => Assert.Null(x.Path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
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
            using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(root), recentSeriesStore: new RecentSeriesStore(root), reportDefaultsStore: new(root));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.SelectReportCompetitionAsync(series.Competitions[0]);
            vm.IsReportBusy = true;
            vm.ReportLevel = 3;
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.False(vm.IsPdfFactorySection);
            Assert.True(vm.HasTimingReportEdits);
            Assert.True(vm.IsError);
            vm.IsReportBusy = false;
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.True(vm.IsPdfFactorySection);
            Assert.False(vm.HasTimingReportEdits);
            Assert.Equal(3, (await workspace.ReadTimingReportAsync(series.Competitions[0].Id))!.Values.Header.TimingLevel);
            var report = vm.PdfReports.Single(x => x.Descriptor.Type == PdfReportType.TimingReport);
            Assert.True(report.CanGenerate);
            await report.GenerateCommand.ExecuteAsync(null);
            Assert.Equal("Generated", vm.PdfReports.Single(x => x.Descriptor.Type == PdfReportType.TimingReport).Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    [AvaloniaFact]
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
            using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                recentSeriesStore: new(root), pdfOpener: opener);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            var referee = vm.PdfReports.Single(row => row.Descriptor.Type == PdfReportType.RefereeReport);
            await referee.GenerateCommand.ExecuteAsync(null);
            referee = vm.PdfReports.Single(row => row.Descriptor.Type == PdfReportType.RefereeReport);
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
    public async Task PrintProfilePreviewRejectsInvalidMarginsAndRecoversAfterReaderFailure()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var opener = new RecordingPdfOpener { Fail = true };
        using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = "", NewPath = "", BackupPath = "" }, pdfOpener: opener);
        vm.PdfLeftMargin = 80;
        vm.PdfRightMargin = 80;
        await vm.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.True(vm.IsError);
        Assert.Contains("margins", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Empty(opener.Paths);
        Assert.False(vm.IsPdfBusy);
        vm.PdfLeftMargin = 12; vm.PdfRightMargin = 12;
        await vm.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.True(vm.IsError);
        Assert.Contains("default PDF reader", vm.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.IsPdfBusy);
        opener.Fail = false;
        await vm.PreviewPdfProfileCommand.ExecuteAsync(null);
        Assert.False(vm.IsError);
        Assert.False(vm.IsPdfBusy);
        Assert.Empty(vm.PdfReports);
        Assert.False(workspace.IsOpen);
    }
    [AvaloniaFact]
    public async Task UnsavedPdfFactoryShowsSaveInstructionWithoutThrowing()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = "", NewPath = "", BackupPath = "" });
        await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
        Assert.True(vm.IsPdfFactorySection);
        Assert.Contains("Save", vm.PdfSummary, StringComparison.Ordinal);
        Assert.Empty(vm.PdfReports);
        await vm.GenerateAllPdfsCommand.ExecuteAsync(null);
        Assert.False(vm.IsPdfBusy);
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
