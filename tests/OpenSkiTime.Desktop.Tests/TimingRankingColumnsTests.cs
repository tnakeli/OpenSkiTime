using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // The ranking names the current run, shows each intermediate with its rank in this run and, in Run 2, the Run 1 time
    // with the Run 1 rank. Equal times share a rank (competition ranking, as the RK column).
    [AvaloniaFact]
    public async Task RankingShowsCurrentRunIntermediateAndPreviousRunTimesWithSharedRanks()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-ranking-columns", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 1, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 6; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Test club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, Width = 1366, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                var ranking = view.FindControl<DataGrid>("RankingGrid")!;
                UseSimulatorTiming(vm, 2);
                await vm.Timing.StartTimingAsync();
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                async Task Resume()
                {
                    foreach (var channel in new[] { "start", "finish", "intermediate:1" }) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync(channel); }
                }
                async Task Race(int bib, string start, string intermediate, string finish)
                {
                    vm.Timing.StartBibText = bib.ToString(CultureInfo.InvariantCulture); await vm.Timing.ArmStartCommand.ExecuteAsync(null);
                    vm.Timing.SimulationTime = start; await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
                    await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Any(x => x.Bib == bib));
                    vm.Timing.SimulationTime = intermediate; await vm.Timing.SimulatePulseCommand.ExecuteAsync("intermediate:1");
                    await WaitTimingAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).HasSplits);
                    vm.Timing.FinishBibText = bib.ToString(CultureInfo.InvariantCulture); await vm.Timing.ArmFinishCommand.ExecuteAsync(null);
                    vm.Timing.SimulationTime = finish; await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
                    await WaitTimingAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "Finished");
                }
                TimingGridRow Ranked(int bib) => vm.Timing.RankingRows.Single(x => x.Bib == bib);
                string[] HeaderTexts()
                {
                    window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                    return ranking.GetVisualDescendants().OfType<DataGridColumnHeader>().Where(x => x.IsVisible)
                        .SelectMany(x => x.GetVisualDescendants().OfType<TextBlock>()).Select(x => x.Text ?? "").ToArray();
                }

                await Resume();
                var a = vm.Timing.TimingRows[0].Bib; var b = vm.Timing.TimingRows[1].Bib; var c = vm.Timing.TimingRows[2].Bib; var d = vm.Timing.TimingRows[3].Bib;
                await Race(a, "12:00:00.0000", "12:00:20.0000", "12:01:00.0000");
                await Race(b, "12:02:00.0000", "12:02:20.0000", "12:03:01.0000");
                await Race(c, "12:04:00.0000", "12:04:19.5000", "12:05:00.0000");
                await Race(d, "12:06:00.0000", "12:06:21.0000", "12:07:02.0000");
                Assert.Equal([(1, Math.Max(a, c)), (1, Math.Min(a, c)), (3, b), (4, d)], vm.Timing.RankingRows.Select(x => (x.DisplayRank!.Value, x.Bib)));
                Assert.Equal("0:20.00 (2)", Assert.Single(Ranked(a).RankedIntermediates));
                Assert.Equal("0:20.00 (2)", Assert.Single(Ranked(b).RankedIntermediates));
                Assert.Equal("0:19.50 (1)", Assert.Single(Ranked(c).RankedIntermediates));
                Assert.Equal("0:21.00 (4)", Assert.Single(Ranked(d).RankedIntermediates));
                Assert.Equal("1:00.00", Ranked(a).DisplayTime);
                // Without Details the run column gives only the rank, and nation and club are hidden.
                Assert.False(vm.Timing.ShowTimingDetails);
                Assert.Equal("1:01.00 (3)", Ranked(b).RankedRunTime);
                Assert.All(ranking.Columns.Where(x => x.Header is "NAT" or "CLUB"), x => Assert.False(x.IsVisible));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var narrow = ranking.Columns.Single(x => x.Tag is "runTime").ActualWidth;
                // With Details the run column gives the rank in the run and the gap to the fastest, in a wider column. The
                // selected competitor stays selected, also when nobody is selected.
                vm.Timing.SelectedTimingRow = vm.Timing.TimingRows.Single(x => x.Bib == b);
                vm.Timing.ShowTimingDetails = true;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(b, vm.Timing.SelectedTimingRow?.Bib);
                Assert.All(ranking.Columns.Where(x => x.Header is "NAT" or "CLUB"), x => Assert.True(x.IsVisible));
                Assert.True(ranking.Columns.Single(x => x.Tag is "runTime").ActualWidth > narrow + 30);
                Assert.Equal([b], ranking.SelectedItems.OfType<TimingGridRow>().Select(x => x.Bib));
                // A sort by a column that Details hides goes with it, so the order is never one the operator cannot see.
                var clubSort = ranking.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "RankingSort_Result.Entry.Entrant.Athlete.Club");
                clubSort.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
                Assert.NotEmpty(vm.Timing.RankingView.SortDescriptions);
                var onCourse = vm.Timing.OnCourseRows.ToArray();
                vm.Timing.SelectTimingBibs([], null);
                vm.Timing.ShowTimingDetails = false; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Empty(vm.Timing.RankingView.SortDescriptions);
                Assert.Empty(vm.Timing.SelectedTimingBibs); Assert.Empty(ranking.SelectedItems);
                // Only the ranked rows change; the other panes keep their rows.
                Assert.Equal(onCourse, vm.Timing.OnCourseRows);
                Assert.Equal(narrow, ranking.Columns.Single(x => x.Tag is "runTime").ActualWidth, 1);
                vm.Timing.ShowTimingDetails = true; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Empty(vm.Timing.SelectedTimingBibs); Assert.Empty(ranking.SelectedItems);
                await vm.Timing.TimingDetailsSaving;
                Assert.True(new UiPreferencesStore().Load().TimingDetails);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal("1:00.00 (1)", Ranked(a).RankedRunTime);
                Assert.Equal("1:01.00 (3, +1.00)", Ranked(b).RankedRunTime);
                Assert.Equal("1:02.00 (4, +2.00)", Ranked(d).RankedRunTime);
                Assert.Contains(ranking.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "1:01.00 (3, +1.00)");
                var interm = ranking.Columns.Single(x => x.Tag is "intermediate");
                Assert.True(interm.IsVisible);
                // A width the operator gives a column stays when Details changes and its content does not.
                interm.Width = new DataGridLength(180);
                vm.Timing.ShowTimingDetails = false; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                vm.Timing.ShowTimingDetails = true; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(180, interm.Width.Value);
                Assert.Equal("INTERM 1", interm.Header);
                Assert.Equal("RUN 1", ranking.Columns.Single(x => x.Tag is "runTime").Header);
                Assert.False(ranking.Columns.Single(x => x.Tag is "previousRun").IsVisible);
                Assert.DoesNotContain(ranking.Columns, x => x.Header is string text && text.Contains("STATE", StringComparison.Ordinal));
                Assert.Contains("RUN 1", HeaderTexts());
                Assert.Contains("INTERM 1", HeaderTexts());
                Assert.Contains(ranking.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "0:19.50 (1)");
                // In the narrowest window a click on Details reaches Details, never a clock control drawn over it.
                window.Width = 980; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var detailsButton = view.FindControl<ToggleButton>("TimingDetailsButton")!;
                var clocks = detailsButton.GetVisualAncestors().OfType<DockPanel>().First().Children.OfType<WrapPanel>().Single();
                Assert.True(clocks.ClipToBounds);
                var clocksRight = clocks.TranslatePoint(new Point(clocks.Bounds.Width, 0), view)!.Value.X;
                Assert.True(clocksRight <= detailsButton.TranslatePoint(new Point(0, 0), view)!.Value.X + 0.5);
                // The clock controls wrap inside that space instead of being cut off.
                Assert.All(clocks.GetVisualDescendants().OfType<ToggleButton>().Where(x => x.IsEffectivelyVisible),
                    x => Assert.True(x.TranslatePoint(new Point(x.Bounds.Width, 0), clocks)!.Value.X <= clocks.Bounds.Width + 0.5, x.Content?.ToString()));
                window.Width = 1366; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                // The new intermediate column has the same sort controls as the fixed columns; it sorts by time, not text.
                var sort = ranking.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "RankingSort_RankedIntermediates[0]");
                sort.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
                Assert.Equal(c, vm.Timing.RankingView.OfType<TimingGridRow>().First().Bib);
                Assert.Equal(d, vm.Timing.RankingView.OfType<TimingGridRow>().Last(x => x.Result.Splits.Any(s => s.Hundredths is not null)).Bib);

                foreach (var row in vm.Timing.TimingRows.Where(x => x.Result.Status == Timing.TimingStatus.Ready).ToArray())
                {
                    vm.Timing.SelectedTimingRow = row; vm.Timing.TimingReason = "Synthetic no start";
                    await vm.Timing.ClassifyTimingCommand.ExecuteAsync("DNS");
                }
                Assert.True(vm.Timing.CanPrepareNextTimedRun);
                await vm.Timing.PrepareNextTimedRunCommand.ExecuteAsync(null);
                await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await Resume();
                await Race(c, "13:00:00.0000", "13:00:21.0000", "13:01:01.0000");
                await Race(a, "13:02:00.0000", "13:02:21.0000", "13:03:00.5000");
                // Run 2 ranks by total; Run 1 and the intermediate keep their own ranks, shared on equal times.
                Assert.Equal([(1, a), (2, c)], vm.Timing.RankingRows.Where(x => x.DisplayRank is not null).Select(x => (x.DisplayRank!.Value, x.Bib)));
                Assert.Equal("1:00.00 (1)", Ranked(a).PreviousRunRanked);
                Assert.Equal("1:00.00 (1)", Ranked(c).PreviousRunRanked);
                Assert.Equal("0:21.00 (1)", Assert.Single(Ranked(a).RankedIntermediates));
                Assert.Equal("0:21.00 (1)", Assert.Single(Ranked(c).RankedIntermediates));
                Assert.Equal("1:00.50", Ranked(a).DisplayTime);
                Assert.Equal("1:00.50 (1)", Ranked(a).RankedRunTime);
                Assert.Equal("1:01.00 (2, +0.50)", Ranked(c).RankedRunTime);
                // TOTAL: the gap to the best total, without a rank.
                Assert.Equal("2:00.50", Ranked(a).RankedTotalTime);
                Assert.Equal("2:01.00 (+0.50)", Ranked(c).RankedTotalTime);
                var previous = ranking.Columns.Single(x => x.Tag is "previousRun");
                Assert.True(previous.IsVisible);
                Assert.Equal("RUN 1", previous.Header);
                Assert.Equal("RUN 2", ranking.Columns.Single(x => x.Tag is "runTime").Header);
                Assert.True(ranking.Columns.IndexOf(previous) < ranking.Columns.IndexOf(interm));
                Assert.True(ranking.Columns.IndexOf(interm) < ranking.Columns.IndexOf(ranking.Columns.Single(x => x.Tag is "runTime")));
                Assert.Contains("RUN 2", HeaderTexts());
                Assert.Contains("RUN 1", HeaderTexts());
                Assert.Contains(ranking.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "1:00.00 (1)");
            }
            finally
            {
                if (workspace.Timing?.IsActive == true) { await vm.Timing.StopTimingAsync(); }
                window.Close();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(20, "+0.20")]
    [InlineData(5999, "+59.99")]
    [InlineData(6234, "+1:02.34")]
    public void GapsAreHundredthsWithMinutesFromOneMinute(long hundredths, string expected)
        => Assert.Equal(expected, TimingGridRow.Gap(hundredths));

    [Fact]
    public void RankedIntermediateKeepsTheManualMarkBeforeTheRank()
    {
        var result = new TimingResult(null!, TimingStatus.OnCourse, null, null, "start", null, "")
        { Splits = [new(1, "manual:1", 2000, "") { Manual = true }, new(2, "device", 4000, "")] };
        var row = new TimingGridRow(result, null, null) { IntermediateRanks = [2, 1] };
        Assert.Equal(["0:20.00 m (2)", "0:40.00 (1)"], row.RankedIntermediates);
    }
}
