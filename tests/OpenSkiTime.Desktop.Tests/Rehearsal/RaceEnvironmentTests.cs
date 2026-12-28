using System.Text.Json;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

public sealed class RaceEnvironmentTests
{
    [Fact]
    public void TheFixedReferenceNeedsTheSourceAndConfirmationOfEveryReportedTime()
    {
        const string actor = DesktopRaceDriver.Operator;
        var at = DateTimeOffset.UnixEpoch;
        var time = new TimingReportStamp(123, 4, "manual");
        var source = new ReportTimeSource(ReportTimeMethod.Operator, null, actor, actor, at);
        string Check(ReportTimeSource? value) => EventFileText.CheckReportSources(
            JsonSerializer.Serialize(new TimingReportDraft { Sync = time with { Source = value } }), at);

        Assert.Equal(JsonSerializer.Serialize(new TimingReportDraft { Sync = time }), Check(source));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Check(null));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Check(source with { EnteredBy = "Another operator" }));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Check(source with { Method = ReportTimeMethod.Agent }));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Check(source with { ConfirmedAt = at.AddTicks(1) }));
    }

    [AvaloniaFact]
    public async Task TheFixedReferenceNeedsExactlyTheClockActionsOfTheOperator()
    {
        var recording = RaceRecording.Read("training");
        var recorded = await RecordedEnvironment.ReadAsync(recording);
        var folder = Directory.CreateTempSubdirectory("openskitime-actions-").FullName;
        try
        {
            await using var driver = new DesktopRaceDriver(folder, recorded.Environment);
            var opening = recording.Script.Steps.OfType<OpenTiming>().First();
            foreach (var step in recording.Script.Steps.TakeWhile(s => s != opening))
            {
                await recorded.BeforeAsync(step, driver.Workspace);
                await driver.PerformAsync(step);
                recorded.After(step);
            }
            await recorded.BeforeAsync(opening, driver.Workspace);
            var expected = ExpectedTimingAction.Before(driver, opening)!;
            await driver.PerformAsync(opening);
            expected = expected.After(driver);
            await driver.CloseAsync();
            var file = await File.ReadAllBytesAsync(driver.EventFile);
            Assert.Contains("timing.open", EventFileText.Read(file).History(), StringComparison.Ordinal);
            var original = EventFileText.ReadFixedRace(file, [expected]).History();
            Assert.Contains("SeriesCreated", original, StringComparison.Ordinal);
            Assert.DoesNotContain("timing.open", original, StringComparison.Ordinal);
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => EventFileText.ReadFixedRace(file, []));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => EventFileText.ReadFixedRace(file, [expected, expected]));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => EventFileText.ReadFixedRace(file, [expected with { Run = opening.Run + 1 }]));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => EventFileText.ReadFixedRace(file, [expected with { List = Guid.Empty }]));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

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
            Assert.True(driver.ViewModel.Timing.IsSimulationClockRunning);
            await driver.ViewModel.Timing.SimulatePulseCommand.ExecuteAsync("start");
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
