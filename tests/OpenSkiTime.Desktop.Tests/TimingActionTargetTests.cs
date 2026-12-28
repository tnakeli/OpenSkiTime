using System.Globalization;
using System.Reflection;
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
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Keyboard and drag actions must change the competitor or impulse the operator saw. Impulses processed between screen
// refreshes, and grid changes caused by a refresh, must never redirect an action to another competitor.
public sealed class TimingActionTargetTests
{
    private static readonly DateOnly s_date = new(2026, 9, 27);
    private static long At(int hour, int minute, int second) => s_date.ToDateTime(new TimeOnly(hour, minute, second)).Ticks
        - s_date.ToDateTime(TimeOnly.MinValue).Ticks;

    [AvaloniaFact]
    public async Task TimestampIgnoreConfirmsExactSelectionAndKeepsFocusDuringCapture()
    {
        var race = await RaceAsync(2);
        try
        {
            var (vm, timing, source) = (race.Vm, race.Timing, race.Source);
            vm.Timing.TimingOperator = "Timer";
            await timing.HoldAllAsync();
            await source.PulseAsync(0, At(12, 0, 0));
            await source.PulseAsync(1, At(12, 0, 1));
            await UntilAsync(() => timing.Snapshot!.Observations.Count == 2);
            vm.Timing.RefreshTiming();
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1366, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                var grid = view.FindControl<DataGrid>("TimestampsGrid")!;
                var finish = vm.Timing.TimestampRows[0];
                var start = vm.Timing.TimestampRows[1];
                void Shortcut()
                {
                    grid.Focus();
                    window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.Control);
                    Dispatcher.UIThread.RunJobs();
                }
                void Press(IgnoreTimestampsDialog dialog, string name) =>
                    dialog.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string[] Items(IgnoreTimestampsDialog dialog) =>
                    dialog.FindControl<ItemsControl>("IgnoreTimestampItems")!.ItemsSource!.Cast<string>().ToArray();

                grid.SelectedItem = finish;
                Shortcut();
                var single = Assert.IsType<IgnoreTimestampsDialog>(view.TimestampIgnoreDialog);
                Assert.StartsWith("Finish · 12:00:01.0000000 ·", Assert.Single(Items(single)), StringComparison.Ordinal);
                single.FindControl<TextBox>("IgnoreTimestampOperator")!.Text = " ";
                Press(single, "ConfirmTimestampIgnore");
                Assert.True(single.FindControl<TextBlock>("IgnoreTimestampError")!.IsVisible);
                Assert.Empty(timing.Snapshot!.Audit);
                single.FindControl<TextBox>("IgnoreTimestampOperator")!.Text = "Timer";
                Press(single, "ConfirmTimestampIgnore");
                Assert.Same(single, view.TimestampIgnoreDialog);
                Press(single, "CancelTimestampIgnore");
                await UntilAsync(() => view.TimestampIgnoreDialog is null);
                Assert.Empty((await race.Workspace.ReadTimingAsync(timing.ListId!.Value)).Audit);

                grid.SelectedItems.Add(start);
                await source.PulseAsync(1, At(12, 0, 2));
                await UntilAsync(() => timing.Snapshot!.Observations.Count == 3);
                vm.Timing.RefreshTiming();
                Assert.Equal(new[] { finish.Key, start.Key }.Order(),
                    grid.SelectedItems.OfType<TimingTimestampRow>().Select(x => x.Key).Order());
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var cell = grid.GetVisualDescendants().OfType<Border>().Single(x =>
                    x.Tag is TimingTimestampCell stamp && stamp.Key == finish.Key && x.Bounds.Width > 0);
                var point = cell.TranslatePoint(new Point(8, 8), window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.True(grid.ContextMenu!.IsOpen);
                Assert.Equal(2, grid.SelectedItems.Count);
                var ignore = grid.ContextMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "Ignore selected timestamps…"));
                Assert.True(ignore.IsEnabled);
                ignore.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                grid.ContextMenu.Close();
                var bulk = Assert.IsType<IgnoreTimestampsDialog>(view.TimestampIgnoreDialog);
                var labels = Items(bulk);
                Assert.Equal(2, labels.Length);
                Assert.Contains(labels, x => x.StartsWith("Start · 12:00:00.0000000 ·", StringComparison.Ordinal));
                Assert.Contains(labels, x => x.StartsWith("Finish · 12:00:01.0000000 ·", StringComparison.Ordinal));
                bulk.FindControl<TextBox>("IgnoreTimestampOperator")!.Text = "Timer";
                bulk.FindControl<TextBox>("IgnoreTimestampReason")!.Text = "Synthetic stray impulses";
                Press(bulk, "ConfirmTimestampIgnore");
                await UntilAsync(() => view.TimestampIgnoreDialog is null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.True(grid.IsFocused || grid.IsKeyboardFocusWithin);
                string[] ignoredStates = ["Ignored", "Ignored", "Unassigned"];
                Assert.Equal(ignoredStates, timing.Snapshot!.Observations.Select(x => x.State));
                Shortcut();
                Assert.Null(view.TimestampIgnoreDialog);
                Assert.True(vm.Window.IsError);

                grid.SelectedItems.Clear();
                grid.SelectedItem = vm.Timing.TimestampRows.Single(x => x.Key == finish.Key);
                grid.ContextMenu.Open(grid);
                Dispatcher.UIThread.RunJobs();
                var undo = grid.ContextMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "Undo timestamp ignore"));
                Assert.True(undo.IsEnabled);
                undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                grid.ContextMenu.Close();
                await UntilAsync(() => timing.Snapshot!.Audit.Count == 4);
                Assert.All(timing.Snapshot!.Observations, x => Assert.Equal("Unassigned", x.State));

                grid.SelectedItems.Clear();
                grid.SelectedItem = vm.Timing.TimestampRows.Single(x => x.Key == finish.Key);
                grid.SelectedItems.Add(vm.Timing.TimestampRows.Single(x => x.Key == start.Key));
                Shortcut();
                var stale = Assert.IsType<IgnoreTimestampsDialog>(view.TimestampIgnoreDialog);
                Assert.Equal(2, Items(stale).Length);
                await timing.CorrectAsync(new(DecisionKind.Assignment, start.Key, Bib: race.Order[0]), "Timer", "Identified starter");
                vm.Timing.RefreshTiming();
                stale.FindControl<TextBox>("IgnoreTimestampOperator")!.Text = "Timer";
                stale.FindControl<TextBox>("IgnoreTimestampReason")!.Text = "Synthetic stale selection";
                Press(stale, "ConfirmTimestampIgnore");
                await UntilAsync(() => view.TimestampIgnoreDialog is null);
                Assert.True(vm.Window.IsError);
                Assert.Contains("selected timestamp changed", vm.Window.StatusMessage, StringComparison.Ordinal);
                Assert.Equal(5, (await race.Workspace.ReadTimingAsync(timing.ListId!.Value)).Audit.Count);
                Assert.Equal("Unassigned", timing.Snapshot!.Observations.Single(x => x.Observation.Key == finish.Key).State);

                grid.SelectedItems.Clear();
                grid.SelectedItem = vm.Timing.TimestampRows.Single(x => x.Key == finish.Key);
                var assigned = vm.Timing.TimestampRows.Single(x => x.Bib == race.Order[0]);
                grid.SelectedItems.Add(assigned);
                Shortcut();
                Assert.Null(view.TimestampIgnoreDialog);
                Assert.Contains("Select only unassigned", vm.Window.StatusMessage, StringComparison.Ordinal);

                grid.SelectedItems.Remove(assigned);
                Shortcut();
                var singleCommit = Assert.IsType<IgnoreTimestampsDialog>(view.TimestampIgnoreDialog);
                Assert.Single(Items(singleCommit));
                singleCommit.FindControl<TextBox>("IgnoreTimestampOperator")!.Text = "Timer";
                singleCommit.FindControl<TextBox>("IgnoreTimestampReason")!.Text = "Synthetic finish impulse";
                Press(singleCommit, "ConfirmTimestampIgnore");
                await UntilAsync(() => view.TimestampIgnoreDialog is null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal(finish.Key, timing.Snapshot!.Audit[^1].After.ObservationKey);
                Assert.True(timing.Snapshot.Audit[^1].After.Ignored);
                Assert.True(timing.IsActive);
            }
            finally { window.Close(); }
        }
        finally { await race.DisposeAsync(); }
    }

    [AvaloniaFact]
    public async Task NextStartDnsClassifiesOnlyTheStarterTheScreenShowed()
    {
        var race = await RaceAsync(3);
        try
        {
            var (vm, timing, source, order) = (race.Vm, race.Timing, race.Source, race.Order);
            await timing.ExpectAsync(0, null);
            vm.Timing.RefreshTiming();
            Assert.StartsWith(order[0].ToString(CultureInfo.InvariantCulture) + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            // The first starter leaves before the screen refreshes: the queue already expects the second.
            await source.PulseAsync(0, At(12, 0, 0));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[0]).Status == TimingStatus.OnCourse);
            await vm.Timing.NextStartDnsCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.DoesNotContain(timing.Snapshot!.Results, x => x.Status == TimingStatus.DNS);
            vm.Timing.RefreshTiming();
            Assert.StartsWith(order[1].ToString(CultureInfo.InvariantCulture) + " ·", vm.Timing.NextStartLabel, StringComparison.Ordinal);
            await vm.Timing.NextStartDnsCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(TimingStatus.DNS, timing.Snapshot!.Results.Single(x => x.Bib == order[1]).Status);
        }
        finally { await race.DisposeAsync(); }
    }

    [AvaloniaFact]
    public async Task IgnoreLastFinishIgnoresTheFinishTheScreenShowed()
    {
        var race = await RaceAsync(2);
        try
        {
            var (vm, timing, source, order) = (race.Vm, race.Timing, race.Source, race.Order);
            await timing.ExpectAsync(0, null);
            await timing.ExpectAsync(1, null);
            await source.PulseAsync(0, At(12, 0, 0));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[0]).Status == TimingStatus.OnCourse);
            await source.PulseAsync(0, At(12, 0, 30));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[1]).Status == TimingStatus.OnCourse);
            await source.PulseAsync(1, At(12, 0, 40)); // a false finish, given to the first racer on course
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[0]).Status == TimingStatus.Finished);
            vm.Timing.RefreshTiming();
            var shown = timing.Snapshot!.Results.Single(x => x.Bib == order[0]).FinishKey!;
            Assert.StartsWith($"Last finish · Bib {order[0]}", vm.Timing.LastFinishLabel, StringComparison.Ordinal);
            // The first racer's real finish arrives before the screen refreshes and goes to the next expected finisher.
            await source.PulseAsync(1, At(12, 1, 0));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[1]).Status == TimingStatus.Finished);
            var later = timing.Snapshot!.Results.Single(x => x.Bib == order[1]).FinishKey!;
            await vm.Timing.IgnoreLastFinishCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var snapshot = timing.Snapshot!;
            Assert.Equal("Ignored", snapshot.Observations.Single(x => x.Observation.Key == shown).State);
            Assert.Equal(order[1], snapshot.Observations.Single(x => x.Observation.Key == later).Bib);
            Assert.Equal(TimingStatus.OnCourse, snapshot.Results.Single(x => x.Bib == order[0]).Status);
        }
        finally { await race.DisposeAsync(); }
    }

    [AvaloniaFact]
    public async Task EndingADragKeepsTheOperatorsSelection()
    {
        var race = await RaceAsync(3);
        try
        {
            var (vm, timing, source, order) = (race.Vm, race.Timing, race.Source, race.Order);
            await timing.ExpectAsync(0, null);
            await source.PulseAsync(0, At(12, 0, 0));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[0]).Status == TimingStatus.OnCourse);
            vm.Timing.RefreshTiming();
            var view = new TimingView { DataContext = vm.Timing };
            var window = new Window { Width = 1366, Height = 850, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var grid = view.FindControl<DataGrid>("TimestampsGrid")!;
            grid.SelectedItem = vm.Timing.TimestampRows.Single(x => x.Bib == order[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([order[0]], vm.Timing.SelectedTimingBibs);
            // While dragging, timestamp rows are deferred; new input reorders them when the drag ends.
            vm.Timing.IsTimingDragging = true;
            await source.PulseAsync(0, At(12, 0, 30));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[1]).Status == TimingStatus.OnCourse);
            vm.Timing.RefreshTiming();
            vm.Timing.IsTimingDragging = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([order[0]], vm.Timing.SelectedTimingBibs);
            Assert.Equal(order[0], vm.Timing.SelectedTimingRow?.Bib);
            window.Close();
        }
        finally { await race.DisposeAsync(); }
    }

    [AvaloniaFact]
    public async Task TimestampHeadersSortFullPrecisionRowsAndKeepSelectionThroughLiveRefresh()
    {
        await using var race = await RaceAsync(5);
        var (vm, timing, source, order) = (race.Vm, race.Timing, race.Source, race.Order);
        var start = At(12, 0, 0);
        var finish = At(12, 1, 0);
        await timing.FollowStartOrderAsync(false);
        await source.PulseAsync(0, start + 1);
        await source.PulseAsync(0, start + 2);
        await source.PulseAsync(1, finish + 1);
        await source.PulseAsync(1, finish + 2);
        await UntilAsync(() => timing.Snapshot!.Observations.Count == 4);
        var fixtureBibs = new[] { order[1], order[0], order[0], order[1] };
        foreach (var (review, bib) in timing.Snapshot!.Observations.Zip(fixtureBibs))
        {
            Assert.Equal(ObservationKind.Impulse, review.Observation.Kind);
            await timing.CorrectAsync(new(DecisionKind.Assignment, review.Observation.Key, Bib: bib), "Test", "Synthetic assignment");
        }
        // A second device impulse at exactly the same channel/time is treated as a device correction.
        // Use operator-entered times to exercise genuinely equal values on separate rows.
        async Task AssignManualTime(int channel, string time, int bib)
        {
            var key = await timing.AddManualTimestampAsync(timing.ListId!.Value, channel, time, "Test", "Synthetic tie");
            await timing.CorrectAsync(new(DecisionKind.Assignment, key, Bib: bib), "Test", "Synthetic assignment");
        }
        await AssignManualTime(0, "12:00:00.0000002", order[2]);
        await AssignManualTime(1, "12:01:00.0000001", order[3]);
        vm.Timing.RefreshTiming();

        var view = new TimingView { DataContext = vm.Timing };
        var window = new Window { Width = 1600, Height = 900, Content = view };
        window.Show();
        try
        {
            var grid = view.FindControl<DataGrid>("TimestampsGrid")!;
            var ranking = view.FindControl<DataGrid>("RankingGrid")!;
            var selected = vm.Timing.TimestampRows.Single(row => row.Bib == order[1]);
            grid.SelectedItem = selected;
            var finishColumn = grid.Columns.Single(column => Equals(column.Header, "FINISH"));
            grid.CurrentColumn = finishColumn;
            var snapshot = timing.Snapshot;
            var startTie = new[] { order[0], order[2] }.Order().ToArray();
            var finishTie = new[] { order[0], order[3] }.Order().ToArray();

            void AssertOrder(params int[] bibs)
                => Assert.Equal(bibs, grid.ItemsSource!.OfType<TimingTimestampRow>().Select(row => Assert.IsType<int>(row.Bib)));

            void ClickHeader(string label)
            {
                var header = grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                    .Single(item => Equals(item.Content, label) && item.IsVisible);
                var point = header.TranslatePoint(new Point(20, header.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.False(view.FindControl<Border>("ManualTimestampEditor")!.IsVisible);
            }

            void AssertHeader(string active, string inactive)
            {
                var texts = grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                    .Where(header => header.IsVisible)
                    .SelectMany(header => header.GetVisualDescendants().OfType<TextBlock>())
                    .Select(text => text.Text).ToArray();
                Assert.Contains(active, texts);
                Assert.Contains(inactive, texts);
            }

            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOrder(order[3], order[2], order[1], order[0]);
            AssertHeader("START", "FINISH");
            ClickHeader("START");
            AssertOrder(order[1], startTie[0], startTie[1], order[3]);
            AssertHeader("START ↑", "FINISH");
            ClickHeader("START");
            AssertOrder(startTie[0], startTie[1], order[1], order[3]);
            AssertHeader("START ↓", "FINISH");
            ClickHeader("FINISH");
            AssertOrder(finishTie[0], finishTie[1], order[1], order[2]);
            AssertHeader("FINISH ↑", "START");
            ClickHeader("FINISH");
            AssertOrder(order[1], finishTie[0], finishTie[1], order[2]);
            AssertHeader("FINISH ↓", "START");
            Assert.Same(snapshot, timing.Snapshot);
            Assert.Same(selected, grid.SelectedItem);
            Assert.Equal(order[1], Assert.IsType<TimingGridRow>(ranking.SelectedItem).Bib);
            var midnight = s_date.ToDateTime(TimeOnly.MinValue).Ticks;
            Assert.Equal(midnight + start + 1, selected.Cells[0]!.Review.Observation.DeviceTicks);
            Assert.Equal(midnight + finish + 2, selected.Cells[21]!.Review.Observation.DeviceTicks);

            await source.PulseAsync(1, finish);
            await UntilAsync(() => timing.Snapshot!.Observations.Count == 7);
            var live = timing.Snapshot!.Observations.Single(row => row.Observation.DeviceTicks == midnight + finish);
            await timing.CorrectAsync(new(DecisionKind.Assignment, live.Observation.Key, Bib: order[4]),
                "Test", "Synthetic assignment");
            vm.Timing.RefreshTiming();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOrder(order[1], finishTie[0], finishTie[1], order[4], order[2]);
            AssertHeader("FINISH ↓", "START");
            Assert.Equal(selected.Key, Assert.IsType<TimingTimestampRow>(grid.SelectedItem).Key);
            Assert.Equal(order, timing.Snapshot!.StartOrder);

            Assert.Same(finishColumn, grid.CurrentColumn);
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Timing.ShowManualTimestampEditor);
            Assert.Equal("Finish", vm.Timing.ManualTimestampPosition);
            vm.Timing.CancelManualTimestampCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var target = vm.Timing.TimestampRows.Single(row => row.Bib == order[0]);
            grid.ScrollIntoView(target, finishColumn);
            window.UpdateLayout();
            var targetCell = grid.GetVisualDescendants().OfType<Border>().Single(border =>
                ReferenceEquals(border.Tag, target.Cells[21]) && border.Bounds.Width > 0);
            var targetPoint = targetCell.TranslatePoint(new Point(8, 8), window)!.Value;
            window.MouseDown(targetPoint, MouseButton.Right);
            window.MouseUp(targetPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.True(grid.ContextMenu!.IsOpen);
            Assert.Equal(new[] { order[0] }, vm.Timing.SelectedTimingBibs);
            grid.ContextMenu.Close();
            grid.Focus();
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            if (vm.Timing.ClassifyTimingCommand.ExecutionTask is { } classifying) { await classifying; }
            Assert.Equal(TimingStatus.DNF, timing.Snapshot!.Participants.Single(row => row.Bib == order[0]).Status);
            Assert.Equal(TimingStatus.Finished, timing.Snapshot!.Participants.Single(row => row.Bib == order[1]).Status);

            var competitionId = vm.Series.Competitions.Single().Id;
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Empty(vm.Timing.TimestampRows);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertHeader("START", "FINISH");
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(c => c.Id == competitionId), 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertOrder(order[4], order[3], order[2], order[1], order[0]);
            AssertHeader("START", "FINISH");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RefreshDoesNotSelectACompetitorAfterTheOperatorClearedTheSelection()
    {
        var race = await RaceAsync(2);
        try
        {
            var (vm, timing, source, order) = (race.Vm, race.Timing, race.Source, race.Order);
            await timing.ExpectAsync(0, null);
            vm.Timing.RefreshTiming();
            vm.Timing.SelectTimingBibs([], null); // for example an unassigned impulse row selected in Timestamps
            Assert.Null(vm.Timing.SelectedTimingRow);
            await source.PulseAsync(0, At(12, 0, 0));
            await UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == order[0]).Status == TimingStatus.OnCourse);
            vm.Timing.RefreshTiming();
            Assert.Null(vm.Timing.SelectedTimingRow);
            Assert.Empty(vm.Timing.SelectedTimingBibs);
            await vm.Timing.ClassifyTimingCommand.ExecuteAsync("DNS");
            Assert.DoesNotContain(timing.Snapshot!.Results, x => x.Status == TimingStatus.DNS);
        }
        finally { await race.DisposeAsync(); }
    }

    [AvaloniaFact]
    public async Task ClassificationEditorRefusesSeveralSelectedCompetitors()
    {
        var race = await RaceAsync(3);
        try
        {
            var (vm, timing, order) = (race.Vm, race.Timing, race.Order);
            vm.Timing.RefreshTiming();
            vm.Timing.SelectTimingBibs([order[0], order[1]], order[0]);
            vm.Timing.TimingClassification = "DNF";
            await vm.Timing.SaveTimingClassificationCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.DoesNotContain(timing.Snapshot!.Results, x => x.Status == TimingStatus.DNF);
        }
        finally { await race.DisposeAsync(); }
    }

    [Fact]
    public void ManualRunOneStatusAcceptsNamesOnly()
    {
        var entry = new StartListEntry(1, 1, new DrawEntrant(Guid.NewGuid(), new("INPUT", "Racer", 2010, "940001", "FIN", "Club", Gender.Female), 10m), "Points order");
        Assert.Throws<DomainValidationException>(() => new ResultInputRow(entry) { Status = "1" }.Read());
        Assert.Throws<DomainValidationException>(() => new ResultInputRow(entry) { Status = " 3 " }.Read());
        Assert.Equal(FinishStatus.DNS, new ResultInputRow(entry) { Status = "dns" }.Read().Status);
        Assert.Equal(5234, new ResultInputRow(entry) { Status = "Finished", Time = "52.34" }.Read().Hundredths);
    }

    [AvaloniaFact]
    public async Task Run2ListStaysExportableAfterARun1ChangeThatLeavesResultsUnchanged()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "race.ost");
            var values = new CompetitionValues("Synthetic slalom", "SL1", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
            CompetitionDetails competition;
            await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
            {
                var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
                series = await setup.SaveCompetitionAsync(null, values, series.Revision);
                competition = series.Competitions[0];
                var revision = series.Revision;
                var entrants = new List<DrawEntrant>();
                for (var i = 1; i <= 3; i++)
                {
                    var athlete = new CompetitorValues("EXPORT" + i, "Racer", 2010, (930000 + i).ToString(CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female);
                    var saved = await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                    revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, i * 10m));
                }
                var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Female, entrants, new("1327", s_date, s_date), new(), "export-seed");
                var first = (await setup.SaveStartListAsync(new(plan, revision, "Test", "Draw", DateTimeOffset.UnixEpoch))).Revisions[0];
                first = (await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Test", DateTimeOffset.UnixEpoch)).Revisions[0];
                var timing = setup.Timing!;
                await timing.SelectRunAsync(first.Id);
                var source = new SimulatorTimingSource();
                await timing.StartAsync(source, new("Test", "Synthetic", s_date, Simulation: true), "Test");
                await source.PulseAsync(1, At(12, 0, 0)); // a stray finish beam interruption, never assigned
                await UntilAsync(() => timing.Snapshot!.Observations.Count == 1);
                await timing.StopAsync();
                var stray = Assert.Single(timing.Snapshot!.Observations).Observation.Key;
                foreach (var entry in first.Plan.Entries)
                { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib), "Test", "Synthetic time"); }
                await setup.SaveStartListAsync(new(FisStartOrder.SecondRun(first, timing.Snapshot!.ToRunFinishes()), (await setup.ReadAsync()).Revision,
                    "Test", "Run 2", DateTimeOffset.UnixEpoch, TimingReplay.InputVersion(await setup.ReadTimingAsync(first.Id))));
                await timing.CorrectAsync(new(DecisionKind.Assignment, stray, Ignored: true), "Test", "Stray beam interruption");
            }
            await using var viewWorkspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(viewWorkspace, new Dialogs(path), fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(x => x.Id == competition.Id), 2));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.NotNull(vm.Draw.DrawRevision);
            Assert.True(vm.Draw.CanExportDraw);
        }
        finally { Directory.Delete(folder, true); }
    }
    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition()) { await Task.Delay(10, timeout.Token); }
    }

    private sealed record Race(string Folder, SeriesWorkspace Workspace, DesktopViewModels Vm, TimingWorkspace Timing,
        SimulatorTimingSource Source, int[] Order) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Timing.StopAsync();
            Vm.Dispose();
            await Workspace.DisposeAsync();
            Directory.Delete(Folder, true);
        }
    }

    private static async Task<Race> RaceAsync(int count)
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-action-targets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "race.ost");
        var competitionValues = new CompetitionValues("Synthetic slalom", "SL1", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
        CompetitionDetails competition;
        await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
        {
            var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
            series = await setup.SaveCompetitionAsync(null, competitionValues, series.Revision);
            competition = series.Competitions[0];
            var revision = series.Revision;
            var entrants = new List<DrawEntrant>();
            for (var i = 1; i <= count; i++)
            {
                var athlete = new CompetitorValues("TARGET" + i, "Racer", 2010, (950000 + i).ToString(CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female);
                var saved = await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, i * 10m));
            }
            var plan = FisStartOrder.FirstRun(competition.Id, competitionValues, Gender.Female, entrants, new("1327", s_date, s_date), new(), "target-seed");
            await setup.SaveStartListAsync(new(plan, revision, "Test", "Synthetic draw", DateTimeOffset.UnixEpoch));
        }
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var vm = new DesktopViewModels(workspace, new Dialogs(path), fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(x => x.Id == competition.Id), 1));
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        // The periodic screen refresh is stopped so each test decides exactly when the screen was last refreshed.
        (typeof(TimingViewModel).GetField("_timingTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm.Timing) as DispatcherTimer)?.Stop();
        var timing = workspace.Timing!;
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", s_date, Simulation: true), "Test");
        await timing.FollowStartOrderAsync(true);
        return new(folder, workspace, vm, timing, source, timing.Snapshot!.StartOrder.ToArray());
    }

    private sealed class Dialogs(string path) : IFileDialogs
    {
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(path);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(path);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(path + ".backup");
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
    }
}
