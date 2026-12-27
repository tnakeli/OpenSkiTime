using System.Globalization;
using Avalonia.Headless.XUnit;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Runs the recorded races again through the desktop application, with the times, draw seeds and racer identities they were
/// recorded with. The operator must be told the same things after every step, and the race must have the same outcome.
/// </summary>
public sealed class RaceReplayTests
{
    public static TheoryData<string> Recordings => new(RaceRecording.Names());

    [AvaloniaTheory]
    [MemberData(nameof(Recordings))]
    public async Task ARecordedRaceHasTheSameOutcomeWhenItIsRunAgain(string name)
    {
        // What the operator is told has dates and numbers in the culture of the computer. Applies to this test only.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var recording = RaceRecording.Read(name);
        var recorded = await RecordedEnvironment.ReadAsync(recording);
        var folder = Directory.CreateTempSubdirectory("openskitime-replay-").FullName;
        try
        {
            await using var driver = new DesktopRaceDriver(folder, recorded.Environment);
            var number = 0;
            foreach (var step in recording.Script.Steps)
            {
                number++;
                await recorded.BeforeAsync(step, driver.Workspace);
                var done = await driver.PerformAsync(step);
                recorded.After(step);
                Assert.True(step.Saw!.SequenceEqual(done.Saw!), $"Step {number} {step with { Saw = null }}\nrecorded: {string.Join(" / ", step.Saw!)}\nnow:      {string.Join(" / ", done.Saw!)}");
            }
            await driver.CloseAsync();
            await RaceRecording.WithCopyAsync(await File.ReadAllBytesAsync(driver.EventFile), async workspace =>
            {
                Assert.Empty((await RaceRecalculation.CheckAsync(workspace)).Differences);
                Assert.Equal(recording.Outcome, await RaceOutcome.ReadAsync(workspace));
                return true;
            });
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
