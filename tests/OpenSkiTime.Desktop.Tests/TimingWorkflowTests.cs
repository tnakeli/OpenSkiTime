using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private static void SelectTimingSettingsTab(Window window)
    {
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        var tabs = window.GetVisualDescendants().OfType<TabControl>().Single(x => x.Name == "SettingsTabs");
        var tab = tabs.Items.OfType<TabItem>().Single(x => Equals(x.Header, "Timing devices"));
        PressSettingsControl(window, tab);
        Assert.True(tab.IsSelected);
    }

    private static void PressSettingsControl(Window window, Control control)
    {
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        control.BringIntoView(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        // Headless layout does not itself present the scrolled input scene. Advance the same frame a user clicks.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        Assert.InRange(point.X, 0, window.Bounds.Width);
        Assert.InRange(point.Y, 0, window.Bounds.Height);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }

    [AvaloniaFact]
    public async Task ConfiguredIntermediatesBecomeTheRaceCountAndUpdateConnectedTimingWithoutRedrawing()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-intermediate-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Giant slalom", "GS", date, Discipline.GiantSlalom, RaceType.Fis, 2, 0, "1235"), series.Revision);
            var competition = series.Competitions.Single(x => x.Values.ShortLabel == "SL");
            var other = series.Competitions.Single(x => x.Values.ShortLabel == "GS");
            var revision = series.Revision;
            for (var i = 0; i < 12; i++)
            {
                var saved = await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Test club", Gender.Female),
                    competition.Id, true, null, revision);
                revision = (await workspace.SaveDeskRowAsync(saved.Value.Id, saved.Value.Values, other.Id, true, null, saved.Revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(other, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                // An invalid primary configuration (I1 on the start channel) does not start timing and changes nothing.
                UseSimulatorTiming(vm, 0);
                await vm.Timing.StartTimingAsync();
                Assert.False(vm.Timing.IsTimingConnected);
                Assert.Equal(0, Saved(await workspace.ReadAsync(), competition).IntermediateCount);

                // Starting timing saves the configured intermediate to the race; nothing is entered in Competitions.
                UseSimulatorTiming(vm, 2);
                vm.Series.Location = "Unsaved place";
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), competition).IntermediateCount);
                // Only the saved snapshot changes: an unsaved series edit stays on screen.
                Assert.Equal("Unsaved place", vm.Series.Location);
                Assert.True(vm.Timing.IsTimingConnected);
                Assert.Single(vm.Timing.TimingCheckpoints);
                Assert.Single(vm.Timing.TimingRows[0].Result.Splits);
                Assert.True(workspace.Timing!.IsHeld(2));
                Assert.Single(view.FindControl<DataGrid>("RunningGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                Assert.Single(view.FindControl<DataGrid>("TimestampsGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);

                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.False(workspace.Timing.IsHeld(2));

                // Timing switched to another race while capture stays open: that race gets the configured intermediate
                // too, so its I1 impulses are timed rather than ignored. Results and reports see the saved race.
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(other, 1));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.True(vm.Timing.IsTimingConnected);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), other).IntermediateCount);
                Assert.Single(vm.Timing.TimingCheckpoints);
                Assert.Equal(1, vm.Series.Competitions.Single(x => x.Id == other.Id).Values.IntermediateCount);
                Assert.Equal(1, vm.Series.FisCompetitions.Single(x => x.Id == other.Id).Values.IntermediateCount);
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);

                // Fewer intermediates configured: the race already has timing input, so it keeps its intermediate (and
                // splits already timed stay in results); Timing shows only the configured positions and says so.
                vm.Timing.SimulationTime = "12:00:00.0000";
                await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
                await WaitTimingAsync(vm, () => workspace.Timing.Snapshot?.Observations.Count > 0);
                vm.Navigation.ShowCompetitionsCommand.Execute(null);
                vm.TimingSettings.RemoveTimingIntermediateCommand.Execute(null);
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.Contains("keeps 1 intermediate", vm.Window.StatusMessage);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), competition).IntermediateCount);
                Assert.Empty(vm.Timing.TimingCheckpoints);
                Assert.DoesNotContain(view.FindControl<DataGrid>("RunningGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                Assert.DoesNotContain(view.FindControl<DataGrid>("TimestampsGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                await vm.Timing.StopTimingAsync();
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
        static CompetitionValues Saved(SeriesDetails series, CompetitionDetails race) => series.Competitions.Single(x => x.Id == race.Id).Values;
    }

    [AvaloniaFact]
    public async Task TimingWorkspaceCapturesDragAssignmentsReopensAndFeedsRunTwoThroughVisibleCommands()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-timing-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic-M5.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 12; i++)
            {
                var saved = await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456+i}", "FIN", "Synthetic club", Gender.Female),
                    competition.Id, true, null, revision);
                revision = saved.Revision;
            }
            var output = Environment.GetEnvironmentVariable("OPENSKITIME_M5_VISUAL_DIR");
            var dialogs = new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".backup" };
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 800 };
            window.Show();
            var timingButton = window.FindControl<Button>("TimingMenuButton")!;
            timingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.Timing.RefreshTimingMenuCommand.ExecutionTask!;
            await vm.Timing.OpenTimingRunCommand.ExecutionTask!;
            Assert.True(vm.Navigation.IsTimingSection); // the selected race opens without choosing it again in the menu
            Dispatcher.UIThread.RunJobs();
            var menu = Assert.IsType<MenuFlyout>(timingButton.Flyout);
            var raceMenu = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
            Assert.Equal("SL1  ·  ACTIVE", raceMenu.Header);
            Assert.True(raceMenu.IsSubMenuOpen);
            var runMenu = Assert.IsType<MenuItem>(Assert.Single(raceMenu.Items));
            Assert.Equal("Run 1  ·  OPEN", runMenu.Header);
            runMenu.Command!.Execute(runMenu.CommandParameter);
            await vm.Timing.OpenTimingRunCommand.ExecutionTask!;
            menu.Hide();
            Assert.True(vm.Navigation.IsTimingSection);
            Assert.Contains("Run 1", vm.Timing.TimingContext, StringComparison.Ordinal);
            Assert.StartsWith(vm.Window.FileLabel + " — OpenSkiTime ", vm.Window.WindowTitle, StringComparison.Ordinal);
            Assert.Equal(vm.Timing.TimingCompetition!.Values.Name, window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
            CaptureDraw(window, output, "timing-device.png");
            UseSimulatorTiming(vm, 2); // A configured Timy channel must not block a race with no intermediates.
            vm.Timing.FollowTimingOrder = false; // This reference scenario deliberately operates with manual bib selection.
            vm.Navigation.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            await vm.Timing.TimingListeningTask;
            Assert.False(vm.Timing.IsTimingConnected); // Settings only shows signals
            await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.False(vm.Timing.StartInputOn);
            Assert.False(vm.Timing.FinishInputOn);
            Assert.Equal("HOLD · all positions", vm.Timing.TimingHoldSummary);
            CaptureDraw(window, output, "timing-hold.png");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.Timing.StartInputOn); // reopening the current menu does not interrupt live timing
            Assert.True(vm.Timing.FinishInputOn);
            vm.Timing.SelectedTimingRow = vm.Timing.TimingRows[0];
            var firstBib = vm.Timing.SelectedTimingRow.Bib;
            var view = window.FindControl<TimingView>("TimingWorkspace")!;
            view.FindControl<DataGrid>("AtStartGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
            if (vm.Timing.ExpectSelectedCommand.ExecutionTask is { } arming) { await arming; }
            Assert.Equal(firstBib, workspace.Timing!.ArmedStart);
            vm.Timing.SimulationTime = "12:00:00.9999999";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows[0].Status == "On course");
            vm.Navigation.ShowCompetitionsCommand.Execute(null); // saving at once waits for timing to end
            vm.Competitions.NewCompetitionCommand.Execute(null);
            vm.Competitions.CompetitionShortLabel = "SL2";
            vm.Competitions.CompetitionName = "Second slalom";
            vm.Competitions.CompetitionFisCode = "1235";
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, vm.Series.Competitions.Count);
            await vm.Timing.TimingListeningTask;
            Assert.False(vm.Timing.IsTimingConnected); // another view is open
            timingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.Timing.OpenTimingRunCommand.ExecutionTask!;
            Assert.True(vm.Navigation.IsTimingSection);
            Assert.True(vm.Timing.IsTimingConnected);
            Assert.False(vm.Timing.StartInputOn); // returning to Timing starts on HOLD
            Assert.False(vm.Timing.FinishInputOn);
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            (timingButton.Flyout as MenuFlyout)?.Hide();
            vm.Timing.SelectedTimingRow = vm.Timing.TimingRows[1];
            await vm.Timing.ArmStartCommand.ExecuteAsync(null);
            vm.Timing.SimulationTime = "12:00:30.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows[1].Status == "On course");
            vm.Timing.SelectedTimingRow = vm.Timing.TimingRows[0];
            await vm.Timing.ArmFinishCommand.ExecuteAsync(null);
            vm.Timing.SimulationTime = "12:01:02.9999998";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows[0].Status == "Finished");
            Assert.Equal("1:01.99", vm.Timing.TimingRows[0].Time);
            vm.Timing.SimulationTime = "12:01:35.0000";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingObservations.Any(x => x.State == "Unassigned"));
            var unassigned = vm.Timing.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>().Single(x => x.Review.Bib is null);
            Assert.Contains(vm.Timing.TimestampRows[0].Cells, x => x?.Key == unassigned.Key);
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(vm.Timing.TimingRows[1].Bib)!, unassigned.Key);
            Assert.Equal(vm.Timing.TimingRows[1].Bib, vm.Timing.TimestampRows[0].Bib); // latest impulse stays on top after assignment
            Assert.Contains(vm.Timing.TimestampRows[0].Cells, x => x?.Key == unassigned.Key);
            Assert.Equal("1:05.00", vm.Timing.TimingRows[1].Time);
            Assert.Equal("1:01.99", vm.Timing.TimingRows[0].Time);
            // Reassign an occupied finish through the visible drop target. The former
            // owner returns to the course and the recipient's old finish is unassigned.
            var firstFinish = vm.Timing.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>()
                .Single(x => x.Review.Bib == firstBib && x.Channel == 1);
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(vm.Timing.TimingRows[1].Bib)!, firstFinish.Key);
            Assert.Equal("On course", vm.Timing.TimingRows[0].Status);
            Assert.Equal("0:32.99", vm.Timing.TimingRows[1].Time);
            Assert.Contains(vm.Timing.TimestampRows, x => x.Cells.Any(c => c?.Key == unassigned.Key && c.Review.Bib is null));
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(firstBib)!, firstFinish.Key);
            Assert.Equal("On course", vm.Timing.TimingRows[1].Status);
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(vm.Timing.TimingRows[1].Bib)!, unassigned.Key);
            Assert.Equal("1:01.99", vm.Timing.TimingRows[0].Time);
            Assert.Equal("1:05.00", vm.Timing.TimingRows[1].Time);
            vm.Timing.ShowAllTimingObservations = true;
            Assert.Contains(vm.Timing.TimingObservations, x => x.Time == "12:00:00.9999999");
            Assert.Contains(vm.Timing.TimingObservations, x => x.Time == "12:01:02.9999998");
            CaptureDraw(window, output, "timing-live.png");
            window.Width = 980; window.Height = 680;
            CaptureDraw(window, output, "timing-compact.png");
            Assert.True(view.FindControl<DataGrid>("AtStartGrid")!.Bounds.Height > 100);
            for (var i = 2; i < vm.Timing.TimingRows.Count; i++)
            {
                vm.Timing.SelectedTimingRow = vm.Timing.TimingRows[i]; vm.Timing.TimingReason = "Synthetic no start";
                TimingMenu(view, "AtStartGrid", "DNS · did not start"); await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            }
            Assert.True(vm.Timing.IsTimingConnected);
            Assert.True(vm.Timing.CanPrepareNextTimedRun);
            // Preparing Run 2 leaves Timing; opening Run 2 starts it again.
            Click(window, "Prepare Run 2"); await vm.Timing.PrepareNextTimedRunCommand.ExecutionTask!;
            Assert.True(vm.Draw.HasCapturedRunInput);
            Assert.True(vm.Draw.CanPrepareDraw);
            Click(window, "Create start list"); await vm.Draw.PrepareDrawCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, vm.Draw.DrawEntries.Count);
            var second = vm.Draw.DrawRevision!;
            Assert.NotNull(second.SourceTimingVersion);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.Contains("Run 2", vm.Timing.TimingContext, StringComparison.Ordinal);
            Assert.Collection(vm.Timing.AtStartRows.Select(x => x.PreviousRunTime).Order(),
                first => Assert.Equal("1:01.99", first), secondTime => Assert.Equal("1:05.00", secondTime));
            Assert.True(view.FindControl<DataGrid>("AtStartGrid")!.Columns.Single(x => Equals(x.Header, "RUN 1")).IsVisible);
            Assert.True(vm.Timing.IsTimingConnected);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.False(vm.Timing.StartInputOn); // changing runs requires explicit resume
            Assert.False(vm.Timing.FinishInputOn);
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            var bib = vm.Timing.TimingRows[0].Bib;
            vm.Timing.StartBibText = bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await vm.Timing.ArmStartCommand.ExecuteAsync(null);
            vm.Timing.SimulationTime = "13:00:00.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows[0].Status == "On course");
            vm.Timing.FinishBibText = bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await vm.Timing.ArmFinishCommand.ExecuteAsync(null);
            vm.Timing.SimulationTime = "13:01:03.0000";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingRows[0].Status == "Finished");
            Assert.Equal("2:08.00", vm.Timing.TimingRows[0].TotalTime);
            Assert.True(view.FindControl<DataGrid>("RankingGrid")!.Columns.Single(x => Equals(x.Header, "TOTAL")).IsVisible);
            vm.Navigation.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            await vm.Timing.TimingListeningTask; Assert.False(vm.Timing.IsTimingConnected);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            Assert.False(vm.Timing.HasTimingRun);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.Equal("2:08.00", vm.Timing.TimingRows[0].TotalTime);
            window.Width = 1280; window.Height = 800;
            CaptureDraw(window, output, "timing-run2.png");
            window.Close();
        }
        finally
        {
            if (Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-timing-ui") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, true); }
        }
    }

    [AvaloniaFact]
    public async Task ClassificationEditorSavesPostFinishDsqWithOptionalFieldsAndDnf()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-classification-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 12; i++)
            { revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Test club", Gender.Female), competition.Id, true, null, revision)).Revision; }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.Draw.CanPrepareDraw, vm.Draw.DrawEntryIssue + " / " + vm.Window.StatusMessage);
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var timing = workspace.Timing!;
            foreach (var row in timing.Snapshot!.Results)
            { await timing.CorrectAsync(new(OpenSkiTime.Timing.DecisionKind.Time, CompetitorId: row.CompetitorId, Hundredths: 6000 + row.Bib), "Timer", "Synthetic time"); }
            vm.Timing.RefreshTiming();
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                vm.Timing.SelectTimingBibs([1], 1);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var ranking = view.FindControl<DataGrid>("RankingGrid")!;
                Button RankingIcon(string name) => ranking.GetVisualDescendants().OfType<Button>().Single(x => x.Name == name);
                void PressRanking(Button button)
                { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
                PressRanking(RankingIcon("RankingSort_BibText"));
                Assert.Equal(1, vm.Timing.RankingView.OfType<TimingGridRow>().First().Bib);
                PressRanking(RankingIcon("RankingSort_BibText"));
                Assert.Equal(12, vm.Timing.RankingView.OfType<TimingGridRow>().First().Bib);
                Assert.Equal(1, vm.Timing.SelectedTimingRow!.Bib);
                PressRanking(RankingIcon("RankingFilterButton_BibText"));
                var filterPanel = (StackPanel)view.RankingFilterMenu!.Content!;
                filterPanel.Children.OfType<TextBox>().Single().Text = "1";
                PressRanking(filterPanel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(x => Equals(x.Content, "Apply")));
                Assert.Equal([12, 11, 10, 1], vm.Timing.RankingView.OfType<TimingGridRow>().Select(x => x.Bib));
                await timing.CorrectAsync(new(OpenSkiTime.Timing.DecisionKind.Time,
                    CompetitorId: timing.Snapshot!.Results.Single(x => x.Bib == 2).CompetitorId, Hundredths: 6999), "Timer", "Synthetic update during filtering");
                vm.Timing.RefreshTiming();
                Assert.Equal([12, 11, 10, 1], vm.Timing.RankingView.OfType<TimingGridRow>().Select(x => x.Bib));
                PressRanking(RankingIcon("RankingFilterButton_BibText"));
                Assert.Equal(12, vm.Timing.RankingView.OfType<TimingGridRow>().Count());
                PressRanking(RankingIcon("RankingSort_RankedRunTime"));
                Assert.Equal(2, vm.Timing.RankingView.OfType<TimingGridRow>().Last().Bib);
                // Edit classification opens a dialog; the competitor is chosen there by bib or name.
                view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("EditClassificationToggle")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.Timing.ShowTimingClassificationEditor);
                var dialog = Assert.IsType<TimingClassificationDialog>(view.ClassificationDialog);
                Assert.True(dialog.IsVisible);
                Assert.Equal(1, vm.Timing.TimingClassificationTarget!.Bib);
                Assert.False(vm.Timing.ChooseTimingClassificationCompetitor("99"));
                Assert.True(vm.Window.IsError);
                Assert.Equal(1, vm.Timing.TimingClassificationTarget!.Bib); // a failed lookup keeps the chosen competitor
                Assert.False(vm.Timing.ChooseTimingClassificationCompetitor("athlete")); // every competitor matches
                Assert.True(vm.Timing.ChooseTimingClassificationCompetitor("test03"));
                Assert.Equal("TEST03", vm.Timing.TimingClassificationTarget!.Surname);
                Assert.Equal(vm.Timing.TimingClassificationTarget.Bib, vm.Timing.SelectedTimingRow!.Bib);
                Assert.True(vm.Timing.ChooseTimingClassificationCompetitor("1 · TEST00 Athlete"));
                Assert.Equal(1, vm.Timing.SelectedTimingRow!.Bib);
                vm.Timing.TimingClassification = "DSQ";
                vm.Timing.TimingDsqGate = "18"; vm.Timing.TimingDsqReason = "629.3"; vm.Timing.TimingDsqJudge = "Synthetic judge";
                Dispatcher.UIThread.RunJobs();
                var save = dialog.FindControl<Button>("SaveTimingClassification")!;
                Assert.Same(vm.Timing.SaveTimingClassificationCommand, save.Command);
                Assert.True(save.IsEffectivelyEnabled);
                save.Command!.Execute(save.CommandParameter);
                await vm.Timing.SaveTimingClassificationCommand.ExecutionTask!;
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                var dsq = timing.Snapshot!.Results.Single(x => x.Bib == 1);
                Assert.Equal(OpenSkiTime.Timing.TimingStatus.DSQ, dsq.Status);
                Assert.Equal(18, dsq.Disqualification!.Gate);
                Assert.Equal("Synthetic judge", dsq.Disqualification.Judge);
                Assert.Contains("Gate 18", vm.Timing.TimingHistory[0].Summary, StringComparison.Ordinal);
                Assert.Equal(1, vm.Timing.SelectedTimingRow!.Bib);
                Assert.Same(dialog, view.ClassificationDialog); // stays open for the next competitor

                vm.Timing.SelectTimingBibs([2], 2);
                Assert.Equal("", vm.Timing.TimingDsqGate);
                vm.Timing.TimingClassification = "DSQ";
                await vm.Timing.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Null(timing.Snapshot.Results.Single(x => x.Bib == 2).Disqualification!.Gate);
                vm.Timing.TimingClassification = "DNF";
                await vm.Timing.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.Equal(OpenSkiTime.Timing.TimingStatus.DNF, timing.Snapshot.Results.Single(x => x.Bib == 2).Status);
                Assert.Null(timing.Snapshot.Results.Single(x => x.Bib == 2).Disqualification);
                vm.Timing.TimingClassification = "Clear";
                await vm.Timing.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.Equal(6999, timing.Snapshot.Results.Single(x => x.Bib == 2).Hundredths);
                // Forerunner dialog: drag a row onto the upper half of another to start it earlier; Cancel keeps the saved order.
                vm.Timing.ShowForerunnerEditor = true;
                vm.Timing.AddTimingForerunnerCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var forerunnerDialog = view.ForerunnerDialog!;
                forerunnerDialog.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var forerunnerRows = forerunnerDialog.FindControl<DataGrid>("ForerunnersGrid")!.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(x => x.Bounds.Height > 0).ToArray();
                var rowA = forerunnerRows.Single(x => x.DataContext is ForerunnerEditor { Letter: "A" });
                using (var runnerData = TimingForerunnerDialog.CreateRunnerDragData(vm.Timing.TimingForerunners.Single(x => x.Letter == "B")))
                {
                    var overA = new DragEventArgs(DragDrop.DragOverEvent, runnerData, rowA, new Avalonia.Point(4, 2), KeyModifiers.None) { Source = rowA };
                    rowA.RaiseEvent(overA);
                    Assert.Equal(DragDropEffects.Move, overA.DragEffects);
                    Assert.Contains("timingDropAbove", rowA.Classes);
                    rowA.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, runnerData, rowA, new Avalonia.Point(4, 2), KeyModifiers.None) { Source = rowA });
                }
                Assert.Equal(["B", "A"], vm.Timing.TimingForerunners.Select(x => x.Letter));
                Assert.DoesNotContain("timingDropAbove", rowA.Classes);
                await vm.Timing.CancelTimingForerunnersCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(view.ForerunnerDialog);
                Assert.Empty(vm.Timing.TimingForerunners);

                // Closing the dialog clears the editor state; clearing the state closes the dialog.
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.False(vm.Timing.ShowTimingClassificationEditor);
                Assert.Null(view.ClassificationDialog);
                vm.Timing.ShowTimingClassificationEditor = true;
                Dispatcher.UIThread.RunJobs();
                var reopened = view.ClassificationDialog!;
                vm.Timing.ShowTimingClassificationEditor = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Null(view.ClassificationDialog);
                Assert.False(reopened.IsVisible);
                var listId = timing.ListId!.Value;
                await workspace.OpenAsync(file);
                await workspace.Timing!.SelectRunAsync(listId);
                Assert.Equal("629.3", workspace.Timing.Snapshot!.Results.Single(x => x.Bib == 1).Disqualification!.Reason);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task WaitTimingAsync(DesktopViewModels vm, Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        do { await Task.Delay(10, timeout.Token); vm.Timing.RefreshTiming(); Dispatcher.UIThread.RunJobs(); } while (!condition());
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
    }
}
