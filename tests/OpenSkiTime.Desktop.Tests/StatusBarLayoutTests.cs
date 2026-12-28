using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class StatusBarLayoutTests
{
    private const string LongMessage = "Finish impulse at 10:15:42.3180 ignored: it was not assigned to a competitor and stays in the audit trail with the operator and reason";
    private const string HoldMessage = "HOLD finish: bib 12 is held until the next impulse is assigned or the hold is released by the operator";

    private static TimingGridRow Row()
    {
        var athlete = new DrawEntrant(Guid.NewGuid(), new("LONGSURNAME-EXAMPLE", "Alexandra-Maria", 2000, "100001", "FIN", "Synthetic", Gender.Female), 1);
        var result = new TimingResult(new StartListEntry(1, 12, athlete, "Draw"), TimingStatus.OnCourse, null, null, "start", null, "");
        return new TimingGridRow(result, null, null);
    }

    private static Rect Bounds(Control control, Visual root) => new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    [AvaloniaTheory]
    [InlineData(false, LongMessage)]
    [InlineData(true, LongMessage)]
    [InlineData(false, HoldMessage)]
    [InlineData(true, HoldMessage)]
    public async Task TimingStatusBarKeepsFeedbackSelectionAndSummarySeparate(bool captureLabel, string message)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new MainWindow { Width = 980, Height = 680, WindowState = WindowState.Normal };
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        window.DataContext = vm;
        window.Show();
        try
        {
            vm.Navigation.ActiveSection = WorkspaceSection.Timing;
            var row = Row();
            vm.Timing.TimingRows.Add(row);
            vm.Timing.SelectTimingBibs([12], 12);
            vm.Timing.TimingSummary = "24 starters · 3 on course · 18 finished";
            vm.Timing.IsTimingConnected = captureLabel;
            vm.Window.StatusMessage = message;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();

            var bar = window.GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("statusBar"));
            var feedback = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == message);
            var selected = window.FindControl<TextBlock>("SelectedTimingCompetitor")!;
            var summary = window.FindControl<TextBlock>("TimingSummaryText")!;
            Assert.True(selected.IsEffectivelyVisible); Assert.True(summary.IsEffectivelyVisible);
            Assert.Equal(vm.Timing.SelectedTimingIdentity, selected.GetValue(Avalonia.Automation.AutomationProperties.NameProperty));

            var barBounds = Bounds(bar, window);
            var parts = new List<(string Name, Rect Rect)> { ("feedback", Bounds(feedback, window)), ("selected", Bounds(selected, window)), ("summary", Bounds(summary, window)) };
            if (captureLabel)
            {
                var label = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == vm.Timing.TimingCaptureLabel && x.IsEffectivelyVisible);
                parts.Add(("capture", Bounds(label, window)));
            }
            foreach (var (name, rect) in parts)
            {
                Assert.True(rect.Width > 0 && rect.Height > 0, name + " has no size");
                Assert.True(barBounds.Contains(rect.TopLeft) && barBounds.Contains(rect.BottomRight - new Vector(0.01, 0.01)), $"{name} {rect} lies outside the status bar {barBounds}");
            }
            for (var i = 0; i < parts.Count; i++)
            {
                for (var j = i + 1; j < parts.Count; j++)
                {
                    Assert.False(parts[i].Rect.Intersects(parts[j].Rect), $"{parts[i].Name} {parts[i].Rect} overlaps {parts[j].Name} {parts[j].Rect}");
                }
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LongCaptureLabelAndVisibleBackupWarningStayInsideTheFeedbackColumn()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new MainWindow { Width = 980, Height = 680, WindowState = WindowState.Normal };
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        window.DataContext = vm;
        window.Show();
        try
        {
            vm.Navigation.ActiveSection = WorkspaceSection.Timing;
            vm.Timing.TimingRows.Add(Row());
            vm.Timing.SelectTimingBibs([12], 12);
            vm.Timing.TimingSummary = "TRAINING · 240 starters · 31 on course · 180 finished · 12 not started · 17 disqualified";
            vm.Timing.TimingConnection = "Not receiving · " + string.Join(" ", Enumerable.Repeat("no signal from the timing device on COM3 for 45 seconds", 8));
            vm.Timing.IsTimingConnected = true;
            vm.Window.AutomaticBackupStatusText = "Automatic backup is overdue: the last backup was made yesterday";
            vm.Window.AutomaticBackupWarning = true;
            vm.Window.StatusMessage = LongMessage;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();

            var bar = window.GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("statusBar"));
            var feedback = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == LongMessage);
            var label = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == vm.Timing.TimingCaptureLabel && x.IsEffectivelyVisible);
            var backup = window.FindControl<TextBlock>("AutomaticBackupStatusText")!;
            var selected = window.FindControl<TextBlock>("SelectedTimingCompetitor")!;
            var summary = window.FindControl<TextBlock>("TimingSummaryText")!;
            Assert.True(backup.IsEffectivelyVisible);

            var barBounds = Bounds(bar, window);
            var parts = new List<(string Name, Rect Rect)>
            {
                ("feedback", Bounds(feedback, window)), ("capture", Bounds(label, window)), ("backup", Bounds(backup, window)),
                ("selected", Bounds(selected, window)), ("summary", Bounds(summary, window)),
            };
            foreach (var (name, rect) in parts)
            {
                Assert.True(rect.Width > 0 && rect.Height > 0, name + " has no size");
                Assert.True(barBounds.Contains(rect.TopLeft) && barBounds.Contains(rect.BottomRight - new Vector(0.01, 0.01)), $"{name} {rect} lies outside the status bar {barBounds}");
            }
            for (var i = 0; i < parts.Count; i++)
            {
                for (var j = i + 1; j < parts.Count; j++)
                {
                    Assert.False(parts[i].Rect.Intersects(parts[j].Rect), $"{parts[i].Name} {parts[i].Rect} overlaps {parts[j].Name} {parts[j].Rect}");
                }
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OtherSectionsShowOnlyTheStatusMessage()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new MainWindow { Width = 980, Height = 680, WindowState = WindowState.Normal };
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        window.DataContext = vm;
        window.Show();
        try
        {
            vm.Navigation.ActiveSection = WorkspaceSection.Settings;
            vm.Window.StatusMessage = LongMessage;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.False(window.FindControl<TextBlock>("SelectedTimingCompetitor")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<TextBlock>("TimingSummaryText")!.IsEffectivelyVisible);
            var bar = window.GetVisualDescendants().OfType<Border>().Single(x => x.Classes.Contains("statusBar"));
            var feedback = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Text == LongMessage);
            Assert.True(feedback.IsEffectivelyVisible);
            Assert.True(Bounds(feedback, window).Right <= Bounds(bar, window).Right);
        }
        finally { window.Close(); }
    }
}
