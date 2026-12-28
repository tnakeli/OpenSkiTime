using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Tests;

// Regression coverage for the shared UI conventions documented in docs/ux-e2e/UI_AUDIT.md, exercised on every main
// view of the completed synthetic 100-athlete race at the smallest audited window size.
public partial class DesktopWorkflowTests
{
    private static readonly string[] s_actionClasses =
        ["primaryAction", "secondaryAction", "toolbarAction", "dangerAction", "dateAction", "sectionNav", "statusDrop", "activeRace"];

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task EveryMainViewFollowsTheSharedButtonHeaderAndAccentConventions()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-ux-conventions", Guid.NewGuid().ToString("N"));
        var race = new SyntheticRace();
        try
        {
            var outcome = await new FullRaceScenario(race, root).RunAsync();
            Assert.Empty(outcome.Discrepancies);
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(race.PointsListArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = outcome.FilePath, NewPath = outcome.FilePath, BackupPath = outcome.FilePath + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root),
                categoryRulePresetStore: new CategoryRulePresetStore(root), timingPreferencesStore: new TimingPreferencesStore(root),
                reportDefaultsStore: new TimingReportDefaultsStore(root), timingDeviceCache: new FisTimingDeviceCache(root));
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                // Fluent's accent (check boxes, toggles) is the OpenSkiTime accent, not the Windows blue.
                var app = Avalonia.Application.Current!;
                var accent = ((ISolidColorBrush)app.FindResource("AccentBrush")!).Color;
                Assert.Equal(accent, (Color)app.FindResource("SystemAccentColor")!);

