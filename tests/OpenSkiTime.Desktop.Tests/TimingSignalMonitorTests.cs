using Avalonia.Headless.XUnit;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task RoleRowsTrackTheLatestSignalPerChannelOfTheirDeviceWhileTimingIsReceived()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-signal-monitor", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (workspace, vm) = await CreateTimingRunAsync(root);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            UseSimulatorTiming(vm);
            Assert.All(vm.TimingSettings.PrimaryTimingRoles, x => Assert.Equal("", x.SignalText));
            await vm.Timing.StartTimingAsync();
            Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
            await Task.Delay(250); vm.Timing.RefreshTiming();
            Assert.All(vm.TimingSettings.PrimaryTimingRoles, x => Assert.Equal("No signals yet", x.SignalText));

            await PulseStartAsync(vm, workspace, vm.Timing.TimingRows[0].Bib, "12:00:01.2345");
            vm.Timing.SimulationTime = "12:00:07.5";
            await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
            await WaitTimingAsync(vm, () => workspace.Timing!.RecentSignals.Count == 2);
            await Task.Delay(250); vm.Timing.RefreshTiming();
            // Same simulator device: both rows list C0 and C1; each marks its own channel.
            Assert.Equal("●C0 12:00:01.23 · C1 12:00:07.50", vm.TimingSettings.TimingStartRole.SignalText);
            Assert.Equal("C0 12:00:01.23 · ●C1 12:00:07.50", vm.TimingSettings.TimingFinishRole.SignalText);

            await vm.Timing.StopTimingAsync();
            await Task.Delay(250); vm.Timing.RefreshTiming();
            Assert.All(vm.TimingSettings.PrimaryTimingRoles, x => Assert.Equal("", x.SignalText));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
