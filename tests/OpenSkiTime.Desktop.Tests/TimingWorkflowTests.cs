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
            using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(other, 1));
            await vm.PrepareDrawCommand.ExecuteAsync(null);
            await vm.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.PrepareDrawCommand.ExecuteAsync(null);
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.IsError, vm.StatusMessage);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                // An invalid primary configuration (I1 on the start channel) does not start timing and changes nothing.
                UseSimulatorTiming(vm, 0);
                await vm.StartTimingAsync();
                Assert.False(vm.IsTimingConnected);
                Assert.Equal(0, Saved(await workspace.ReadAsync(), competition).IntermediateCount);

                // Starting timing saves the configured intermediate to the race; nothing is entered in Competitions.
                UseSimulatorTiming(vm, 2);
                vm.Location = "Unsaved place";
                await vm.StartTimingAsync();
                Assert.True(vm.IsTimingConnected);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), competition).IntermediateCount);
                // Only the saved snapshot changes: an unsaved series edit stays on screen.
                Assert.Equal("Unsaved place", vm.Location);
                Assert.True(vm.IsTimingConnected);
                Assert.Single(vm.TimingCheckpoints);
                Assert.Single(vm.TimingRows[0].Result.Splits);
                Assert.True(workspace.Timing!.IsHeld(2));
                Assert.Single(view.FindControl<DataGrid>("RunningGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                Assert.Single(view.FindControl<DataGrid>("TimestampsGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);

                await vm.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
                Assert.False(vm.IsError, vm.StatusMessage);
                Assert.False(workspace.Timing.IsHeld(2));

                // Timing switched to another race while capture stays open: that race gets the configured intermediate
                // too, so its I1 impulses are timed rather than ignored. Results and reports see the saved race.
                await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(other, 1));
                Assert.False(vm.IsError, vm.StatusMessage);
                Assert.True(vm.IsTimingConnected);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), other).IntermediateCount);
                Assert.Single(vm.TimingCheckpoints);
                Assert.Equal(1, vm.Competitions.Single(x => x.Id == other.Id).Values.IntermediateCount);
                Assert.Equal(1, vm.FisCompetitions.Single(x => x.Id == other.Id).Values.IntermediateCount);
                await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.False(vm.IsError, vm.StatusMessage);

                // Fewer intermediates configured: the race already has timing input, so it keeps its intermediate (and
                // splits already timed stay in results); Timing shows only the configured positions and says so.
                vm.SimulationTime = "12:00:00.0000";
                await vm.SimulatePulseCommand.ExecuteAsync("start");
                await WaitTimingAsync(vm, () => workspace.Timing.Snapshot?.Observations.Count > 0);
                vm.ShowCompetitionsCommand.Execute(null);
                vm.RemoveTimingIntermediateCommand.Execute(null);
                await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                Assert.Contains("keeps 1 intermediate", vm.StatusMessage);
                Assert.Equal(1, Saved(await workspace.ReadAsync(), competition).IntermediateCount);
                Assert.Empty(vm.TimingCheckpoints);
                Assert.DoesNotContain(view.FindControl<DataGrid>("RunningGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                Assert.DoesNotContain(view.FindControl<DataGrid>("TimestampsGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
                await vm.StopTimingAsync();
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
            using var vm = new MainViewModel(workspace, dialogs, fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 800 };
            window.Show();
            var timingButton = window.FindControl<Button>("TimingMenuButton")!;
            timingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.RefreshTimingMenuCommand.ExecutionTask!;
            await vm.OpenTimingRunCommand.ExecutionTask!;
            Assert.True(vm.IsTimingSection); // the selected race opens without choosing it again in the menu
            Dispatcher.UIThread.RunJobs();
            var menu = Assert.IsType<MenuFlyout>(timingButton.Flyout);
            var raceMenu = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
            Assert.Equal("SL1  ·  ACTIVE", raceMenu.Header);
            Assert.True(raceMenu.IsSubMenuOpen);
            var runMenu = Assert.IsType<MenuItem>(Assert.Single(raceMenu.Items));
            Assert.Equal("Run 1  ·  OPEN", runMenu.Header);
            runMenu.Command!.Execute(runMenu.CommandParameter);
            await vm.OpenTimingRunCommand.ExecutionTask!;
            menu.Hide();
            Assert.True(vm.IsTimingSection);
            Assert.Contains("Run 1", vm.TimingContext, StringComparison.Ordinal);
            Assert.StartsWith(vm.FileLabel + " — OpenSkiTime ", vm.WindowTitle, StringComparison.Ordinal);
            Assert.Equal(vm.TimingCompetition!.Values.Name, window.FindControl<TextBlock>("ActiveRaceNameText")!.Text);
            CaptureDraw(window, output, "timing-device.png");
            UseSimulatorTiming(vm, 2); // A configured Timy channel must not block a race with no intermediates.
            vm.FollowTimingOrder = false; // This reference scenario deliberately operates with manual bib selection.
            vm.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            await vm.TimingListeningTask;
            Assert.False(vm.IsTimingConnected); // Settings only shows signals
            await vm.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.False(vm.StartInputOn);
            Assert.False(vm.FinishInputOn);
            Assert.Equal("HOLD · all positions", vm.TimingHoldSummary);
            CaptureDraw(window, output, "timing-hold.png");
            await vm.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.ToggleTimingChannelCommand.ExecuteAsync("finish");
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.StartInputOn); // reopening the current menu does not interrupt live timing
            Assert.True(vm.FinishInputOn);
            vm.SelectedTimingRow = vm.TimingRows[0];
            var firstBib = vm.SelectedTimingRow.Bib;
            var view = window.FindControl<TimingView>("TimingWorkspace")!;
            view.FindControl<DataGrid>("AtStartGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
            if (vm.ExpectSelectedCommand.ExecutionTask is { } arming) { await arming; }
            Assert.Equal(firstBib, workspace.Timing!.ArmedStart);
            vm.SimulationTime = "12:00:00.9999999";
            Click(window, "Test start"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingRows[0].Status == "On course");
            vm.ShowCompetitionsCommand.Execute(null); // saving at once waits for timing to end
            vm.NewCompetitionCommand.Execute(null);
            vm.CompetitionShortLabel = "SL2";
            vm.CompetitionName = "Second slalom";
            vm.CompetitionFisCode = "1235";
            await vm.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.Equal(2, vm.Competitions.Count);
            await vm.TimingListeningTask;
            Assert.False(vm.IsTimingConnected); // another view is open
            timingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await vm.OpenTimingRunCommand.ExecutionTask!;
            Assert.True(vm.IsTimingSection);
            Assert.True(vm.IsTimingConnected);
            Assert.False(vm.StartInputOn); // returning to Timing starts on HOLD
            Assert.False(vm.FinishInputOn);
            await vm.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.ToggleTimingChannelCommand.ExecuteAsync("finish");
            (timingButton.Flyout as MenuFlyout)?.Hide();
            vm.SelectedTimingRow = vm.TimingRows[1];
            await vm.ArmStartCommand.ExecuteAsync(null);
            vm.SimulationTime = "12:00:30.0000";
            Click(window, "Test start"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingRows[1].Status == "On course");
            vm.SelectedTimingRow = vm.TimingRows[0];
            await vm.ArmFinishCommand.ExecuteAsync(null);
            vm.SimulationTime = "12:01:02.9999998";
            Click(window, "Test finish"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingRows[0].Status == "Finished");
            Assert.Equal("1:01.99", vm.TimingRows[0].Time);
            vm.SimulationTime = "12:01:35.0000";
            Click(window, "Test finish"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingObservations.Any(x => x.State == "Unassigned"));
            var unassigned = vm.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>().Single(x => x.Review.Bib is null);
            Assert.Contains(vm.TimestampRows[0].Cells, x => x?.Key == unassigned.Key);
            await DropTimingRacer(view, vm.CreateTimingDrag(vm.TimingRows[1].Bib)!, unassigned.Key);
            Assert.Equal(vm.TimingRows[1].Bib, vm.TimestampRows[0].Bib); // latest impulse stays on top after assignment
            Assert.Contains(vm.TimestampRows[0].Cells, x => x?.Key == unassigned.Key);
            Assert.Equal("1:05.00", vm.TimingRows[1].Time);
            Assert.Equal("1:01.99", vm.TimingRows[0].Time);
            // Reassign an occupied finish through the visible drop target. The former
            // owner returns to the course and the recipient's old finish is unassigned.
            var firstFinish = vm.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>()
                .Single(x => x.Review.Bib == firstBib && x.Channel == 1);
            await DropTimingRacer(view, vm.CreateTimingDrag(vm.TimingRows[1].Bib)!, firstFinish.Key);
            Assert.Equal("On course", vm.TimingRows[0].Status);
            Assert.Equal("0:32.99", vm.TimingRows[1].Time);
            Assert.Contains(vm.TimestampRows, x => x.Cells.Any(c => c?.Key == unassigned.Key && c.Review.Bib is null));
            await DropTimingRacer(view, vm.CreateTimingDrag(firstBib)!, firstFinish.Key);
            Assert.Equal("On course", vm.TimingRows[1].Status);
            await DropTimingRacer(view, vm.CreateTimingDrag(vm.TimingRows[1].Bib)!, unassigned.Key);
            Assert.Equal("1:01.99", vm.TimingRows[0].Time);
            Assert.Equal("1:05.00", vm.TimingRows[1].Time);
            vm.ShowAllTimingObservations = true;
            Assert.Contains(vm.TimingObservations, x => x.Time == "12:00:00.9999999");
            Assert.Contains(vm.TimingObservations, x => x.Time == "12:01:02.9999998");
            CaptureDraw(window, output, "timing-live.png");
            window.Width = 980; window.Height = 680;
            CaptureDraw(window, output, "timing-compact.png");
            Assert.True(view.FindControl<DataGrid>("AtStartGrid")!.Bounds.Height > 100);
            for (var i = 2; i < vm.TimingRows.Count; i++)
            {
                vm.SelectedTimingRow = vm.TimingRows[i]; vm.TimingReason = "Synthetic no start";
                TimingMenu(view, "AtStartGrid", "DNS · did not start"); await vm.ClassifyTimingCommand.ExecutionTask!;
            }
            Assert.True(vm.IsTimingConnected);
            Assert.True(vm.CanPrepareNextTimedRun);
            // Preparing Run 2 leaves Timing; opening Run 2 starts it again.
            Click(window, "Prepare Run 2"); await vm.PrepareNextTimedRunCommand.ExecutionTask!;
            Assert.True(vm.HasCapturedRunInput);
            Assert.True(vm.CanPrepareDraw);
            Click(window, "Create start list"); await vm.PrepareDrawCommand.ExecutionTask!;
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.Equal(2, vm.DrawEntries.Count);
            var second = vm.DrawRevision!;
            Assert.NotNull(second.SourceTimingVersion);
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.Contains("Run 2", vm.TimingContext, StringComparison.Ordinal);
            Assert.Collection(vm.AtStartRows.Select(x => x.PreviousRunTime).Order(),
                first => Assert.Equal("1:01.99", first), secondTime => Assert.Equal("1:05.00", secondTime));
            Assert.True(view.FindControl<DataGrid>("AtStartGrid")!.Columns.Single(x => Equals(x.Header, "RUN 1")).IsVisible);
            Assert.True(vm.IsTimingConnected);
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.False(vm.StartInputOn); // changing runs requires explicit resume
            Assert.False(vm.FinishInputOn);
            await vm.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.ToggleTimingChannelCommand.ExecuteAsync("finish");
            var bib = vm.TimingRows[0].Bib;
            vm.StartBibText = bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await vm.ArmStartCommand.ExecuteAsync(null);
            vm.SimulationTime = "13:00:00.0000";
            Click(window, "Test start"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingRows[0].Status == "On course");
            vm.FinishBibText = bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await vm.ArmFinishCommand.ExecuteAsync(null);
            vm.SimulationTime = "13:01:03.0000";
            Click(window, "Test finish"); await vm.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.TimingRows[0].Status == "Finished");
            Assert.Equal("2:08.00", vm.TimingRows[0].TotalTime);
            Assert.True(view.FindControl<DataGrid>("RankingGrid")!.Columns.Single(x => Equals(x.Header, "TOTAL")).IsVisible);
            vm.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            await vm.TimingListeningTask; Assert.False(vm.IsTimingConnected);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            Assert.False(vm.HasTimingRun);
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.Equal("2:08.00", vm.TimingRows[0].TotalTime);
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
            using var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.CanPrepareDraw, vm.DrawEntryIssue + " / " + vm.StatusMessage);
            await vm.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.IsError, vm.StatusMessage);
            var timing = workspace.Timing!;
            foreach (var row in timing.Snapshot!.Results)
            { await timing.CorrectAsync(new(OpenSkiTime.Timing.DecisionKind.Time, CompetitorId: row.CompetitorId, Hundredths: 6000 + row.Bib), "Timer", "Synthetic time"); }
            vm.RefreshTiming();
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                vm.SelectTimingBibs([1], 1);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var ranking = view.FindControl<DataGrid>("RankingGrid")!;
                Button RankingIcon(string name) => ranking.GetVisualDescendants().OfType<Button>().Single(x => x.Name == name);
                void PressRanking(Button button)
                { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }
                PressRanking(RankingIcon("RankingSort_BibText"));
                Assert.Equal(1, vm.RankingView.OfType<TimingGridRow>().First().Bib);
                PressRanking(RankingIcon("RankingSort_BibText"));
                Assert.Equal(12, vm.RankingView.OfType<TimingGridRow>().First().Bib);
                Assert.Equal(1, vm.SelectedTimingRow!.Bib);
                PressRanking(RankingIcon("RankingFilterButton_BibText"));
                var filterPanel = (StackPanel)view.RankingFilterMenu!.Content!;
                filterPanel.Children.OfType<TextBox>().Single().Text = "1";
                PressRanking(filterPanel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(x => Equals(x.Content, "Apply")));
                Assert.Equal([12, 11, 10, 1], vm.RankingView.OfType<TimingGridRow>().Select(x => x.Bib));
                await timing.CorrectAsync(new(OpenSkiTime.Timing.DecisionKind.Time,
                    CompetitorId: timing.Snapshot!.Results.Single(x => x.Bib == 2).CompetitorId, Hundredths: 6999), "Timer", "Synthetic update during filtering");
                vm.RefreshTiming();
                Assert.Equal([12, 11, 10, 1], vm.RankingView.OfType<TimingGridRow>().Select(x => x.Bib));
                PressRanking(RankingIcon("RankingFilterButton_BibText"));
                Assert.Equal(12, vm.RankingView.OfType<TimingGridRow>().Count());
                PressRanking(RankingIcon("RankingSort_RankedRunTime"));
                Assert.Equal(2, vm.RankingView.OfType<TimingGridRow>().Last().Bib);
                // Edit classification opens a dialog; the competitor is chosen there by bib or name.
                view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("EditClassificationToggle")!.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.ShowTimingClassificationEditor);
                var dialog = Assert.IsType<TimingClassificationDialog>(view.ClassificationDialog);
                Assert.True(dialog.IsVisible);
                Assert.Equal(1, vm.TimingClassificationTarget!.Bib);
                Assert.False(vm.ChooseTimingClassificationCompetitor("99"));
                Assert.True(vm.IsError);
                Assert.Equal(1, vm.TimingClassificationTarget!.Bib); // a failed lookup keeps the chosen competitor
                Assert.False(vm.ChooseTimingClassificationCompetitor("athlete")); // every competitor matches
                Assert.True(vm.ChooseTimingClassificationCompetitor("test03"));
                Assert.Equal("TEST03", vm.TimingClassificationTarget!.Surname);
                Assert.Equal(vm.TimingClassificationTarget.Bib, vm.SelectedTimingRow!.Bib);
                Assert.True(vm.ChooseTimingClassificationCompetitor("1 · TEST00 Athlete"));
                Assert.Equal(1, vm.SelectedTimingRow!.Bib);
                vm.TimingClassification = "DSQ";
                vm.TimingDsqGate = "18"; vm.TimingDsqReason = "629.3"; vm.TimingDsqJudge = "Synthetic judge";
                Dispatcher.UIThread.RunJobs();
                var save = dialog.FindControl<Button>("SaveTimingClassification")!;
                Assert.Same(vm.SaveTimingClassificationCommand, save.Command);
                Assert.True(save.IsEffectivelyEnabled);
                save.Command!.Execute(save.CommandParameter);
                await vm.SaveTimingClassificationCommand.ExecutionTask!;
                Assert.False(vm.IsError, vm.StatusMessage);
                var dsq = timing.Snapshot!.Results.Single(x => x.Bib == 1);
                Assert.Equal(OpenSkiTime.Timing.TimingStatus.DSQ, dsq.Status);
                Assert.Equal(18, dsq.Disqualification!.Gate);
                Assert.Equal("Synthetic judge", dsq.Disqualification.Judge);
                Assert.Contains("Gate 18", vm.TimingHistory[0].Summary, StringComparison.Ordinal);
                Assert.Equal(1, vm.SelectedTimingRow!.Bib);
                Assert.Same(dialog, view.ClassificationDialog); // stays open for the next competitor

                vm.SelectTimingBibs([2], 2);
                Assert.Equal("", vm.TimingDsqGate);
                vm.TimingClassification = "DSQ";
                await vm.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.False(vm.IsError, vm.StatusMessage);
                Assert.Null(timing.Snapshot.Results.Single(x => x.Bib == 2).Disqualification!.Gate);
                vm.TimingClassification = "DNF";
                await vm.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.Equal(OpenSkiTime.Timing.TimingStatus.DNF, timing.Snapshot.Results.Single(x => x.Bib == 2).Status);
                Assert.Null(timing.Snapshot.Results.Single(x => x.Bib == 2).Disqualification);
                vm.TimingClassification = "Clear";
                await vm.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.Equal(6999, timing.Snapshot.Results.Single(x => x.Bib == 2).Hundredths);
                // Forerunner dialog: drag a row onto the upper half of another to start it earlier; Cancel keeps the saved order.
                vm.ShowForerunnerEditor = true;
                vm.AddTimingForerunnerCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var forerunnerDialog = view.ForerunnerDialog!;
                forerunnerDialog.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var forerunnerRows = forerunnerDialog.FindControl<DataGrid>("ForerunnersGrid")!.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(x => x.Bounds.Height > 0).ToArray();
                var rowA = forerunnerRows.Single(x => x.DataContext is ForerunnerEditor { Letter: "A" });
                using (var runnerData = TimingForerunnerDialog.CreateRunnerDragData(vm.TimingForerunners.Single(x => x.Letter == "B")))
                {
                    var overA = new DragEventArgs(DragDrop.DragOverEvent, runnerData, rowA, new Avalonia.Point(4, 2), KeyModifiers.None) { Source = rowA };
                    rowA.RaiseEvent(overA);
                    Assert.Equal(DragDropEffects.Move, overA.DragEffects);
                    Assert.Contains("timingDropAbove", rowA.Classes);
                    rowA.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, runnerData, rowA, new Avalonia.Point(4, 2), KeyModifiers.None) { Source = rowA });
                }
                Assert.Equal(["B", "A"], vm.TimingForerunners.Select(x => x.Letter));
                Assert.DoesNotContain("timingDropAbove", rowA.Classes);
                await vm.CancelTimingForerunnersCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(view.ForerunnerDialog);
                Assert.Empty(vm.TimingForerunners);

                // Closing the dialog clears the editor state; clearing the state closes the dialog.
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.False(vm.ShowTimingClassificationEditor);
                Assert.Null(view.ClassificationDialog);
                vm.ShowTimingClassificationEditor = true;
                Dispatcher.UIThread.RunJobs();
                var reopened = view.ClassificationDialog!;
                vm.ShowTimingClassificationEditor = false;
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

    private static async Task WaitTimingAsync(MainViewModel vm, Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        do { await Task.Delay(10, timeout.Token); vm.RefreshTiming(); Dispatcher.UIThread.RunJobs(); } while (!condition());
        Assert.False(vm.IsError, vm.StatusMessage);
    }
}