                // Without a series, every series-dependent step is disabled, PDF Factory included.
                CaptureDraw(window, null, "");
                Assert.False(window.FindControl<Button>("PdfFactoryButton")!.IsEffectivelyEnabled);

                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                Assert.True(window.FindControl<Button>("PdfFactoryButton")!.IsEffectivelyEnabled);
                var competition = vm.Series.Competitions[0];
                var views = new (string Name, Func<Task> Show)[]
                {
                    ("event series", () => { vm.Navigation.ShowSeriesCommand.Execute(null); return Task.CompletedTask; }),
                    ("competitions", () => { vm.Navigation.ShowCompetitionsCommand.Execute(null); vm.Competitions.SelectedCompetition = competition; return Task.CompletedTask; }),
                    ("competitors", () => { vm.Navigation.ShowCompetitorsCommand.Execute(null); return Task.CompletedTask; }),
                    ("start list run 1", () => vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1))),
                    ("start list run 2", () => vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 2))),
                    ("timing run 1", () => vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1))),
                    ("timing classification", () =>
                    {
                        vm.Timing.SelectTimingBibs([outcome.Run1Order[0].Bib], outcome.Run1Order[0].Bib);
                        vm.Timing.ShowTimingClassificationEditor = true;
                        return Task.CompletedTask;
                    }),
                    ("results", async () => { vm.Timing.ShowTimingClassificationEditor = false; await vm.Navigation.ShowResultsCommand.ExecuteAsync(null); await vm.Results.LoadResultsCommand.ExecuteAsync(null); }),
                    ("timing report", async () => { await vm.TimingReport.ShowTimingReportCommand.ExecuteAsync(null); await vm.TimingReport.SelectReportCompetitionAsync(competition); }),
                    ("pdf factory", () => vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null)),
                    ("settings", () => { vm.Navigation.ShowSettingsCommand.Execute(null); return Task.CompletedTask; }),
                };
                foreach (var (name, show) in views)
                {
                    await show();
                    CaptureDraw(window, null, "");
                    AssertConventions(window, name);
                }

                // Timing: ranking headers fit on one line next to their icons; the classification editor's save is primary.
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                CaptureDraw(window, null, "");
                var timing = window.GetVisualDescendants().OfType<TimingView>().Single();
                var ranking = timing.FindControl<DataGrid>("RankingGrid")!;
                foreach (var column in ranking.Columns.Where(x => x.IsVisible && x.Header is string { Length: > 0 }))
                {
                    var label = column.Header!.ToString()!;
                    Assert.True(column.ActualWidth + 0.5 >= ColumnHeaderControls.RequiredWidth(label),
                        $"Ranking column {label} is {column.ActualWidth}px, needs {ColumnHeaderControls.RequiredWidth(label)}px");
                }
                foreach (var header in ranking.GetVisualDescendants().OfType<TextBlock>().Where(x => x.Text is "RK" or "BIB" or "NAT"))
                { Assert.True(header.Bounds.Height < 20, $"Header {header.Text} wraps ({header.Bounds.Height}px)"); }
                Assert.Equal(3, timing.GetVisualDescendants().OfType<GridSplitter>().Count(x => x.Classes.Contains("paneSplitter") && x.IsEffectivelyVisible));
                Assert.True(ranking.Bounds.Height >= 3 * ranking.RowHeight, "The ranking shows fewer than three rows at 1280×800");
                vm.Timing.ShowTimingClassificationEditor = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("primaryAction", timing.ClassificationDialog!.FindControl<Button>("SaveTimingClassification")!.Classes);
                vm.Timing.ShowTimingClassificationEditor = false;

                // FIS points use the FIS decimal point regardless of the Windows number format.
                var previous = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
                    await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                    Assert.All(vm.Draw.DrawStartListRows.Where(x => x.Entry.Entrant.Points is not null), row =>
                        Assert.Equal(row.Entry.Entrant.Points!.Value.ToString("0.00", CultureInfo.InvariantCulture), row.Points));
                }
                finally { CultureInfo.CurrentCulture = previous; }
            }
            finally { window.Close(); }
            await workspace.CloseAsync();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)) { item.Attributes &= ~FileAttributes.ReadOnly; }
                new DirectoryInfo(root).Attributes &= ~FileAttributes.ReadOnly;
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // Every scroll bar in use is shown at its full width beside the content, not as the thin line Fluent shows until it is hovered.
    private static void AssertScrollBarsAreEasyToFind(Window window, string view)
    {
        var size = (double)Avalonia.Application.Current!.FindResource("ScrollBarSize")!;
        Assert.Equal(16, size);
        var thumb = ((ISolidColorBrush)Avalonia.Application.Current!.FindResource("ScrollThumbBrush")!).Color;
        foreach (var bar in window.GetVisualDescendants().OfType<ScrollBar>().Where(x => x.IsEffectivelyVisible && x.Maximum > x.Minimum))
        {
            var what = $"{view}: {bar.Orientation} scroll bar in {bar.TemplatedParent?.GetType().Name} {(bar.TemplatedParent as Control)?.Name}";
            Assert.True(bar.IsExpanded, what + " hides until it is hovered.");
            Assert.True((bar.Orientation == Orientation.Vertical ? bar.Bounds.Width : bar.Bounds.Height) >= size, what + " is too narrow.");
            var handle = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.True((bar.Orientation == Orientation.Vertical ? handle.Bounds.Width : handle.Bounds.Height) >= size, what + " has a narrow thumb.");
            Assert.True(handle.RenderTransform is null || handle.RenderTransform.Value.IsIdentity, what + " has a scaled-down thumb.");
            Assert.Equal(thumb, Assert.IsType<ISolidColorBrush>(handle.Background, exactMatch: false).Color);
        }
        // The bars take their own space: scrolled to the end, the last column and the last row of a grid lie clear of them.
        foreach (var grid in window.GetVisualDescendants().OfType<DataGrid>().Where(x => x.IsEffectivelyVisible))
        {
            var bars = grid.GetVisualDescendants().OfType<ScrollBar>().Where(x => x.IsEffectivelyVisible && x.Maximum > x.Minimum).ToArray();
            var across = bars.SingleOrDefault(x => x.Orientation == Orientation.Horizontal);
            var down = bars.SingleOrDefault(x => x.Orientation == Orientation.Vertical);
            if (across is not null)
            {
                var columns = grid.Columns.Where(x => x.IsVisible).Sum(x => x.ActualWidth);
                var reach = across.Maximum + grid.Bounds.Width - (down?.Bounds.Width ?? 0);
                Assert.True(columns <= reach + 2.5, $"{view}: {grid.Name} scrolls to {reach} px of its {columns} px of columns.");
                // A filling column gives way to the vertical bar instead of making the grid scroll sideways.
                Assert.False(grid.Columns.Any(x => x.IsVisible && x.Width.IsStar && x.ActualWidth > x.MinWidth + 1), $"{view}: {grid.Name} scrolls sideways although a filling column has room to give.");
            }
            var rows = grid.GetVisualDescendants().OfType<DataGridRowsPresenter>().Single();
            var end = rows.TranslatePoint(new(rows.Bounds.Width, rows.Bounds.Height), grid)!.Value;
            if (down is not null) { Assert.True(end.X <= down.TranslatePoint(default, grid)!.Value.X + 0.5, $"{view}: {grid.Name} has cells under its vertical bar."); }
            if (across is not null) { Assert.True(end.Y <= across.TranslatePoint(default, grid)!.Value.Y + 0.5, $"{view}: {grid.Name} has rows under its horizontal bar."); }
        }
    }

    private static void AssertConventions(Window window, string view)
    {
        AssertScrollBarsAreEasyToFind(window, view);
        Dispatcher.UIThread.RunJobs();
        // Every visible action button of the views uses one of the shared action styles. Excluded: buttons that belong
        // to a control template (date pickers, spinners) and the compact icon/inline buttons that set their own size.
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(x => x.GetType() == typeof(Button) && x.IsEffectivelyVisible && x.TemplatedParent is null
                && !(x.IsSet(Layoutable.MinHeightProperty) && x.MinHeight < 25)
                && x.FindAncestorOfType<DataGridColumnHeader>() is null)
            .ToArray();
        Assert.NotEmpty(buttons);
        foreach (var button in buttons)
        {
            Assert.True(button.Classes.Any(c => s_actionClasses.Contains(c)),
                $"{view}: button '{button.Content}' ({button.Name}) has no shared action style");
        }
        foreach (var tab in window.GetVisualDescendants().OfType<TabItem>().Where(x => x.IsEffectivelyVisible))
        { Assert.True(tab.FontSize <= 16, $"{view}: tab '{tab.Header}' uses {tab.FontSize}px text"); }
    }
}
