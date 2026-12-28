using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // A controllable PC clock in UTC, so local time of day is deterministic.
    private sealed class SimulatorTestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static long TimeOfDayTicks(string text) => TimingTime.TryTimeOfDay(text, out var ticks, out _) ? ticks
        : throw new ArgumentException("Invalid time of day.", nameof(text));

    private sealed class PendingUpdateHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count;
        public void Release() => _release.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            await _release.Task.WaitAsync(cancellationToken);
            throw new HttpRequestException("released");
        }
    }

    [AvaloniaFact]
    public async Task TimingCaptureIsDurablySavedWhileAnUpdateCheckIsStillPending()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-update-capture", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var handler = new PendingUpdateHandler();
        try
        {
            var clock = new SimulatorTestClock(new DateTimeOffset(2026, 9, 27, 10, 15, 30, TimeSpan.Zero));
            var client = new UpdateClient(new HttpClient(handler), UpdateEndpoint.Default, ProductInfo.Version);
            var (workspace, vm) = await CreateTimingRunAsync(root, clock, client);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            UseSimulatorTiming(vm);
            await vm.Timing.StartTimingAsync();
            Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
            var check = vm.Settings.CheckForUpdatesAsync();
            for (var i = 0; i < 200 && Volatile.Read(ref handler.Count) == 0; i++) { await Task.Delay(10); }
            Assert.Equal(1, Volatile.Read(ref handler.Count));
            Assert.False(check.IsCompleted);

            // The request stays pending while a synthetic start impulse is captured and saved.
            await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
            if (workspace.Timing!.IsHeld(0)) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start"); }
            vm.Timing.SimulationTime = "10:15:31.0";
            await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
            await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 1);
            Assert.False(check.IsCompleted);
            var stored = await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value);
            Assert.NotEmpty(stored.Packets);

            handler.Release();
            await check.WaitAsync(TimeSpan.FromSeconds(10));
            await vm.Timing.StopTimingAsync();
        }
        finally { handler.Release(); Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task SimulatorClockFollowsThePcClockLiveAndPausesForTypedTimes()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-simulator-clock", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new SimulatorTestClock(new DateTimeOffset(2026, 9, 27, 10, 15, 30, TimeSpan.Zero).AddTicks(1234567));
            var (workspace, vm) = await CreateTimingRunAsync(root, clock);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                var box = view.FindControl<TextBox>("SimulationTimeBox")!;
                var toggle = view.FindControl<Button>("SimulationClockToggle")!;
                UseSimulatorTiming(vm);
                window.UpdateLayout();
                Assert.True(box.IsEffectivelyVisible);
                Assert.True(vm.Timing.IsSimulationClockRunning);
                Assert.Equal("10:15:30.1", vm.Timing.SimulationTime);
                Assert.Equal("10:15:30.1", box.Text);
                Assert.Equal("⏸ Pause", toggle.Content);

                // The display timer keeps following the PC clock while the Timing view is shown.
                clock.Now = clock.Now.AddSeconds(2);
                await WaitTimingAsync(vm, () => box.Text == "10:15:32.1");

                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
                if (workspace.Timing!.IsHeld(0)) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start"); }

                // Live: the impulse takes the PC clock at the press with full tick precision, not the displayed tenths.
                clock.Now = clock.Now.AddTicks(7654321);
                Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
                await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 1);
                Assert.Equal(TimeOfDayTicks("10:15:32.8888888"), workspace.Timing.Snapshot!.Observations[0].Observation.DeviceTicks % TimeSpan.TicksPerDay);

                // Pause freezes the exact clock time; the display no longer moves and impulses use the frozen time.
                Click(window, "⏸ Pause");
                Assert.False(vm.Timing.IsSimulationClockRunning);
                Assert.Equal("10:15:32.8888888", box.Text);
                Assert.Equal("▶ Live", toggle.Content);
                clock.Now = clock.Now.AddSeconds(5);
                await Task.Delay(250);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("10:15:32.8888888", box.Text);
                Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
                await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 2);
                Assert.Equal(TimeOfDayTicks("10:15:32.8888888"), workspace.Timing.Snapshot!.Observations[1].Observation.DeviceTicks % TimeSpan.TicksPerDay);

                // Live again, then typing a time pauses the clock so the typed value is kept and used.
                Click(window, "▶ Live");
                Assert.True(vm.Timing.IsSimulationClockRunning);
                Assert.Equal("10:15:37.8", box.Text);
                box.Text = "12:00:00.1234567";
                Dispatcher.UIThread.RunJobs();
                Assert.False(vm.Timing.IsSimulationClockRunning);
                Assert.Equal("12:00:00.1234567", vm.Timing.SimulationTime);
                clock.Now = clock.Now.AddSeconds(1);
                await Task.Delay(250);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("12:00:00.1234567", box.Text);
                Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
                await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 3);
                Assert.Equal(TimeOfDayTicks("12:00:00.1234567"), workspace.Timing.Snapshot!.Observations[2].Observation.DeviceTicks % TimeSpan.TicksPerDay);

                // A malformed typed time is rejected without an impulse.
                box.Text = "12:00";
                Dispatcher.UIThread.RunJobs();
                Click(window, "Test start"); await vm.Timing.SimulatePulseCommand.ExecutionTask!;
                Assert.True(vm.Window.IsError);
                Assert.Contains("HH:mm:ss", vm.Window.StatusMessage, StringComparison.Ordinal);
                Assert.Equal(3, workspace.Timing.Snapshot!.Observations.Count);
                await vm.Timing.StopTimingAsync();
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task BClockSimulatorFeedsLiveBackupCaptureOnlyFromTheTimingView()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-simulator-b", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new SimulatorTestClock(new DateTimeOffset(2026, 9, 27, 11, 0, 0, TimeSpan.Zero).AddTicks(5555555));
            var (workspace, vm) = await CreateTimingRunAsync(root, clock);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                UseSimulatorTiming(vm);
                await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
                Assert.Contains(TimingSourceTypes.SimulatorLabel, vm.TimingSettings.BackupTimingRoles[0].Sources);
                vm.TimingSettings.BackupTimingRoles[0].Source = TimingSourceTypes.SimulatorLabel;
                vm.TimingSettings.BackupTimingRoles[0].Channel = 3;
                vm.TimingSettings.BackupTimingRoles[1].Channel = 4;
                Assert.True(vm.Timing.IsBackupTimingSimulator);
                window.UpdateLayout();
                var bButtons = view.FindControl<StackPanel>("SimulatorBackupButtons")!;
                Assert.True(bButtons.IsEffectivelyVisible);
                Assert.False(VisibleButton(window, "Test B start").IsEffectivelyEnabled); // B connects with timing

                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await vm.Timing.BackupClockTask;
                var state = workspace.Auxiliary!.State(AuxiliaryTimingRole.B);
                Assert.True(state is { IsActive: true, Live: true }, vm.Timing.BackupClockStatusText);
                Assert.True(Assert.Single(state.AllOptions).Simulation);
                Assert.True(vm.Timing.IsBackupClockActive);
                window.UpdateLayout();
                Assert.True(VisibleButton(window, "Test B start").IsEffectivelyEnabled);

                // Live clock: B start at the PC time of the press; paused typed time for B finish.
                Click(window, "Test B start"); await vm.Timing.SimulateBackupPulseCommand.ExecutionTask!;
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                vm.Timing.SimulationTime = "11:01:02.3456789";
                Click(window, "Test B finish"); await vm.Timing.SimulateBackupPulseCommand.ExecutionTask!;
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await WaitTimingAsync(vm, () => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets >= 2
                    && workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Count(x => x.Observation.Kind == ObservationKind.Impulse) == 2);
                var impulses = workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations
                    .Where(x => x.Observation.Kind == ObservationKind.Impulse).Select(x => x.Observation).ToArray();
                Assert.Equal([(0, 3, TimeOfDayTicks("11:00:00.5555555")), (1, 4, TimeOfDayTicks("11:01:02.3456789"))],
                    impulses.Select(x => (x.Channel ?? -1, x.PhysicalChannel ?? -1, x.DeviceTicks!.Value % TimeSpan.TicksPerDay)));
                Assert.Empty(workspace.Timing!.Snapshot!.Observations); // B input never enters A timing

                await vm.Timing.StopTimingAsync();
                await vm.Timing.BackupClockTask;
                // The raw B packets are durable in the auxiliary tables of this run.
                var stored = await workspace.ReadAuxiliaryTimingAsync(workspace.Timing.ListId!.Value);
                var session = Assert.Single(stored.Sessions);
                Assert.Equal(AuxiliaryTimingRole.B, session.Role);
                Assert.Equal(2, stored.Packets.Count);
                Assert.Equal(2, stored.Decode(new AlgeDecoderFactory()).Count(x => x.Observation.Kind == ObservationKind.Impulse));

                window.UpdateLayout();
                Assert.False(VisibleButton(window, "Test B start").IsEffectivelyEnabled);
                await vm.Timing.SimulateBackupPulseCommand.ExecuteAsync("start");
                Assert.True(vm.Window.IsError);
                Assert.Contains("B Clock simulator", vm.Window.StatusMessage, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
