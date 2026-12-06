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
        public bool SetupInstalls { get; set; } = true;
        public string? BundledSetupPath { get; set; } = Path.Combine(Path.GetTempPath(), "alge", "TimyUSB_Driver_Setup_2.80.0.exe");
        public List<string> Ran { get; } = [];

        public Task RunAsync(string setupPath)
        {
            Ran.Add(setupPath);
            IsDriverInstalled = SetupInstalls;
            return Task.CompletedTask;
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false, true)]  // missing driver: Settings → Timing offers the included setup
    [InlineData(false, true, true)]   // only the B Clock uses a Timy over USB
    [InlineData(true, false, false)]  // driver installed: nothing to offer
    public async Task SettingsTimingOffersTheIncludedAlgeDriverWhenATimyUsbRoleNeedsIt(bool installed, bool onlyBackup, bool offers)
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-alge-driver", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var driver = new FakeAlgeDriver { IsDriverInstalled = installed };
            var (workspace, vm) = await CreateTimingRunAsync(root, algeDriverSetup: driver);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            vm.ShowTimingDevicesCommand.Execute(null); // Timy USB is the default device of every role
            await vm.TimingListeningTask;
            if (onlyBackup)
            {
                UseSimulatorTiming(vm);
                Assert.False(vm.ShowAlgeDriverInstall); // no role uses a Timy over USB
                await vm.AddBackupClockCommand.ExecuteAsync(null);
                Assert.All(vm.BackupTimingRoles, x => Assert.Equal(TimingSourceType.TimyUsb, x.EffectiveSourceType));
            }
            Assert.Equal(offers, vm.ShowAlgeDriverInstall);
            if (!offers) { return; }

            // A setup that ends without installing keeps the offer.
            driver.SetupInstalls = false;
            await vm.InstallAlgeDriverCommand.ExecuteAsync(null);
            Assert.True(vm.ShowAlgeDriverInstall);
            Assert.Contains("still not installed", vm.StatusMessage, StringComparison.Ordinal);

            driver.SetupInstalls = true;
            await vm.InstallAlgeDriverCommand.ExecuteAsync(null);
            Assert.Equal([driver.BundledSetupPath!, driver.BundledSetupPath!], driver.Ran);
            Assert.False(vm.ShowAlgeDriverInstall);
            Assert.Contains("driver installed", vm.StatusMessage, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task TimingNeverInstallsTheAlgeDriverAndPointsToSettingsTiming()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-alge-driver", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var device = new BenchTimy();
            var driver = new FakeAlgeDriver();
            var (workspace, vm) = await CreateTimingRunAsync(root, algeDriverSetup: driver);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            vm.ShowTimingDevicesCommand.Execute(null);
            await vm.TimingListeningTask;
            await vm.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.True(vm.IsTimingConnected, vm.TimingProblem); // capture does not wait for the driver
            Assert.Empty(driver.Ran);
            Assert.Contains("Install it in Settings → Timing", vm.StatusMessage, StringComparison.Ordinal);

            // The hint is shown once per session.
            vm.ShowCompetitionsCommand.Execute(null);
            await vm.TimingListeningTask;
            await vm.ReturnToTimingCommand.ExecuteAsync(null);
            Assert.DoesNotContain("Settings → Timing", vm.StatusMessage, StringComparison.Ordinal);
            Assert.Empty(driver.Ran);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
