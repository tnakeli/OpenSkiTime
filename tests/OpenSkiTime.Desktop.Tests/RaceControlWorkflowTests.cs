using Avalonia;
using Avalonia.Controls;
using Avalonia.Collections;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
    private static void TimingMenu(TimingView view, string gridName, string label)
    {
        var grid = view.FindControl<DataGrid>(gridName)!;
        grid.ContextMenu!.Open(grid);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var item = AllTimingMenuItems(grid.ContextMenu.Items).Single(x => Equals(x.Header, label));
        Assert.True(item.IsEnabled);
        Assert.True(item.IsVisible);
        item.Command!.Execute(item.CommandParameter);
        grid.ContextMenu.Close();
    }

    private static IEnumerable<MenuItem> AllTimingMenuItems(IEnumerable<object?> items) => items.OfType<MenuItem>()
        .SelectMany(x => new[] { x }.Concat(AllTimingMenuItems(x.Items)));

    private static async Task DropTimingRacer(TimingView view, TimingDragCompetitor racer, string? timestampKey = null, int? waitingBib = null)
    {
        var vm = Assert.IsType<TimingViewModel>(view.DataContext).Views;
        Control target = view.FindControl<Border>("StartDropTarget")!;
        var highlight = target;
        if (waitingBib is not null)
        {
            var grid = view.FindControl<DataGrid>("AtStartGrid")!;
            var row = vm.Timing.AtStartRows.Single(x => x.Bib == waitingBib);
            grid.ScrollIntoView(row, null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            ((Window)TopLevel.GetTopLevel(view)!).UpdateLayout();
            target = grid.GetVisualDescendants().OfType<DataGridRow>().Single(x => ReferenceEquals(x.DataContext, row));
        }
        else if (timestampKey is not null)
        {
            var row = vm.Timing.TimestampRows.Single(x => x.Cells.Any(c => c?.Key == timestampKey));
            view.FindControl<DataGrid>("TimestampsGrid")!.ScrollIntoView(row, null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            ((Window)TopLevel.GetTopLevel(view)!).UpdateLayout();
            target = highlight = view.FindControl<DataGrid>("TimestampsGrid")!.GetVisualDescendants().OfType<Border>()
                .First(x => x.Tag is TimingTimestampCell cell && cell.Key == timestampKey && x.Bounds.Width > 0);
        }
        using var data = TimingView.CreateCompetitorDragData(racer);
        var over = new DragEventArgs(DragDrop.DragOverEvent, data, target, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = target };
        target.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Move, over.DragEffects);
        Assert.Contains("timingDropTarget", highlight.Classes);
        if (waitingBib is not null)
        {
            Assert.DoesNotContain("timingDropAbove", target.Classes);
            Assert.Equal($"Bib {racer.Bib} → next at start", vm.Timing.TimingDropHint);
        }
        var drop = new DragEventArgs(DragDrop.DropEvent, data, target, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = target };
        target.RaiseEvent(drop);
        await view.PendingTimingDrop;
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.DoesNotContain("timingDropTarget", highlight.Classes);
    }

    private static async Task DropStartQueueRow(TimingView view, TimingDragCompetitor racer, int targetBib)
    {
        var grid = view.FindControl<DataGrid>("AtStartGrid")!;
        var vm = ((TimingViewModel)view.DataContext!).Views;
        var targetItem = vm.Timing.AtStartRows.Single(x => x.Bib == targetBib);
        grid.ScrollIntoView(targetItem, null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        ((Window)TopLevel.GetTopLevel(view)!).UpdateLayout();
        var row = grid.GetVisualDescendants().OfType<DataGridRow>()
            .Single(x => x.DataContext is TimingGridRow racerRow && racerRow.Bib == targetBib);
        Assert.True(DragDrop.GetAllowDrop(row));
        using var data = TimingView.CreateCompetitorDragData(racer);
        vm.Timing.IsTimingDragging = true;
        var lower = new DragEventArgs(DragDrop.DragOverEvent, data, row,
            new Avalonia.Point(2, row.Bounds.Height - 2), KeyModifiers.None) { Source = row };
        row.RaiseEvent(lower);
        Assert.Equal(DragDropEffects.Move, lower.DragEffects);
        Assert.Contains("timingDropBelow", row.Classes);
        var over = new DragEventArgs(DragDrop.DragOverEvent, data, row, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = row };
        row.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Move, over.DragEffects);
        Assert.Contains("timingDropAbove", row.Classes);
        Assert.DoesNotContain("timingDropBelow", row.Classes);
        CaptureDraw((Window)TopLevel.GetTopLevel(view)!, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-start-reorder-hover.png");
        var drop = new DragEventArgs(DragDrop.DropEvent, data, row, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = row };
        row.RaiseEvent(drop);
        await view.PendingTimingDrop;
        vm.Timing.IsTimingDragging = false;
        Assert.DoesNotContain("timingDropAbove", row.Classes);
    }

    private static async Task DropTimingStatus(TimingView view, TimingDragCompetitor racer, string status)
    {
        var button = view.FindControl<Button>("StatusDrop" + status)!;
        Assert.True(DragDrop.GetAllowDrop(button));
        using var data = TimingView.CreateCompetitorDragData(racer);
        var over = new DragEventArgs(DragDrop.DragOverEvent, data, button, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = button };
        button.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Move, over.DragEffects);
        Assert.Contains("timingStatusDropTarget", button.Classes);
        CaptureDraw((Window)TopLevel.GetTopLevel(view)!, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-status-drop-hover.png");
        var drop = new DragEventArgs(DragDrop.DropEvent, data, button, new Avalonia.Point(2, 2), KeyModifiers.None) { Source = button };
        button.RaiseEvent(drop);
        await view.PendingTimingDrop;
        Assert.DoesNotContain("timingStatusDropTarget", button.Classes);
    }

    private static void AssertAtStartHeaderFits(TimingView view)
    {
        var window = (Window)TopLevel.GetTopLevel(view)!;
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var pane = view.FindControl<Border>("StartDropTarget")!;
        var add = view.FindControl<Button>("TimingAddCompetitorButton")!;
        var toggle = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("ForerunnersToggle")!;
        Assert.True(add.IsEffectivelyVisible);
        Assert.True(toggle.IsEffectivelyVisible);
        // Header actions share the compact size, so Add competitor… is as low as Forerunners.
        Assert.Equal(toggle.Bounds.Height, add.Bounds.Height);
        Assert.Equal(24, add.Bounds.Height);
        // The two buttons stay side by side on one line, also when the pane wraps them below the title; only a pane
        // narrower than both splits them.
        var actions = view.FindControl<WrapPanel>("AtStartActions")!;
        if (pane.Bounds.Width >= add.Bounds.Width + toggle.Bounds.Width + 8 + actions.Margin.Left + actions.Margin.Right)
        {
            Assert.Equal(add.TranslatePoint(default, view)!.Value.Y, toggle.TranslatePoint(default, view)!.Value.Y);
            // Their labels line up too, not only the button frames.
            double LabelTop(Control button) => button.GetVisualDescendants().OfType<TextBlock>().First().TranslatePoint(default, view)!.Value.Y;
            Assert.Equal(LabelTop(add), LabelTop(toggle), 0.5);
            Assert.True(toggle.TranslatePoint(default, view)!.Value.X > add.TranslatePoint(default, view)!.Value.X);
        }
        var items = new Control[] { view.FindControl<TextBlock>("AtStartTitle")!, view.FindControl<Border>("AtStartCount")!, add, toggle };
        var rects = items.Select(x =>
        {
            Assert.True(x.Bounds.Width > 0 && x.Bounds.Height > 0, $"{x.Name} has no bounds");
            var origin = x.TranslatePoint(new Point(0, 0), pane);
            Assert.NotNull(origin);
            return new Rect(origin!.Value, x.Bounds.Size);
        }).ToArray();
        var paneRect = new Rect(pane.Bounds.Size);
        for (var i = 0; i < rects.Length; i++)
        {
            Assert.True(paneRect.Contains(rects[i].TopLeft) && paneRect.Contains(rects[i].BottomRight), $"{items[i].Name} lies outside the At Start pane");
            for (var j = i + 1; j < rects.Length; j++) { Assert.False(rects[i].Intersects(rects[j]), $"{items[i].Name} overlaps {items[j].Name}"); }
        }
    }

    [AvaloniaFact]
    public async Task RaceControlKeepsQueuesVisibleAndSupportsFastClassificationAndFalseFinishRecovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-race-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic-Race-Control.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", date, Discipline.Slalom, RaceType.Club, 2, 2), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Test 2000", 2000, 2000, null, 0), revision)).Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Test 2001", 2001, 2001, null, 1), revision)).Revision;
            for (var i = 0; i < 12; i++)
            {
                var saved = await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000 + i % 2, $"{123456+i}", "FIN", "Synthetic club", Gender.Female), competition.Id, true, null, revision);
                revision = saved.Revision;
            }
            var preferences = new TimingPreferencesStore(root);
            await SaveCachedFisPointsAsync(workspace, cache);
            var dialogs = new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" };
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: cache,
                recentSeriesStore: new RecentSeriesStore(root), timingPreferencesStore: preferences);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 850 };
            window.Show();
            var view = window.FindControl<TimingView>("TimingWorkspace")!;
            vm.Navigation.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            UseSimulatorTiming(vm, 2, 3);
            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            Assert.Equal([2, 3], preferences.Load()!.Intermediates.Select(x => x.Channel));
            var output = Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR");
            CaptureDraw(window, output, "race-settings.png");
            await vm.Timing.TimingListeningTask;
            Click(window, "Back to timing"); await vm.Timing.ReturnToTimingCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(4, vm.Timing.TimingChannelStates.Count);
            Assert.All(vm.Timing.TimingChannelStates, state => Assert.False(state));
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:2");
            Assert.Equal(2, view.FindControl<DataGrid>("RunningGrid")!.Columns.Count(x => x.Tag is "intermediate" && x.IsVisible));
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:2");
            Assert.Equal(2, view.FindControl<DataGrid>("RunningGrid")!.Columns.Count(x => x.Tag is "intermediate" && x.IsVisible));
            Assert.Equal(2, view.FindControl<DataGrid>("TimestampsGrid")!.Columns.Count(x => x.Tag is "intermediate" && x.IsVisible));
            Assert.True(workspace.Timing!.IsHeld(3));
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:2");
            var a = vm.Timing.TimingRows[0].Bib; var b = vm.Timing.TimingRows[1].Bib; var c = vm.Timing.TimingRows[2].Bib; var d = vm.Timing.TimingRows[3].Bib;
            Assert.Equal(a, vm.Timing.AtStartRows[^1].Bib);
            Assert.StartsWith(a + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            view.FindControl<DataGrid>("AtStartGrid")!.SelectedItem = vm.Timing.AtStartRows[^1];
            view.FindControl<DataGrid>("AtStartGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Control); await vm.Timing.MoveStartRowCommand.ExecutionTask!;
            Assert.Equal(a, vm.Timing.AtStartRows[^2].Bib);
            Assert.Equal(b, vm.Timing.AtStartRows[^1].Bib);
            Assert.StartsWith(b + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            view.FindControl<DataGrid>("AtStartGrid")!.SelectedItem = vm.Timing.AtStartRows[^2];
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Control); await vm.Timing.MoveStartRowCommand.ExecutionTask!;
            Assert.Equal(a, vm.Timing.AtStartRows[^1].Bib);
            await DropStartQueueRow(view, vm.Timing.CreateTimingDrag(a)!, c);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(new[] { b, c, a }, vm.Timing.AtStartRows.Reverse().Take(3).Select(x => x.Bib));
            view.FindControl<DataGrid>("AtStartGrid")!.SelectedItem = vm.Timing.AtStartRows.Single(x => x.Bib == a);
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None); await vm.Timing.ExpectSelectedCommand.ExecutionTask!;
            Assert.Equal(a, vm.Timing.AtStartRows[^1].Bib);
            vm.Timing.SelectedTimingRow = vm.Timing.TimingRows.Single(x => x.Bib == a);
            // The status actions name the competitor they apply to, also for screen readers and UI tests.
            var selected = window.FindControl<TextBlock>("SelectedTimingCompetitor")!;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal($"{a} · {vm.Timing.TimingRows.Single(x => x.Bib == a).Name}", Avalonia.Automation.AutomationProperties.GetName(selected));
            Assert.Equal(a.ToString(System.Globalization.CultureInfo.InvariantCulture), vm.Timing.SelectedTimingBanner.Lead);
            await DropTimingStatus(view, vm.Timing.CreateTimingDrag(c)!, "DSQ");
            Assert.Equal("DSQ", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            await DropTimingStatus(view, vm.Timing.CreateTimingDrag(c)!, "Clear");
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            view.FindControl<DataGrid>("AtStartGrid")!.SelectedItem = vm.Timing.AtStartRows.Single(x => x.Bib == c);
            Click(window, "DNS"); await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            Assert.Equal("DNS", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            Click(window, "Clear status"); await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            var startGrid = view.FindControl<DataGrid>("AtStartGrid")!;
            startGrid.SelectedItems.Clear();
            startGrid.SelectedItems.Add(vm.Timing.AtStartRows.Single(x => x.Bib == b));
            startGrid.SelectedItems.Add(vm.Timing.AtStartRows.Single(x => x.Bib == c));
            Assert.Equal(new[] { b, c }, vm.Timing.SelectedTimingBibs.Order());
            Assert.Equal(2, startGrid.SelectedItems.Count);
            Assert.Equal("2 competitors selected", vm.Timing.SelectedTimingIdentity);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("2 competitors selected", Avalonia.Automation.AutomationProperties.GetName(selected));
            Assert.Equal("2 competitors selected", vm.Timing.SelectedTimingBanner.Note);
            CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-multi-selected.png");
            TimingMenu(view, "AtStartGrid", "DNS · did not start"); await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            Assert.Equal("DNS", vm.Timing.TimingRows.Single(x => x.Bib == b).Status);
            Assert.Equal("DNS", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == d).Status);
            Assert.Equal(2, vm.Timing.SelectedTimingBibs.Count);
            Assert.Equal(2, view.FindControl<DataGrid>("RankingGrid")!.SelectedItems.Count);
            Click(window, "Clear status"); await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == b).Status);
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == c).Status);
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            vm.Timing.SimulationTime = "11:59:50.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingObservations.Any(x => x.State == "Unassigned"));
            Assert.Equal("Ready", vm.Timing.TimingRows[0].Status); // OFF still journals the raw start pulse
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            vm.Timing.SimulationTime = "12:00:00.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1);
            Assert.Equal("12:00:00", vm.Timing.TimingDeviceClock);
            var runningRow = Assert.Single(vm.Timing.OnCourseRows);
            var initialRunningTime = runningRow.Clock.Time;
            await WaitTimingAsync(vm, () => runningRow.Clock.Time != initialRunningTime);
            Assert.Same(runningRow, Assert.Single(vm.Timing.OnCourseRows)); // clock ticks must not replace/select grid rows
            Assert.Equal(runningRow.Clock.Time, vm.Timing.ExpectedFinishTime);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Settings") || Equals(x.Content, "Connect") || Equals(x.Content, "Disconnect"));
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<DataGrid>(), x => x.Name == "TimingObservationsGrid");
            vm.Navigation.ShowSettingsCommand.Execute(null);
            await vm.Timing.TimingListeningTask;
            Assert.False(vm.Timing.IsTimingConnected); // timing is received in the Timing view only
            Assert.Contains("1 competitor(s) on course", vm.Window.StatusMessage, StringComparison.Ordinal);
            await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.False(vm.Timing.StartInputOn);
            Assert.False(vm.Timing.FinishInputOn);
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:2");
            Assert.StartsWith(b + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            view.FindControl<DataGrid>("AtStartGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.Shift); await vm.Timing.NextStartDnsCommand.ExecutionTask!;
            Assert.Equal("DNS", vm.Timing.TimingRows.Single(x => x.Bib == b).Status);
            Assert.StartsWith(c + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            view.FindControl<DataGrid>("AtStartGrid")!.SelectedItem = vm.Timing.AtStartRows.Single(x => x.Bib == d);
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None); await vm.Timing.ExpectSelectedCommand.ExecutionTask!;
            Assert.Equal(d, vm.Timing.AtStartRows[^1].Bib); // changing the next starter also moves that racer in the visible queue
            Assert.StartsWith(d + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            vm.Timing.SimulationTime = "12:00:05.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 2);
            Assert.Equal(a, vm.Timing.RunningRows[^1].Bib); // earliest expected finish stays at the bottom
            // With racers on course, every way out of Timing asks first; declining keeps Timing and its capture.
            var warnings = new List<string>();
            dialogs.ConfirmLeaveTiming = warning => { warnings.Add(warning); return Task.FromResult(false); };
            await vm.Navigation.ShowCompetitionsCommand.ExecuteAsync(null);
            await vm.Navigation.ShowSettingsCommand.ExecuteAsync(null);
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            Assert.False(await vm.Navigation.ConfirmLeavingTimingAsync()); // the window's Closing asks the same
            Assert.True(vm.Navigation.IsTimingSection);
            Assert.True(vm.Series.IsOpen);
            Assert.Equal(5, warnings.Count);
            Assert.All(warnings, x => Assert.StartsWith("2 competitors are on course.", x, StringComparison.Ordinal));
            dialogs.ConfirmLeaveTiming = null;
            // A click during a timer refresh is ignored by design; select again until it takes effect.
            var running = view.FindControl<DataGrid>("RunningGrid")!;
            await WaitTimingAsync(vm, () =>
            {
                running.SelectedItem = null;
                running.SelectedItem = vm.Timing.RunningRows.Single(x => x.Bib == d);
                return vm.Timing.ReturnToStartCommand.CanExecute(null);
            });
            CaptureDraw(window, output, "race-false-start-selected.png");
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(d)!, waitingBib: c);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(d, vm.Timing.SelectedTimingRow!.Bib);
            Assert.Equal("Ready", vm.Timing.SelectedTimingRow.Status);
            Assert.False(vm.Timing.ReturnToStartCommand.CanExecute(null));
            Assert.Equal(a, Assert.Single(vm.Timing.OnCourseRows).Bib);
            Assert.StartsWith(d + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            CaptureDraw(window, output, "race-returned-to-start.png");
            vm.Timing.SimulationTime = "12:00:06.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            // Capture can advance between queue and selected-row projections. Wait for the
            // selected competitor's displayed state before checking its contextual action.
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 2
                && vm.Timing.SelectedTimingRow is { Bib: var selected, Result.Status: TimingStatus.OnCourse } && selected == d);
            Assert.True(vm.Timing.ReturnToStartCommand.CanExecute(null));
            vm.Timing.SimulationTime = "12:00:20.0000";
            Click(window, "Test I1"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Single(x => x.Bib == a).SplitTimes.Contains("I1 0:20.00", StringComparison.Ordinal));
            Assert.Equal("I1 0:20.00", vm.Timing.OnCourseRows.Single(x => x.Bib == a).SplitTimes);
            vm.Timing.SimulationTime = "12:00:25.0000";
            Click(window, "Test I2"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Single(x => x.Bib == a).SplitTimes.Contains("I2 0:25.00", StringComparison.Ordinal));
            // Selection in a different visual pane must target that competitor's quick actions.
            view.FindControl<DataGrid>("RunningGrid")!.SelectedItem = vm.Timing.RunningRows.Single(x => x.Bib == d);
            view.FindControl<DataGrid>("RunningGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            await vm.Timing.ClassifyTimingCommand.ExecutionTask!;
            Assert.Equal("DNF", vm.Timing.TimingRows.Single(x => x.Bib == d).Status);
            Assert.Single(vm.Timing.OnCourseRows);
            // A DNF just set shows above the ranking like a finish, so the operator sees that it was recorded.
            Assert.Equal(d, vm.Timing.LatestFinisherRows[0].Bib);
            Assert.True(vm.Timing.LatestFinisherRows[0].IsLatestFinish);
            vm.Timing.SimulationTime = "12:00:30.0000";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.FinishedTimingRows.Count == 1);
            Assert.Equal([vm.Timing.FinishedTimingRows[0].Bib, d], vm.Timing.LatestFinisherRows.Select(x => x.Bib));
            Assert.Equal(d, vm.Timing.SelectedTimingRow!.Bib); // background queue changes must not retarget quick actions
            Assert.Equal(d, Assert.IsType<TimingGridRow>(view.FindControl<DataGrid>("RankingGrid")!.SelectedItem).Bib);
            view.FindControl<DataGrid>("RunningGrid")!.Focus();
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.Control); await vm.Timing.IgnoreLastFinishCommand.ExecutionTask!;
            Assert.Single(vm.Timing.OnCourseRows); Assert.Empty(vm.Timing.FinishedTimingRows);
            Assert.StartsWith(a + " ·", vm.Timing.ExpectedFinishLabel, StringComparison.Ordinal);
            vm.Timing.SimulationTime = "12:00:42.1234";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.FinishedTimingRows.Count == 1);
            Assert.Equal("0:42.12", vm.Timing.FinishedTimingRows[0].Time);
            Assert.False(vm.Timing.ShowTimingCorrection); // a valid finish is displayed immediately without an approval step
            vm.Timing.SimulationTime = "12:00:44.0000";
            Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.TimingObservations.Any(x => x.State == "Unassigned" && x.Channel == "Finish" && x.Time.StartsWith("12:00:44", StringComparison.Ordinal)));
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.Control); await vm.Timing.IgnoreLastFinishCommand.ExecutionTask!;
            Assert.Equal("0:42.12", vm.Timing.FinishedTimingRows[0].Time); // a stray unassigned pulse must not erase the previous racer's finish
            Assert.Contains(vm.Timing.TimestampRows[0].Cells, x => x?.Review.Ignored == true); // latest ignored pulse remains visible
            vm.Timing.SimulationTime = "12:00:45.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1);
            vm.Timing.SimulationTime = "12:00:50.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 2);
            CaptureDraw(window, output, "race-live-1366.png");
            AssertAtStartHeaderFits(view);
            window.Width = 980; window.Height = 680;
            CaptureDraw(window, output, "race-live-980.png");
            AssertAtStartHeaderFits(view);
            Assert.True(view.FindControl<DataGrid>("AtStartGrid")!.Bounds.Height > 100);
            Assert.True(view.FindControl<DataGrid>("RunningGrid")!.Bounds.Height > 80);
            // At start, On course, Timestamps and Ranking, plus the latest finishers above the ranking once someone finished.
            Assert.Equal(vm.Timing.HasLatestFinishers ? 5 : 4, view.GetVisualDescendants().OfType<DataGrid>().Count(x => x.IsEffectivelyVisible));
            Assert.True(view.FindControl<DataGrid>("RankingGrid")!.Bounds.Height >= 65);
            Assert.Contains(vm.Timing.TimestampRows, x => x.Cells.Any(cell => cell?.Review.Ignored == true));
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<CheckBox>(), x => Equals(x.Content, "Show ignored"));
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Correct time") || Equals(x.Content, "Assign finish"));
            // Classification actions are shared. Timestamp actions belong only to TIMESTAMPS.
            string[] timestampActions = ["Ignore selected timestamps…", "Undo timestamp ignore"];
            foreach (var name in new[] { "AtStartGrid", "RunningGrid", "TimestampsGrid", "LatestFinishersGrid", "RankingGrid" })
            {
                var grid = view.FindControl<DataGrid>(name)!;
                grid.ContextMenu!.Open(grid);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Contains(AllTimingMenuItems(grid.ContextMenu!.Items), x => Equals(x.Header, "DSQ · disqualified"));
                var items = grid.ContextMenu.Items.OfType<MenuItem>().Where(x => x.Header?.ToString()?.StartsWith("Enter ", StringComparison.Ordinal) != true).ToArray();
                var enter = grid.ContextMenu.Items.OfType<MenuItem>().Where(x => x.Header?.ToString()?.StartsWith("Enter ", StringComparison.Ordinal) == true)
                    .Select(x => x.Header!.ToString()!).ToArray();
                Assert.Equal(name == "TimestampsGrid" ? ["Enter Start time…", .. Enumerable.Range(1, vm.Timing.TimingCheckpoints.Count).Select(i => $"Enter Interm {i} time…"), "Enter Finish time…"] : [], enter);
                Assert.Equal(5, items.Count(x => x.Command == vm.Timing.ClassifyTimingCommand));
                Assert.Equal(name switch
                    {
                        "TimestampsGrid" => timestampActions,
                        "RunningGrid" or "RankingGrid" or "LatestFinishersGrid" => ["Return to start"],
                        _ => [],
                    },
                    items.Where(x => x.Command != vm.Timing.ClassifyTimingCommand).Select(x => x.Header?.ToString()));
                Assert.All(AllTimingMenuItems(grid.ContextMenu.Items).Where(x => x.Command is not null && x.Command != vm.Timing.ReturnToStartCommand),
                    x => Assert.NotNull(x.InputGesture));
                grid.ContextMenu.Close();
            }
            // Completed racers appear in Ranking, never in the on-course queue.
            async Task Finish(string at, int count)
            {
                vm.Timing.SimulationTime = at;
                Click(window, "Test finish"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
                await WaitTimingAsync(vm, () => vm.Timing.FinishedTimingRows.Count == count);
            }
            await Finish("12:00:55.0000", 2);
            await Finish("12:01:00.0000", 3);
            vm.Timing.SimulationTime = "12:01:05.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1);
            await Finish("12:01:20.0000", 4);
            vm.Timing.SimulationTime = "12:01:25.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1);
            await Finish("12:01:40.0000", 5);
            Assert.Empty(vm.Timing.RunningRows);
            Assert.Equal(5, vm.Timing.FinishedTimingRows.Count);
            Assert.Equal(7, vm.Timing.RankingRows.Count); // five finishers plus DNS and DNF
            Assert.Equal(vm.Timing.FinishedTimingRows[0].Bib, Assert.Single(vm.Timing.RankingRows, x => x.IsLatestFinish).Bib);
            // The two latest finishers (latest first) stay above the ranking with their rank, in line with the ranking columns.
            Assert.Equal(vm.Timing.FinishedTimingRows.Take(2).Select(x => x.Bib), vm.Timing.LatestFinisherRows.Select(x => x.Bib));
            Assert.Equal(vm.Timing.LatestFinisherRows.Select(x => vm.Timing.RankingRows.Single(r => r.Bib == x.Bib).DisplayRank), vm.Timing.LatestFinisherRows.Select(x => x.DisplayRank));
            Assert.True(vm.Timing.LatestFinisherRows[0].IsLatestFinish);
            window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var latestGrid = view.FindControl<DataGrid>("LatestFinishersGrid")!;
            Assert.True(latestGrid.IsEffectivelyVisible);
            Assert.Equal(view.FindControl<DataGrid>("RankingGrid")!.Columns.Where(x => x.IsVisible).Select(x => Math.Round(x.ActualWidth)),
                latestGrid.Columns.Where(x => x.IsVisible).Select(x => Math.Round(x.ActualWidth)));
            // The latest finisher's time sits exactly under the same time in the grouped (indented) ranking.
            var rankingGrid = view.FindControl<DataGrid>("RankingGrid")!;
            var latestRow = vm.Timing.LatestFinisherRows[0];
            double TimeX(DataGrid grid)
            {
                var cell = grid.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(x => x.IsEffectivelyVisible && x.Text == latestRow.RankedRunTime && x.DataContext is TimingGridRow row && row.Bib == latestRow.Bib);
                Assert.True(cell is not null, grid.Name + " shows no time for bib " + latestRow.Bib);
                return cell.TranslatePoint(new Avalonia.Point(0, 0), window)!.Value.X;
            }
            void Settle() { window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            rankingGrid.ScrollIntoView(vm.Timing.RankingRows.Single(x => x.Bib == latestRow.Bib), null); Settle();
            Assert.Equal(TimeX(rankingGrid), TimeX(latestGrid), 1);
            // A ranking wider than its pane (a later run with many intermediates) scrolls sideways; the strip cannot follow
            // that offset, so it hides until the ranking fits again. The ranking still marks the latest finisher.
            // The club column is shown with the Timing details.
            vm.Timing.ShowTimingDetails = true; Settle();
            var club = rankingGrid.Columns.Single(x => Equals(x.Header, "CLUB")); var clubMin = club.MinWidth;
            club.MinWidth = 900; Settle();
            Assert.True(view.RankingOverflows); Assert.False(latestGrid.IsEffectivelyVisible);
            club.MinWidth = clubMin; Settle();
            Assert.False(view.RankingOverflows); Assert.True(latestGrid.IsEffectivelyVisible);
            Assert.Equal(2, vm.Timing.RankingView.Groups!.OfType<DataGridCollectionViewGroup>().Count());
            foreach (var group in vm.Timing.RankingRows.GroupBy(x => x.Category))
            {
                var finished = group.Where(x => x.Result.Status == Timing.TimingStatus.Finished).ToArray();
                Assert.Equal(finished.OrderBy(x => x.Result.Hundredths), finished);
                foreach (var row in finished)
                { Assert.Equal(finished.Count(x => x.Result.Hundredths < row.Result.Hundredths) + 1, row.DisplayRank); }
            }
            window.Width = 1366; window.Height = 850;
            CaptureDraw(window, output, "race-grouped-ranking.png");
            vm.Navigation.ShowSettingsCommand.Execute(null);
            SelectTimingSettingsTab(window);
            await vm.Timing.TimingListeningTask; Assert.False(vm.Timing.IsTimingConnected);
            UseSimulatorTiming(vm, 2);
            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.True(vm.Timing.IsTimingConnected);
            Assert.Single(vm.Timing.TimingCheckpoints);
            Assert.All(vm.Timing.TimingChannelStates, state => Assert.False(state));
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
            Assert.Single(view.FindControl<DataGrid>("RunningGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
            // On course shows the nation (code and flag) like the ranking, before the running time and the intermediates.
            var onCourseGrid = running;
            Assert.Equal(["", "BIB", "COMPETITOR", "NAT", "CURRENT", "INTERM 1"], onCourseGrid.Columns.Where(x => x.IsVisible).Select(x => x.Header as string));
            Assert.IsType<NationColumn>(onCourseGrid.Columns[3]);
            Assert.Single(view.FindControl<DataGrid>("TimestampsGrid")!.Columns, x => x.Tag is "intermediate" && x.IsVisible);
            Assert.Equal(5, vm.Timing.FinishedTimingRows.Count); // changing active channels preserves earlier results
            CaptureDraw(window, output, "race-intermediate-removed.png");
            await vm.Timing.StopTimingAsync();
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                await workspace.BackupAsync(Path.Combine(output, "Synthetic-Race-Control-" + Guid.NewGuid().ToString("N") + ".ost"));
            }
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.Timing.IsTimingConnected); // remembered source reconnects when returning to Timing
            Assert.Equal("0:42.12", vm.Timing.FinishedTimingRows.Single(x => x.Bib == a).Time);
            Assert.Equal(5, vm.Timing.FinishedTimingRows.Count);
            Assert.Empty(vm.Timing.OnCourseRows);
            Assert.Empty(vm.Timing.RunningRows);
            Assert.False(vm.Timing.ShowTimingClassificationEditor);
            Assert.All(view.GetVisualDescendants().OfType<ComboBox>(), choice => Assert.Equal("TimingClassificationChoice", choice.Name));
            var timing = workspace.Timing!;
            var listId = timing.ListId!.Value;
            var before = await workspace.ReadTimingAsync(listId);
            var waitingBib = vm.Timing.AtStartRows[^1].Bib;
            vm.Timing.SelectTimingBibs([a, waitingBib], a);
            Assert.False(vm.Timing.ReturnToStartCommand.CanExecute(null));
            await vm.Timing.ReturnToStartCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.Equal(before.Audit, (await workspace.ReadTimingAsync(listId)).Audit);

            vm.Timing.SelectTimingBibs([a], a);
            var confirmations = new List<string>();
            dialogs.ConfirmReturnToStart = racer => { confirmations.Add(racer); return Task.FromResult(false); };
            TimingMenu(view, "RankingGrid", "Return to start");
            await vm.Timing.ReturnToStartCommand.ExecutionTask!;
            Assert.Equal("0:42.12", vm.Timing.FinishedTimingRows.Single(x => x.Bib == a).Time);
            Assert.Equal(before.Audit, (await workspace.ReadTimingAsync(listId)).Audit);

            dialogs.ConfirmReturnToStart = racer => { confirmations.Add(racer); return Task.FromResult(true); };
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(a)!, waitingBib: waitingBib);
            Assert.Equal([$"Bib {a}", $"Bib {a}"], confirmations);
            Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == a).Status);
            Assert.True(timing.IsHeld(0));
            var afterReturn = await workspace.ReadTimingAsync(listId);
            Assert.Equal(before.Packets.Select(x => Convert.ToHexString(x.Bytes)), afterReturn.Packets.Select(x => Convert.ToHexString(x.Bytes)));
            Assert.Equal(4, vm.Timing.FinishedTimingRows.Count);
            Assert.False(vm.Timing.ReturnToStartCommand.CanExecute(null));
            await vm.Timing.ReturnToStartCommand.ExecuteAsync(null);
            Assert.Equal(afterReturn.Audit, (await workspace.ReadTimingAsync(listId)).Audit);

            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
            vm.Timing.SimulationTime = "12:02:00.0000";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1
                && vm.Timing.SelectedTimingRow?.Result.Status == TimingStatus.OnCourse);
            TimingMenu(view, "RunningGrid", "Return to start");
            await vm.Timing.ReturnToStartCommand.ExecutionTask!;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(a, vm.Timing.AtStartRows[^1].Bib);
            Assert.Equal(2, confirmations.Count);

            vm.Timing.SimulationTime = "12:02:05.1234";
            Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Count == 1);
            // Leaving asks from the saved timing, not from the on-course list, which is refreshed on a timer and can lag a
            // new start. (The finish below changes the timing, so the list is rebuilt.)
            vm.Timing.OnCourseRows.Clear();
            var leaveWarnings = new List<string>();
            dialogs.ConfirmLeaveTiming = warning => { leaveWarnings.Add(warning); return Task.FromResult(false); };
            Assert.False(await vm.Navigation.ConfirmLeavingTimingAsync());
            Assert.StartsWith("1 competitor is on course.", Assert.Single(leaveWarnings), StringComparison.Ordinal);
            dialogs.ConfirmLeaveTiming = null;
            await Finish("12:02:18.5467", 5);
            Assert.Equal(1342, vm.Timing.FinishedTimingRows.Single(x => x.Bib == a).Result.Hundredths);
            await vm.Timing.StopTimingAsync();
            window.Close();
        }
        finally
        {
            if (Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-race-ui") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, true); }
        }
    }
}
