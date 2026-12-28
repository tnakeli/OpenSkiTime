using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // A device that stays attached: whoever opens it receives what it sends from then on.
    private sealed class BenchTimy : IDisposable
    {
        private readonly Func<TimingConnection, ITimingSource?>? _previous = TimingSourceFactory.TestSource;
        private Func<TransportPacket, ValueTask>? _receive;
        public int Opened { get; private set; }
        public int MostOpen { get; private set; }
        public int Open { get; private set; }

        public BenchTimy() => TimingSourceFactory.TestSource = x => x.Source == TimingSourceType.TimyUsb ? new Source(this) : NoDeviceInTests.Silent(x);
        public void Dispose() => TimingSourceFactory.TestSource = _previous;
        public ValueTask SendAsync(string line) => _receive?.Invoke(new("alge-ascii/v1", "Timy:1", "1", Encoding.ASCII.GetBytes(line))) ?? ValueTask.CompletedTask;

        private sealed class Source(BenchTimy device) : ITimingSource
        {
            public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
            {
                device.Opened++; device.Open++; device.MostOpen = Math.Max(device.MostOpen, device.Open);
                device._receive = receive;
                status("Connected · Timy 1");
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { device._receive = null; device.Open--; }
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async Task BenchUntilAsync(DesktopViewModels vm, Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) { await Task.Delay(20, timeout.Token); vm.Timing.RefreshTiming(); Dispatcher.UIThread.RunJobs(); }
    }

    private static async Task InTimingListeningRunAsync(Func<SeriesWorkspace, DesktopViewModels, BenchTimy, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-listening", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var device = new BenchTimy();
            var (workspace, vm) = await CreateTimingRunAsync(root);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            await test(workspace, vm, device);
            Assert.InRange(device.MostOpen, 0, 1); // never opened twice at the same time
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task TimingIsReceivedWhileItsViewIsOpenAndSettingsOnlyShowSignals() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        // Nothing is chosen yet: the view says so and can be opened again after choosing.
        Assert.False(vm.Timing.IsTimingConnected);
        Assert.Contains("No timing devices are chosen", vm.Timing.TimingProblem, StringComparison.Ordinal);
        Assert.Equal(0, device.Opened);

        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        await BenchUntilAsync(vm, () => device.Open == 1);
        await device.SendAsync(" 0001 C3 12:00:00.0000\r");
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
        vm.TimingSettings.RefreshTimingRoleSignals();
        Assert.Equal("C3 12:00:00.00", vm.TimingSettings.TimingStartRole.SignalText);
        Assert.Contains("not recorded", vm.Timing.TimingConnection, StringComparison.Ordinal);
        Assert.Empty((await workspace.ReadTimingAsync(workspace.Timing!.ListId!.Value)).Sessions);

        // Timing: received on HOLD, shown in Timestamps at once, also on a channel without a role.
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        Assert.Equal("", vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1);
        await device.SendAsync(" 0002 C0 12:00:10.0000\r");
        await device.SendAsync(" 0003 C3 12:00:11.0000\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 2);
        Assert.Equal(["C3 · no role · 12:00:11.0000000", "Unassigned impulse"], vm.Timing.TimestampRows.Select(x => x.Name));
        Assert.Equal("12:00:10.0000000", vm.Timing.TimestampRows[1].Cells[0]!.Time);
        Assert.All(vm.Timing.TimingRows, x => Assert.Equal("Ready", x.Status));

        // Any other view: the device is released and nothing is received.
        await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
        var bib = vm.Timing.TimingRows[0].Bib;
        await device.SendAsync($" {bib:0000}* C0 12:00:20.0000\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "On course");
        vm.Navigation.ShowCompetitionsCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        Assert.False(vm.Timing.IsTimingConnected);
        Assert.Equal(0, device.Open);
        Assert.Contains("1 competitor(s) on course", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.True((await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value)).Sessions.All(x => x.CleanStop));
        var packets = (await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value)).Packets.Count;
        await device.SendAsync(" 0005 C1 12:00:30.0000\r");
        Assert.Equal(packets, (await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value)).Packets.Count);

        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        Assert.False(vm.Timing.StartInputOn);
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task AWrongDeviceInTimingIsCorrectedInSettingsWithoutAnyConnectStep() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        // Opened with the simulator by mistake: nothing was received, so the run stays a real one.
        UseSimulatorTiming(vm);
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.Mt1SerialLabel; // no COM port chosen yet
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        Assert.False(vm.Timing.IsTimingConnected);
        Assert.Contains("COM port", vm.Timing.TimingProblem, StringComparison.Ordinal);
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.TimyUsbLabel;
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        Assert.False(vm.Timing.HasTimingProblem);
        Assert.False(workspace.Timing!.IsSimulation);
        await BenchUntilAsync(vm, () => device.Open == 1);
    });

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimingStartsAgainAfterStorageTroubleWhileLeavingTheView(bool closing) => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.Mt1SerialLabel; vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.TimyUsbLabel; // chosen by the operator
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1);
        var saved = workspace.Timing!.SavedPackets;
        await using (var blocker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={workspace.FilePath};Pooling=False"))
        {
            await blocker.OpenAsync();
            await using (var block = blocker.CreateCommand()) { block.CommandText = "BEGIN EXCLUSIVE"; await block.ExecuteNonQueryAsync(); }
            await device.SendAsync(" 0001 C0 12:00:10.0000\r");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (workspace.Timing.Fault is null) { await Task.Delay(50, timeout.Token); }
            if (closing) { Assert.False(await vm.Timing.StopTimingForCloseAsync()); } // the window stays open on Timing
            else { vm.Navigation.ShowCompetitionsCommand.Execute(null); }
            await vm.Timing.TimingListeningTask;
            Assert.True(workspace.Timing.IsStopping); // the impulse is still waiting for storage
            await using var release = blocker.CreateCommand(); release.CommandText = "ROLLBACK"; await release.ExecuteNonQueryAsync();
        }
        vm.Timing.RetryTimingStorageCommand.Execute(null);
        if (!closing) { await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null); }
        using var restart = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!vm.Timing.IsTimingConnected) { await Task.Delay(50, restart.Token); Dispatcher.UIThread.RunJobs(); vm.Timing.RefreshTiming(); vm.Timing.RetryTimingStart(); await vm.Timing.TimingListeningTask; }
        Assert.Equal("", vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1);
        await device.SendAsync(" 0002 C0 12:00:20.0000\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 2); // nothing was lost
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task UnselectedSupportingSourcesNeverBlockThePrimaryClock() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
        await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("start");
        vm.TimingSettings.BackupTimingRoles[0].Source = "";
        vm.TimingSettings.HandTimingRoles[0].Source = "";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1 && vm.Timing.HasBackupClockProblem && vm.Timing.HasHandClockProblem);
        await device.SendAsync(" 0001 C0 12:00:00.0000\r");
        await BenchUntilAsync(vm, () => workspace.Timing!.Snapshot!.Observations.Count == 1);
        Assert.True(workspace.Timing!.IsHeld(0));
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ASlowBClockNeverDelaysTheReturnToTiming() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timy = TimingSourceFactory.TestSource!;
        TimingSourceFactory.TestSource = x => x.Source == TimingSourceType.Mt1Serial ? new SlowSource(release.Task) : timy(x);
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
        vm.TimingSettings.BackupTimingRoles[0].Source = TimingSourceTypes.Mt1SerialLabel;
        vm.TimingSettings.BackupTimingRoles[0].Port = "COM9";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        await vm.Timing.BackupClockTask;
        vm.Timing.ShowTimingDevicesCommand.Execute(null); // B starts closing and does not finish
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1);
        Assert.False(vm.Timing.BackupClockTask.IsCompleted);
        release.SetResult();
        await vm.Timing.BackupClockTask.WaitAsync(TimeSpan.FromSeconds(20));
    });

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData(true)] // B was timing and is still closing
    [InlineData(false)] // B was only shown in Timing devices and is still closing
    public async Task ADeviceMovedFromBToAIsOpenedOnceItIsReleased(bool timed) => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timy = TimingSourceFactory.TestSource!;
        var open = 0;
        TimingSourceFactory.TestSource = x => x.Source == TimingSourceType.Mt1Serial
            ? new SlowSource(release.Task, () => Assert.Equal(1, Interlocked.Increment(ref open)), () => Interlocked.Decrement(ref open)) : timy(x);
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
        vm.TimingSettings.BackupTimingRoles[0].Source = TimingSourceTypes.Mt1SerialLabel;
        vm.TimingSettings.BackupTimingRoles[0].Port = "COM9";
        if (timed) { await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1)); await vm.Timing.BackupClockTask; }
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        if (!timed) { await BenchUntilAsync(vm, () => Volatile.Read(ref open) == 1); }
        await vm.TimingSettings.ClearBackupClockCommand.ExecuteAsync(null);
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.Mt1SerialLabel;
        vm.TimingSettings.TimingStartRole.Port = "COM9";
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.Timing.IsTimingConnected);
        Assert.Contains("being released", vm.Timing.TimingProblem, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref open));
        release.SetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!vm.Timing.IsTimingConnected) { await Task.Delay(50, timeout.Token); Dispatcher.UIThread.RunJobs(); vm.Timing.RetryTimingStart(); await vm.Timing.TimingListeningTask; vm.Timing.RefreshTiming(); }
        Assert.Equal("", vm.Timing.TimingProblem);
    });

    // A device that takes its time to close.
    private sealed class SlowSource(Task release, Action? opened = null, Action? closed = null) : ITimingSource
    {
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            opened?.Invoke();
            status("Connected · slow device");
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await release; closed?.Invoke(); }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task TimingDevicesShowsSignalsAfterTheBClockHasReleasedItsDevice() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
        vm.TimingSettings.BackupTimingRoles[0].Source = TimingSourceTypes.Mt1SerialLabel;
        vm.TimingSettings.BackupTimingRoles[0].Port = "COM9";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await vm.Timing.BackupClockTask;
        Assert.True(workspace.Auxiliary!.State(AuxiliaryTimingRole.B).IsActive);
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        await BenchUntilAsync(vm, () => vm.Timing.BackupClockTask.IsCompleted && device.Open == 1);
        Assert.False(workspace.Auxiliary.State(AuxiliaryTimingRole.B).IsActive);
        Assert.Contains("not recorded", vm.Timing.TimingConnection, StringComparison.Ordinal);
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task SavingRightAfterTheFirstStartWorksInEveryView() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
        var bib = vm.Timing.TimingRows[0].Bib;
        await device.SendAsync($" {bib:0000}* C0 12:00:20.0000\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "On course");
        vm.Navigation.ShowSeriesCommand.Execute(null);
        vm.Series.Location = "Changed";
        await vm.Series.SaveSeriesCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        vm.Navigation.ShowCompetitionsCommand.Execute(null);
        vm.Competitions.SelectedCompetition = vm.Series.Competitions[0];
        vm.Competitions.CompetitionName = "Changed race";
        await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task AChangeByAnotherWindowWhileTimingWasOpenIsStillAConflict() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        Assert.True(vm.Navigation.IsTimingSection);
        await using (var other = new SeriesWorkspace(new OpenSkiTime.Persistence.SqliteSeriesFileStore(), new OpenSkiTime.Devices.AlgeDecoderFactory()))
        {
            var series = await other.OpenAsync(workspace.FilePath!);
            await other.SaveSeriesAsync(series.Values with { Organizer = "Another window" }, series.Revision);
        }
        // Timing that starts after the change must not take it over unseen.
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await BenchUntilAsync(vm, () => device.Open == 1);
        vm.Navigation.ShowSeriesCommand.Execute(null);
        vm.Series.Location = "Changed";
        await vm.Series.SaveSeriesCommand.ExecuteAsync(null);
        Assert.True(vm.Window.IsError);
        Assert.Contains("changed since", vm.Window.StatusMessage, StringComparison.Ordinal);
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task TheStartListIsOpenAgainWhenAnUnusedTimingViewWasLeftForIt() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await device.SendAsync("12:00:00.0  \r");
        await BenchUntilAsync(vm, () => vm.Timing.TimingDeviceClock == "12:00:00");
        await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        Assert.Equal(0, device.Open);
        Assert.True(vm.Draw.CanEditStartList, vm.Draw.DrawBlockReason);
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ARunWithTrainingTimesOffersToSetThemAsideForRealTiming() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        UseSimulatorTiming(vm);
        await vm.Timing.StartTimingAsync();
        var bib = vm.Timing.TimingRows[0].Bib;
        await PulseStartAsync(vm, workspace, bib, "12:00:00.0000");
        var training = workspace.Timing!.ListId!.Value;

        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.TimyUsbLabel;
        await vm.Timing.ReturnToTimingCommand.ExecuteAsync(null);
        Assert.False(vm.Timing.IsTimingConnected);
        Assert.True(vm.Timing.CanSetTrainingAside);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
        window.Show();
        try
        {
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            var note = window.FindControl<TimingView>("TimingWorkspace")!.FindControl<Border>("TimingProblemNote")!;
            Assert.True(note.IsEffectivelyVisible);
            Assert.Contains(note.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Set training times aside") && x.IsEffectivelyVisible);
            CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "timing-training-note.png");
            await vm.Timing.SetTrainingAsideCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.False(note.IsEffectivelyVisible);
        }
        finally { window.Close(); }
        Assert.NotEqual(training, workspace.Timing.ListId);
        Assert.Equal("Ready", vm.Timing.TimingRows.Single(x => x.Bib == bib).Status);
        Assert.NotEmpty((await workspace.ReadTimingAsync(training)).Packets);
    });
}
