using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task BackupSettingsAndWarningsFollowOnlyTheActiveSeries()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-backup-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "first.ost");
            var second = Path.Combine(root, "second.ost");
            var settingsPath = Path.Combine(root, "local");
            var settings = new AutomaticBackupPreferencesStore(settingsPath);
            var expectedDefault = Path.Combine(settingsPath, "Backups");
            Assert.Equal(new AutomaticBackupSettings(true, expectedDefault), settings.Load());
            var invalid = Path.Combine(root, "blocked");
            File.WriteAllText(invalid, "A file cannot hold backup folders.");
            var date = new DateOnly(2026, 12, 1);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            await workspace.CreateAsync(first, new("First series", "Synthetic", "Test club", date, date, "FIN", "2026/27"));
            await workspace.CreateAsync(second, new("Second series", "Synthetic", "Test club", date, date, "FIN", "2026/27"));
            await workspace.CloseAsync();

            var clock = new DesktopBackupClock();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = first, OpenPath = first, BackupPath = first + ".backup" },
                timeProvider: clock, recentSeriesStore: new(settingsPath), backupPreferencesStore: settings);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Show();
            try
            {
                var status = window.FindControl<TextBlock>("AutomaticBackupStatusText")!;
                Assert.False(status.IsVisible);
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                Assert.True(status.IsVisible);
                Assert.Equal("No automatic backup this session", status.Text);
                var series = await workspace.ReadAsync();
                await workspace.SaveSeriesAsync(series.Values with { Name = "Committed final name" }, series.Revision);
                vm.Window.AutomaticBackupFolder = invalid;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);
                await WaitForBackupStatusAsync(() => vm.Window.AutomaticBackupWarning);
                Assert.Contains("Automatic backup failed", status.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("Backup overdue", status.Text, StringComparison.Ordinal);
                clock.Advance(TimeSpan.FromMinutes(10));
                await WaitForBackupStatusAsync(() => status.Text?.Contains("Backup overdue", StringComparison.Ordinal) == true);
                Assert.True(vm.Window.AutomaticBackupWarning);
                Assert.Empty(window.OwnedWindows);

                await vm.Series.OpenRecentSeriesCommand.ExecuteAsync(second);
                Assert.Equal("No automatic backup this session", status.Text);
                Assert.False(vm.Window.AutomaticBackupWarning);
                Assert.Empty(window.OwnedWindows);
                await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
                Assert.False(status.IsVisible);
                Assert.Equal("", vm.Window.AutomaticBackupStatusText);
                Assert.False(vm.Window.AutomaticBackupWarning);

                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                series = await workspace.ReadAsync();
                Assert.Equal("Committed final name", series.Values.Name);
                await workspace.SaveSeriesAsync(series.Values with { Name = "Ready for backup" }, series.Revision);
                vm.Window.AutomaticBackupFolder = expectedDefault;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);
                await WaitForBackupStatusAsync(() => status.Text?.StartsWith("Last backup ", StringComparison.Ordinal) == true);
                Assert.False(vm.Window.AutomaticBackupWarning);
                vm.Window.AutomaticBackupsEnabled = false;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);
                Assert.Equal(new AutomaticBackupSettings(false, expectedDefault), new AutomaticBackupPreferencesStore(settingsPath).Load());
                vm.Window.AutomaticBackupsEnabled = true;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);

                await vm.Series.OpenRecentSeriesCommand.ExecuteAsync(second);
                Assert.Equal("No automatic backup this session", status.Text);
                Assert.False(vm.Window.AutomaticBackupWarning);
                await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
                Assert.False(status.IsVisible);
                Assert.Equal("", vm.Window.AutomaticBackupStatusText);

                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                var beforeClose = await workspace.ReadAsync();
                await workspace.SaveSeriesAsync(beforeClose.Values with { Name = "Committed immediately before window close" },
                    beforeClose.Revision);
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.False(workspace.IsOpen);
                Assert.False(File.Exists(first + "-wal"));
                Assert.False(File.Exists(first + "-shm"));
                var portable = Path.Combine(root, "portable.ost");
                File.Copy(first, portable);
                var restored = await workspace.OpenAsync(portable);
                Assert.Equal("Committed immediately before window close", restored.Values.Name);
            }
            finally
            {
                if (!closed.Task.IsCompleted)
                {
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task BackupFailureAndRecoveryDoNotInterruptDesktopTimingCapture()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-backup-capture", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new AutomaticBackupPreferencesStore(root);
            var (workspace, vm) = await CreateTimingRunAsync(root, backupPreferencesStore: settings);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            try
            {
                UseSimulatorTiming(vm);
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                var listId = workspace.Timing!.ListId!.Value;
                var source = workspace.FilePath!;
                vm.Timing.SimulationTime = "12:00:00.1234567";
                await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
                await WaitForBackupStatusAsync(() => workspace.Timing.Snapshot!.Observations.Count == 1);

                var blocked = Path.Combine(root, "blocked");
                File.WriteAllText(blocked, "A file cannot hold backup folders.");
                vm.Window.AutomaticBackupFolder = blocked;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);
                await WaitForBackupStatusAsync(() => vm.Window.AutomaticBackupWarning);
                Assert.True(vm.Timing.IsTimingConnected);
                Assert.True(workspace.Timing.IsActive);

                vm.Timing.SimulationTime = "12:01:00.7654321";
                await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
                await WaitForBackupStatusAsync(() => workspace.Timing.Snapshot!.Observations.Count == 2);
                vm.Window.AutomaticBackupFolder = settings.Defaults.Directory;
                await vm.Window.SaveAutomaticBackupSettingsCommand.ExecuteAsync(null);
                await WaitForBackupStatusAsync(() => !vm.Window.AutomaticBackupWarning
                    && vm.Window.AutomaticBackupStatusText.StartsWith("Last backup ", StringComparison.Ordinal));
                Assert.True(vm.Timing.IsTimingConnected);
                Assert.Equal(2, (await workspace.ReadTimingAsync(listId)).Packets.Count);

                await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
                Assert.False(workspace.IsOpen);
                await using var restored = new SeriesWorkspace(new SqliteSeriesFileStore());
                await restored.OpenAsync(source);
                Assert.Equal(2, (await restored.ReadTimingAsync(listId)).Packets.Count);
            }
            finally
            {
                if (workspace.IsOpen) { await vm.Series.CloseSeriesCommand.ExecuteAsync(null); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ResultsApprovalSchedulesAVerifiedBackupWithTheApproval()
    {
        using var handler = new FisHandler(_ => throw new InvalidOperationException("Save to XML never sends."));
        var (folder, _, workspace, vm, competition) = await FisXmlRaceAsync(handler, automaticBackups: true);
        try
        {
            await vm.Results.SaveFisXmlCommand.ExecuteAsync(null);
            var expected = Assert.Single(await workspace.ReadApprovedResultsAsync(competition));
            await WaitForBackupStatusAsync(() => vm.Window.AutomaticBackupStatusText.StartsWith("Last backup ", StringComparison.Ordinal));
            var path = Assert.Single(Directory.GetFiles(Path.Combine(folder, "Backups"), "*.ost", SearchOption.AllDirectories));
            await using var restored = new SeriesWorkspace(new SqliteSeriesFileStore());
            await restored.OpenAsync(path);
            var actual = Assert.Single(await restored.ReadApprovedResultsAsync(competition));
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Xml, actual.Xml);
        }
        finally
        {
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            vm.Dispose();
            await workspace.DisposeAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ApprovedTimingReportSchedulesABackupWithTheApproval()
    {
        var fixture = await BuildExtraImpulseFixtureAsync();
        using var handler = new FisHandler(_ => throw new InvalidOperationException("Save to XML never sends."));
        using var http = new HttpClient(handler);
        using var vm = NewExtraImpulseViewModel(fixture, http, automaticBackups: true);
        try
        {
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync((await fixture.Workspace.ReadAsync()).Competitions[0]);
            vm.TimingReport.ReportReviewed = true;
            vm.TimingReport.ReportCertified = true;
            Assert.True(await vm.TimingReport.FlushTimingReportAsync());

            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            var expected = Assert.Single(await fixture.Workspace.ReadApprovedTimingReportsAsync(fixture.CompetitionId));
            await WaitForBackupStatusAsync(() => vm.Window.AutomaticBackupStatusText.StartsWith("Last backup ", StringComparison.Ordinal));
            var path = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Folder, "Backups"), "*.ost", SearchOption.AllDirectories));
            await using var restored = new SeriesWorkspace(new SqliteSeriesFileStore());
            await restored.OpenAsync(path);
            var actual = Assert.Single(await restored.ReadApprovedTimingReportsAsync(fixture.CompetitionId));
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Xml, actual.Xml);
        }
        finally
        {
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            await fixture.Workspace.DisposeAsync();
            Directory.Delete(fixture.Folder, recursive: true);
        }
    }

    private static async Task WaitForBackupStatusAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) { await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token); }
    }

    private sealed class DesktopBackupClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly HashSet<ManualTimer> _timers = [];
        private long _ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_gate)
            {
                var now = Interlocked.Add(ref _ticks, by.Ticks);
                due = _timers.Where(timer => timer.Due <= now).ToArray();
                foreach (var timer in due) { timer.Change(timer.Period, timer.Period); }
            }
            foreach (var timer in due) { timer.Fire(); }
        }

        private sealed class ManualTimer(DesktopBackupClock clock, Action callback) : ITimer
        {
            public long Due { get; private set; }
            public TimeSpan Period { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate)
                {
                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock.GetTimestamp() + dueTime.Ticks;
                        Period = period;
                        clock._timers.Add(this);
                    }
                }
                return true;
            }

            public void Fire() => callback();
            public void Dispose() { lock (clock._gate) { clock._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
