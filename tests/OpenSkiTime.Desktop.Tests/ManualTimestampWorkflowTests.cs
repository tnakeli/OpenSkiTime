using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
    private static void DoubleClick(Window window, Visual target, Point at)
    {
        window.UpdateLayout();
        var point = target.TranslatePoint(at, window)!.Value;
        for (var i = 0; i < 2; i++) { window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); }
        Dispatcher.UIThread.RunJobs();
    }

    private static DataGridColumnHeader TimestampHeader(TimingView view, string header) => view.FindControl<DataGrid>("TimestampsGrid")!
        .GetVisualDescendants().OfType<DataGridColumnHeader>().Single(x => Equals(x.Content, header) && x.IsVisible);

    private static async Task TypeManualTimestampAsync(Window window, TimingView view, string time)
    {
        var box = view.FindControl<TextBox>("ManualTimestampTime")!;
        Assert.True(box.IsFocused); // typing starts immediately after the double-click
        box.Text = time;
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        var vm = Assert.IsType<TimingViewModel>(view.DataContext).Views;
        if (vm.Timing.SaveManualTimestampCommand.ExecutionTask is { } saving) { await saving; }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task DoubleClickingATimestampColumnAddsAnAuditedManualTimeMarkedWithM()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-manual-timestamp-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic-Manual-Time.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 1, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Test 2000", 2000, 2000, null, 0), revision)).Revision;
            for (var i = 0; i < 2; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Synthetic club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" }, fisStore: cache,
                recentSeriesStore: new RecentSeriesStore(root), timingPreferencesStore: new TimingPreferencesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 850 };
            window.Show();
            var view = window.FindControl<TimingView>("TimingWorkspace")!;
            var grid = view.FindControl<DataGrid>("TimestampsGrid")!;
            var editor = view.FindControl<Border>("ManualTimestampEditor")!;
            Assert.Empty(vm.Timing.TimestampRows);
            Assert.False(editor.IsVisible);
            var bib = vm.Timing.TimingRows[0].Bib;

            // No device and no timestamps yet: double-click the empty START column.
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var startHeader = TimestampHeader(view, "START");
            var x = startHeader.TranslatePoint(new Point(startHeader.Bounds.Width / 2, 0), grid)!.Value.X;
            DoubleClick(window, grid, new Point(x, grid.Bounds.Height - 8));
            Assert.True(editor.IsVisible, vm.Window.StatusMessage);
            Assert.Equal("Start", view.FindControl<TextBlock>("ManualTimestampPositionText")!.Text);
            Assert.Equal(TimingViewModel.DefaultManualTimestampReason, vm.Timing.ManualTimestampReason);
            await TypeManualTimestampAsync(window, view, "12:00:00.00");
            Assert.False(editor.IsVisible);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var startRow = Assert.Single(vm.Timing.TimestampRows);
            Assert.Equal("Unassigned manual time", startRow.Name);
            var startCell = Assert.IsType<TimingTimestampCell>(startRow.Cells[0]);
            Assert.True(startCell.IsManual);
            Assert.Equal("12:00:00.0000000", startCell.Time);
            Assert.True(grid.IsFocused || grid.IsKeyboardFocusWithin);

            // The row's empty FINISH cell opens the editor for the finish; invalid input keeps the editor and saves nothing.
            window.UpdateLayout();
            var finishCell = grid.GetVisualDescendants().OfType<Border>()
                .First(b => TimingView.GetTimestampChannel(b) == 1 && b.Bounds.Width > 0);
            DoubleClick(window, finishCell, new Point(4, 4));
            Assert.True(editor.IsVisible);
            Assert.Equal("Finish", vm.Timing.ManualTimestampPosition);
            var audit = workspace.Timing!.Snapshot!.AuditVersion;
            await TypeManualTimestampAsync(window, view, "12:00:41");
            Assert.True(editor.IsVisible);
            Assert.True(vm.Timing.HasManualTimestampError);
            Assert.Equal(audit, workspace.Timing.Snapshot!.AuditVersion);
            await TypeManualTimestampAsync(window, view, "12:00:41.2345");
            Assert.False(editor.IsVisible);
            Assert.Equal(2, vm.Timing.TimestampRows.Count);

            // Escape cancels without saving after opening the editor from the space below FINISH.
            var finishHeader = TimestampHeader(view, "FINISH");
            var finishX = finishHeader.TranslatePoint(new Point(finishHeader.Bounds.Width / 2, 0), grid)!.Value.X;
            DoubleClick(window, grid, new Point(finishX, grid.Bounds.Height - 8));
            Assert.True(editor.IsVisible);
            Assert.Equal("Finish", vm.Timing.ManualTimestampPosition);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.IsVisible);
            Assert.Equal(2, vm.Timing.TimestampRows.Count);

            // Keyboard: F2 opens the editor for the grid's current column.
            grid.SelectedItem = vm.Timing.TimestampRows[0];
            grid.CurrentColumn = grid.Columns.Single(c => Equals(c.Header, "START"));
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.IsVisible);
            Assert.Equal("Start", vm.Timing.ManualTimestampPosition);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.IsVisible);

            // A manual timestamp is rendered with a small m and assigned like any other timestamp.
            var finishPoint = finishHeader.TranslatePoint(new Point(55, finishHeader.Bounds.Height / 2), window)!.Value;
            window.MouseDown(finishPoint, MouseButton.Left);
            window.MouseUp(finishPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Contains(finishHeader.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "FINISH ↑");
            Assert.NotNull(vm.Timing.TimestampRows[0].Cells[21]);
            Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "m" && t.Classes.Contains("manualTimestampMark"));
            var keys = workspace.Timing.Snapshot!.Observations.Select(o => o.Observation.Key).ToArray();
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(bib)!, keys[0]);
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(bib)!, keys[1]);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var row = vm.Timing.TimingRows.Single(r => r.Bib == bib);
            Assert.Equal("0:41.23 m", row.DisplayTime);
            Assert.Equal("0:41.23 m", row.Clock.Time);
            Assert.Contains(vm.Timing.TimestampRows, r => r.Bib == bib && r.Cells[0]!.IsManual && r.Cells[21]!.IsManual);

            var saved = await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value);
            Assert.Empty(saved.Packets);
            var entries = saved.Audit.Where(a => a.After.Kind == DecisionKind.ManualTime).ToArray();
            Assert.Equal(2, entries.Length);
            Assert.All(entries, a => Assert.Equal((vm.Timing.TimingOperator, TimingViewModel.DefaultManualTimestampReason), (a.Operator, a.Reason)));
            vm.Timing.ShowTimingHistory = true;
            Assert.Contains(vm.Timing.TimingHistory, h => h.Summary.Contains("Manual Finish 12:00:41.2345000", StringComparison.Ordinal));
            window.Close();
        }
        finally
        {
            if (Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-manual-timestamp-ui") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, true); }
        }
    }

    [AvaloniaFact]
    public async Task ButtonAndContextMenuOpenTheManualTimestampEditorAndCancelLeavesDataUnchanged()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-manual-timestamp-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic-Manual-Entry.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 1, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Test 2000", 2000, 2000, null, 0), revision)).Revision;
            for (var i = 0; i < 2; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Synthetic club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" }, fisStore: cache,
                recentSeriesStore: new RecentSeriesStore(root), timingPreferencesStore: new TimingPreferencesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 850 };
            window.Show();
            var view = window.FindControl<TimingView>("TimingWorkspace")!;
            var grid = view.FindControl<DataGrid>("TimestampsGrid")!;
            var editor = view.FindControl<Border>("ManualTimestampEditor")!;
            Assert.Empty(vm.Timing.TimestampRows);
            Assert.False(editor.IsVisible);

            var bib = vm.Timing.TimingRows[0].Bib;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var button = view.FindControl<Button>("EnterManualTimestamp")!;
            Assert.True(button.IsVisible);
            Assert.NotEqual("SaveManualTimestamp", button.Name);
            Assert.NotEqual(view.FindControl<Button>("SaveManualTimestamp")!.Content, button.Content);
            var audit = workspace.Timing!.Snapshot!.AuditVersion;

            // Button: choose Start, cancel with Escape: nothing is stored.
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(["Start", "Finish"], view.ManualTimestampMenu!.Items.OfType<MenuItem>().Select(x => x.Header!.ToString()!).ToArray());
            view.ManualTimestampMenu.Items.OfType<MenuItem>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.IsVisible);
            Assert.Equal("Start", vm.Timing.ManualTimestampPosition);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.IsVisible);
            Assert.Empty(vm.Timing.TimestampRows);
            Assert.Equal(audit, workspace.Timing.Snapshot!.AuditVersion);

            // Button: choose Start and save 12:00:00.00.
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            view.ManualTimestampMenu!.Items.OfType<MenuItem>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            await TypeManualTimestampAsync(window, view, "12:00:00.00");
            Assert.False(editor.IsVisible);

            // Context menu on the empty area lists every position; Finish opens the Finish editor.
            grid.ContextMenu!.Open(grid);
            Dispatcher.UIThread.RunJobs();
            var entries = grid.ContextMenu.Items.OfType<MenuItem>().Select(x => x.Header?.ToString()).Where(x => x!.StartsWith("Enter ", StringComparison.Ordinal)).Select(x => x!).ToArray();
            Assert.Equal(["Enter Start time…", "Enter Finish time…"], entries);
            grid.ContextMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "Enter Finish time…")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            grid.ContextMenu.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.IsVisible);
            Assert.Equal("Finish", vm.Timing.ManualTimestampPosition);
            await TypeManualTimestampAsync(window, view, "12:00:41.23");
            Assert.False(editor.IsVisible);

            // Real right-clicks on the START and FINISH cells offer only the clicked position and cancelling changes nothing.
            window.UpdateLayout();
            var auditBefore = workspace.Timing.Snapshot!.AuditVersion;
            foreach (var (channel, label) in new[] { (0, "Enter Start time…"), (1, "Enter Finish time…") })
            {
                var target = grid.GetVisualDescendants().OfType<Border>()
                    .First(b => TimingView.GetTimestampChannel(b) == channel && b.Tag is TimingTimestampCell && b.Bounds.Width > 0);
                var at = target.TranslatePoint(new Point(8, 8), window)!.Value;
                window.MouseDown(at, MouseButton.Right);
                window.MouseUp(at, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.True(grid.ContextMenu!.IsOpen);
                var offered = grid.ContextMenu.Items.OfType<MenuItem>().Select(x => x.Header?.ToString()!)
                    .Where(x => x.StartsWith("Enter ", StringComparison.Ordinal)).ToArray();
                Assert.Equal([label], offered);
                grid.ContextMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, label)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                grid.ContextMenu.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.True(editor.IsVisible);
                Assert.Equal(channel == 0 ? "Start" : "Finish", vm.Timing.ManualTimestampPosition);
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.False(editor.IsVisible);
            }
            Assert.Equal(auditBefore, workspace.Timing.Snapshot!.AuditVersion);

            // Assignment gives the independent net time and two ManualTime audit records.
            var keys = workspace.Timing.Snapshot!.Observations.Select(o => o.Observation.Key).ToArray();
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(bib)!, keys[0]);
            await DropTimingRacer(view, vm.Timing.CreateTimingDrag(bib)!, keys[1]);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal("0:41.23 m", vm.Timing.TimingRows.Single(r => r.Bib == bib).DisplayTime);
            var saved = await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value);
            var manual = saved.Audit.Where(a => a.After.Kind == DecisionKind.ManualTime).ToArray();
            Assert.Equal(2, manual.Length);
            Assert.Equal([(0, TimeSpan.FromHours(12).Ticks), (1, TimeSpan.FromHours(12).Ticks + 412_300_000L)],
                manual.Select(a => (a.After.Timestamp!.Channel, a.After.Timestamp.DeviceTicks % TimeSpan.TicksPerDay)).OrderBy(x => x.Channel).ToArray());
            Assert.All(manual, a => Assert.Equal((vm.Timing.TimingOperator, TimingViewModel.DefaultManualTimestampReason), (a.Operator, a.Reason)));
            Assert.Empty(saved.Packets);
            window.Close();
        }
        finally
        {
            if (Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-manual-timestamp-ui") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, true); }
        }
    }
}
