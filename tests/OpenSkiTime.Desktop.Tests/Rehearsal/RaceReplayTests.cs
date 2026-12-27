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
    public const string FolderVariable = "OPENSKITIME_WRITE_RACE_REFERENCES";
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
            var race = Path.Combine(folder, "race");
            Directory.CreateDirectory(race);
            await using var driver = new DesktopRaceDriver(race, recorded.Environment);
            var live = new LiveText();
            // Reading the whole of a large race after every impulse takes most of the time of its rehearsal.
            var steps = recording.Script.Steps;
            var liveEvery = steps.Count > 200 ? 10 : 1;
            async Task<RaceStep> PerformAsync(int number, RaceStep step)
            {
                await recorded.BeforeAsync(step, driver.Workspace);
                var done = await driver.PerformAsync(step);
                recorded.After(step);
                if ((number % liveEvery == 0 || number >= steps.Count || steps[number] is not DeviceSends) && await driver.LiveAsync() is { } snapshot) { live.Add(number, snapshot); }
                return done;
            }
            var number = 0;
            foreach (var step in steps)
            {
                var done = await PerformAsync(++number, step);
                Assert.True(step.Saw!.SequenceEqual(done.Saw!), $"Step {number} {step with { Saw = null }}\nrecorded: {string.Join(" / ", step.Saw!)}\nnow:      {string.Join(" / ", done.Saw!)}");
            }
            var after = new List<RaceStep>();
            foreach (var step in RaceReference.AfterRace(recording.Script)) { after.Add(await PerformAsync(++number, step)); }
            await driver.CloseAsync();
            var file = await File.ReadAllBytesAsync(driver.EventFile);
            await RaceRecording.WithCopyAsync(file, async workspace =>
            {
                Assert.Empty((await RaceRecalculation.CheckAsync(workspace)).Differences);
                Assert.Equal(recording.Outcome, await RaceOutcome.ReadAsync(workspace));
                return true;
            });
            Compare(RaceReference.Create(name, file, race, live, after));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Compare(RaceReference now)
    {
        // A new reference is a decision of a person: it is written to the given folder and never into the repository.
        if (Environment.GetEnvironmentVariable(FolderVariable) is { Length: > 0 } target) { now.Write(target); return; }
        var differences = new List<string>();
        foreach (var (part, text) in now.Parts)
        {
            var reference = RaceReference.Read(now.Name, part);
            if (reference is null) { differences.Add($"{part}: there is no reference."); }
            else if (RaceReference.Differences(reference, text) is { Length: > 0 } found) { differences.Add($"{part} is not as in its reference:\n{found}"); }
        }
        if (differences.Count == 0) { return; }
        var folder = Path.Combine(AppContext.BaseDirectory, "race-references-now");
        now.Write(folder);
        Assert.Fail($"{string.Join("\n", differences)}\nEverything this run gave: {Path.Combine(folder, now.Name)}");
    }
}
