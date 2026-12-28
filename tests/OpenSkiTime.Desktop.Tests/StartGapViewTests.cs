using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // At start, with Details on, each starter of a later run is compared with the one before them by the total of every run before.
    [AvaloniaFact]
    public async Task AtStartShowsTheGapToThePrecedingStarterWithDetailsFromRun2On()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-start-gap", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "synthetic.ost");
            var date = new DateOnly(2026, 10, 3);
            var at = DateTimeOffset.UnixEpoch;
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var race = new CompetitionValues("Three runs", "SL", date, Discipline.Slalom, RaceType.Club, 3, 0);
            var series = await workspace.CreateAsync(file, new("Synthetic", "Test slope", "Club", date, date, "FIN", "2026/27"), [race]);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            var entrants = new List<DrawEntrant>();
            for (var i = 0; i < 6; i++)
            {
                var athlete = new CompetitorValues("GAP" + i, "Racer", 2010, null, null, "Club", Gender.Female);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, null, "All"));
            }
            var setup = new StartOrderSetup([new("All", ["All"], new(), new(LaterRunKind.SameOrder), "a")]);
            async Task<StartListRevision> SaveAsync(StartListPlan plan)
            {
                var lists = await workspace.SaveStartListAsync(new(plan, revision, "Test", "Draw", at));
                var list = lists.Revisions.Single(x => x.Plan.RunNumber == plan.RunNumber);
                if (plan.RunNumber < 3) { lists = await workspace.MarkRunStartedAsync(list.Id, lists.SeriesRevision, "Test", at); }
                revision = lists.SeriesRevision;
                return lists.Revisions.Single(x => x.Plan.RunNumber == plan.RunNumber);
            }
            static RunFinish[] Results(StartListRevision list, params long?[] times) => list.Plan.Entries.OrderBy(x => x.Position)
                .Select((x, i) => new RunFinish(x.Entrant.CompetitorId, times[i] is null ? FinishStatus.DNF : FinishStatus.Finished, times[i])).ToArray();
            var first = await SaveAsync(FlexStartOrder.FirstRun(competition.Id, race, null, entrants, PointsListSource.None, new(), setup));
            var second = await SaveAsync(FlexStartOrder.LaterRun(first, Results(first, 6000, 6100, 6100, null, 6000, 6000), setup));
            await SaveAsync(FlexStartOrder.LaterRun(second, Results(second, 6000, 5850, 5850, 6000, 6000, 606234), setup));

            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 3));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            try
            {
                var gap = window.FindControl<TimingView>("TimingWorkspace")!.FindControl<DataGrid>("AtStartGrid")!.Columns.Single(x => Equals(x.Header, "GAP"));
                string[] Gaps() => vm.Timing.AtStartRows.Reverse().Select(x => x.StartGapText).ToArray();
                Assert.False(vm.Timing.ShowTimingDetails);
                Assert.False(gap.IsVisible);
                vm.Timing.ShowTimingDetails = true;
                Assert.True(gap.IsVisible);
                Assert.Equal(["", "-0.50", "0.00", "", "", "+100:02.34"], Gaps());
                // A long difference is shown in full.
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var shown = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == "+100:02.34");
                using (var text = new Avalonia.Media.TextFormatting.TextLayout(shown.Text!, new(shown.FontFamily, shown.FontStyle, shown.FontWeight), shown.FontSize, null))
                { Assert.True(shown.Bounds.Width - shown.Padding.Left - shown.Padding.Right >= text.Width - 0.5, $"{shown.Bounds.Width} px for {text.Width} px"); }
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "timing-start-gap.png");
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
                Assert.Equal(["", "+1.00", "0.00", "", "", "0.00"], Gaps());
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.False(gap.IsVisible);
                Assert.All(Gaps(), Assert.Empty);
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 3));
                Assert.True(gap.IsVisible);
                vm.Timing.ShowTimingDetails = false;
                Assert.False(gap.IsVisible);
                await vm.Timing.TimingDetailsSaving;
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }
}
