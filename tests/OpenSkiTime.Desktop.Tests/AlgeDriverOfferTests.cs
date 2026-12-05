using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private sealed class FakeAlgeDriver : IAlgeDriverSetup
    {
        public bool IsDriverInstalled { get; set; }
        public string? BundledSetupPath { get; set; } = Path.Combine(Path.GetTempPath(), "alge", "TimyUSB_Driver_Setup_2.80.0.exe");
        public List<string> Launched { get; } = [];
        public void Launch(string setupPath) => Launched.Add(setupPath);
    }

    [AvaloniaTheory]
    [InlineData(false, true, true)]   // missing driver, accepted: the bundled setup starts
    [InlineData(false, true, true, true)] // only the B Clock uses a Timy over USB
    [InlineData(false, false, true)]  // missing driver, declined: nothing starts, timing still waits for the Timy
    [InlineData(true, true, false)]   // driver installed: no question
    public async Task TimyUsbTimingOffersTheBundledAlgeDriverOnceWhenItIsMissing(bool installed, bool accept, bool asks, bool onlyBackup = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-alge-driver", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var device = new BenchTimy();
            var driver = new FakeAlgeDriver { IsDriverInstalled = installed };
            var asked = 0;
            var (workspace, vm) = await CreateTimingRunAsync(root, algeDriverSetup: driver,
                confirmAlgeDriver: () => { asked++; return Task.FromResult(accept); });
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            vm.ShowTimingDevicesCommand.Execute(null); // Timy USB is the default device of every role
            await vm.TimingListeningTask;
            if (onlyBackup)
            {
                UseSimulatorTiming(vm);
                await vm.AddBackupClockCommand.ExecuteAsync(null);
                Assert.All(vm.BackupTimingRoles, x => Assert.Equal(TimingSourceType.TimyUsb, x.EffectiveSourceType));
            }
            await vm.ReturnToTimingCommand.ExecuteAsync(null);
            await vm.AlgeDriverOfferTask;
            Assert.True(vm.IsTimingConnected, vm.TimingProblem); // capture never waits for the answer
            Assert.Equal(asks ? 1 : 0, asked);
            Assert.Equal(asks && accept ? [driver.BundledSetupPath!] : [], driver.Launched);
            if (asks)
            {
                Assert.Contains(accept ? "ALGE driver setup started" : "driver is not installed", vm.StatusMessage, StringComparison.Ordinal);
            }

            // Asked once per session: opening Timing again does not ask again.
            vm.ShowCompetitionsCommand.Execute(null);
            await vm.TimingListeningTask;
            await vm.ReturnToTimingCommand.ExecuteAsync(null);
            await vm.AlgeDriverOfferTask;
            Assert.Equal(asks ? 1 : 0, asked);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
