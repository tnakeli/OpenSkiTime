using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Diagnostics;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task FailureRecoveryKeepsReceivingDuringClickCommandTimerAndTaskErrors() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        var folder = Path.Combine(Path.GetDirectoryName(workspace.FilePath!)!, "diagnostics");
        using var failures = new DesktopFailures(folder);
        failures.Attach(vm, workspace);
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        await BenchUntilAsync(vm, () => device.Open == 1);
        var connections = device.Opened;
        await device.SendAsync(" 0001 C0 12:00:10.0000\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 1);
        var button = new Button { Name = "SyntheticAction", Content = "Private value" };
        var window = new Window { Content = button, Width = 200, Height = 120 };
        window.Show();
        try
        {
            Task? sent = null;
            void ThrowOnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
            {
                sent = device.SendAsync(" 0002 C1 12:00:20.0000\r").AsTask();
                throw new InvalidOperationException(@"Private value C:\Users\private\series.ost", new ArgumentOutOfRangeException("index"));
            }
            button.Click += ThrowOnClick;
            Dispatcher.UIThread.Post(() => PressSettingsControl(window, button));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("UI error (1)", vm.AuditTrail.FailureNotice, StringComparison.Ordinal);
            await sent!;
            var first = Assert.Single(FailureReports.Files(folder));
            var text = await File.ReadAllTextAsync(first.FullName);
            Assert.Contains("SyntheticAction", text, StringComparison.Ordinal);
            Assert.Contains("ThrowOnClick", text, StringComparison.Ordinal);
            Assert.Contains("ArgumentOutOfRangeException", text, StringComparison.Ordinal);
            Assert.Contains("A active=True", text, StringComparison.Ordinal);
            Assert.Contains(vm.Series.CurrentSeries!.Id.ToString(), text, StringComparison.Ordinal);
            Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
            button.Click -= ThrowOnClick;
            button.Command = new RelayCommand(() => throw new FormatException());
            for (var i = 0; i < 2; i++)
            {
                Dispatcher.UIThread.Post(() => PressSettingsControl(window, button));
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Contains("UI error (2)", vm.AuditTrail.FailureNotice, StringComparison.Ordinal);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
            timer.Tick += DesktopFailures.TimerTick(() => { timer.Stop(); throw new InvalidOperationException(); }, failures);
            timer.Start();
            await BenchUntilAsync(vm, () => !timer.IsEnabled);
            var reports = FailureReports.Files(folder);
            Assert.Equal(3, reports.Length);
            Assert.Contains(reports, file => File.ReadAllText(file.FullName).Contains("Occurrence 2 at", StringComparison.Ordinal));
            await DesktopFailures.ObserveAsync(Task.Run(() => throw new FormatException()), failures);
            Assert.Equal(4, FailureReports.Files(folder).Length);
            await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 2);
            void BrokenRow(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) =>
                throw new InvalidOperationException("Synthetic failure refreshing timestamps");
            // A drag postpones rebuilding timestamps while the writer and real timer keep running.
            vm.Timing.IsTimingDragging = true;
            vm.Timing.TimestampRows.CollectionChanged += BrokenRow;
            try
            {
                await device.SendAsync(" 0003 C1 12:00:30.0000\r");
                await BenchUntilAsync(vm, () => workspace.Timing!.SavedPackets == 3 && workspace.Timing.Pending == 0);
                DesktopFailures.TimerTick(() => vm.Timing.IsTimingDragging = false, failures)(null, EventArgs.Empty);
                Assert.False(vm.Timing.IsRefreshingTimingUi);
                Assert.Equal(5, FailureReports.Files(folder).Length);
            }
            finally { vm.Timing.TimestampRows.CollectionChanged -= BrokenRow; }
            vm.Timing.RefreshTiming();
            await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 3 && workspace.Timing!.Pending == 0);
            Assert.Equal(3, (await workspace.ReadTimingAsync(workspace.Timing!.ListId!.Value)).Packets.Count);
            Assert.Equal(connections, device.Opened);
            Assert.True(vm.Timing.IsTimingConnected);
        }
        finally { window.Close(); }
    });

    [AvaloniaFact]
    public async Task FailureRecoveryOffersReviewedReportsWithoutASeriesOrAdvancedMode()
    {
        var root = AuditFolder();
        try
        {
            var destination = Path.Combine(root, "debug.zip");
            var now = DateTimeOffset.Now;
            using (var killed = new DesktopSession(root))
            {
                Assert.Empty(killed.Start(now));
                killed.Heartbeat(now, true);
                using var second = new DesktopSession(root);
                Assert.Empty(second.Start(now));
                second.End();
            }
            Assert.True(FailureReports.Save("Radio", "Unhandled exception", new InvalidOperationException("Sequence contains no elements"), "", now, root));
            Assert.True(FailureReports.Save("USB", "Older", null, "", now.AddDays(-2), root));
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { ExportPath = destination }, recentSeriesStore: new(root),
                uiPreferencesStore: new(root), debugBundleExporter: new(new SqliteAuditTrailReader(), Path.Combine(root, "missing"), root));
            using var failures = new DesktopFailures(root);
            failures.Attach(vm, workspace);
            Assert.Contains("closed unexpectedly", vm.AuditTrail.FailureNotice, StringComparison.Ordinal);
            Assert.Contains("device memory", vm.AuditTrail.FailureNotice, StringComparison.Ordinal);
            vm.AuditTrail.SelectedAuditTab = 2;
            await vm.AuditTrail.RefreshAuditCommand.ExecuteAsync(null);
            var report = Assert.Single(vm.AuditTrail.AuditLogEvents, item => item.Event == "Radio · Unhandled exception");
            vm.AuditTrail.SelectedLocalAuditLog = new("not-a-worker.log", 0);
            var reading = vm.AuditTrail.ShowLocalAuditLogCommand.ExecuteAsync(null);
            vm.AuditTrail.SelectedDiagnostic = report;
            await reading;
            Assert.Contains("Sequence contains no elements", vm.AuditTrail.AuditEnvironment, StringComparison.Ordinal);
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 680, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                Assert.False(vm.AuditTrail.AdvancedMode);
                PressSettingsControl(window, window.FindControl<Button>("FailureBundleButton")!);
                var dialog = Assert.Single(window.OwnedWindows.OfType<DebugBundleDialog>());
                await vm.AuditTrail.PreviewReady;
                dialog.UpdateLayout();
                Assert.True(vm.AuditTrail.IncludeFailures);
                vm.AuditTrail.ReviewedFailure = vm.AuditTrail.ReviewedFailures.Single(item => item.Event.StartsWith("Radio", StringComparison.Ordinal));
                Assert.True(dialog.FindControl<CheckBox>("IncludeFailuresBox")!.IsEffectivelyVisible);
                Assert.Contains("Sequence contains no elements", vm.AuditTrail.FailurePreview, StringComparison.Ordinal);
                Assert.DoesNotContain(vm.AuditTrail.ReviewedFailures, item => item.Event.Contains("Older", StringComparison.Ordinal));
                foreach (var file in FailureReports.Files(root)) { file.Delete(); }
                await vm.AuditTrail.SaveDebugBundleCommand.ExecuteAsync(null);
                using var zip = ZipFile.OpenRead(destination);
                Assert.Equal(2, zip.Entries.Count(e => e.FullName.StartsWith("diagnostics/failure-", StringComparison.Ordinal)));
                dialog.Close();
            }
            finally { window.Close(); }
            failures.Dispose();
            using var clean = new DesktopSession(root);
            Assert.Empty(clean.Start(now));
            clean.End();
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FailureReportsRemainBoundedIgnoreUnrelatedEventsAndFailSafely()
    {
        var root = AuditFolder();
        try
        {
            var now = DateTimeOffset.Now;
            var obstruction = Path.Combine(root, "file");
            File.WriteAllText(obstruction, "keep");
            Assert.False(FailureReports.Save("Desktop", "UI", new IOException(), "", now, obstruction));
            Assert.Equal("keep", File.ReadAllText(obstruction));
            var xml = $"""
                <Events><Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
                <System><Provider Name="Application Hang"/><TimeCreated SystemTime="{now:O}"/><EventID>1002</EventID></System>
                <EventData><Data>C:\private\OpenSkiTime.Desktop.exe</Data><Data Name="ProcessId">0x10</Data></EventData>
                </Event></Events>
                """;
            DesktopSession.RecordWindowsEvents(xml, root, 15, now.AddMinutes(-1), now);
            Assert.Empty(FailureReports.Files(root));
            DesktopSession.RecordWindowsEvents(xml, root, 16, now.AddMinutes(-1), now);
            var file = Assert.Single(FailureReports.Files(root));
            Assert.DoesNotContain("private", File.ReadAllText(file.FullName), StringComparison.Ordinal);
            File.SetLastWriteTimeUtc(file.FullName, now.UtcDateTime.AddDays(-15));
            for (var i = 0; i < 101; i++) { File.WriteAllText(Path.Combine(root, $"failure-{Guid.NewGuid():N}.txt"), "synthetic"); }
            FailureReports.Prune(root, now);
            Assert.Equal(100, FailureReports.Files(root).Length);
            Assert.False(File.Exists(file.FullName));
            foreach (var report in FailureReports.Files(root)) { using var stream = report.OpenWrite(); stream.SetLength(FailureReports.MaximumBytes); }
            FailureReports.Prune(root, now);
            Assert.Equal(32, FailureReports.Files(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }
}
