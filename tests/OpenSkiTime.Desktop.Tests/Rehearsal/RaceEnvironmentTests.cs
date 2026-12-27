using Avalonia.Headless.XUnit;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

public sealed class RaceEnvironmentTests
{
    // The recorded training race types every time, so the running clock of the simulator is checked on its own.
    [AvaloniaFact]
    public async Task ASimulatedImpulseAndTheRunningTimeFollowTheClockOfTheEnvironment()
    {
        var recording = RaceRecording.Read("training");
        var recorded = await RecordedEnvironment.ReadAsync(recording);
        var folder = Directory.CreateTempSubdirectory("openskitime-environment-").FullName;
        try
        {
            await using var driver = new DesktopRaceDriver(folder, recorded.Environment);
            foreach (var step in recording.Script.Steps.TakeWhile(x => x is not DeviceSends))
            {
                await recorded.BeforeAsync(step, driver.Workspace);
                await driver.PerformAsync(step);
            }
            Assert.True(driver.ViewModel.IsSimulationClockRunning);
            await driver.ViewModel.SimulatePulseCommand.ExecuteAsync("start");
            var timing = driver.Workspace.Timing!;
            // The running time knows an impulse a moment before it is saved and shown.
            for (var i = 0; i < 1000 && (timing.LiveDeviceTicks is null || timing.Snapshot!.Observations.Count == 0); i++) { await Task.Delay(10); }

            var impulse = Assert.Single(timing.Snapshot!.Observations).Observation;
            var clock = recorded.Environment.Clock.GetLocalNow().TimeOfDay.Ticks;
            Assert.Equal(TimingTime.FormatTimeOfDay(clock), TimingTime.FormatTimeOfDay(impulse.DeviceTicks!.Value % TimeSpan.TicksPerDay));
            // The impulse came at the moment that the clock shows, so no delay is added to the running time.
            Assert.Equal(impulse.DeviceTicks, timing.LiveDeviceTicks);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
