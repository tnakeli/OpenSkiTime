using System.Globalization;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>Runs a recorded race again through the desktop application.</summary>
internal static class RaceReplay
{
    /// <summary>
    /// Fails when the operator is told something else after a step than in the recording, or when the race has another
    /// outcome. Returns everything the race gave, for a comparison with its reference.
    /// </summary>
    public static async Task<(RaceReference Reference, byte[] EventFile)> RunAsync(RaceRecording recording, bool fixedReference = false)
    {
        // What the operator is told has dates and numbers in the culture of the computer. Applies to the present test only.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var recorded = await RecordedEnvironment.ReadAsync(recording);
        var folder = Directory.CreateTempSubdirectory("openskitime-replay-").FullName;
        try
        {
            var race = Path.Combine(folder, "race");
            Directory.CreateDirectory(race);
            await using var driver = new DesktopRaceDriver(race, recorded.Environment);
            var live = new LiveText();
            var actions = fixedReference ? new List<ExpectedTimingAction>() : null;
            // Reading the whole of a large race after every impulse takes most of the time of its rehearsal.
            var steps = recording.Script.Steps;
            var liveEvery = steps.Count > 200 ? 10 : 1;
            async Task<RaceStep> PerformAsync(int number, RaceStep step)
            {
                await recorded.BeforeAsync(step, driver.Workspace);
                var expected = actions is null ? null : ExpectedTimingAction.Before(driver, step);
                var done = await driver.PerformAsync(step);
                if (expected is not null && DesktopRaceDriver.Refusal(done) is null)
                { actions!.Add(expected.After(driver)); }
                recorded.After(step);
                if ((number % liveEvery == 0 || number >= steps.Count || steps[number] is not DeviceSends) && await driver.LiveAsync() is { } snapshot) { live.Add(number, snapshot); }
                return done;
            }
            var number = 0;
            foreach (var step in steps)
            {
                var done = await PerformAsync(++number, step);
                if (!step.Saw!.SequenceEqual(done.Saw!))
                { throw new RaceDiffersException($"Step {number} {step with { Saw = null }}\nrecorded: {string.Join(" / ", step.Saw!)}\nnow:      {string.Join(" / ", done.Saw!)}"); }
            }
            var after = new List<RaceStep>();
            foreach (var step in RaceReference.AfterRace(recording.Script)) { after.Add(await PerformAsync(++number, step)); }
            await driver.CloseAsync();
            var file = await File.ReadAllBytesAsync(driver.EventFile);
            await RaceRecording.WithCopyAsync(file, async workspace =>
            {
                if ((await RaceRecalculation.CheckAsync(workspace)).Differences is { Count: > 0 } wrong) { throw new RaceDiffersException("Calculated again:\n" + string.Join("\n", wrong)); }
                if (RaceReference.Differences(recording.Outcome, await RaceOutcome.ReadAsync(workspace)) is { Length: > 0 } other) { throw new RaceDiffersException("The outcome is not as recorded:\n" + other); }
                return true;
            });
            var text = actions is null ? EventFileText.Read(file) : EventFileText.ReadFixedRace(file, actions);
            return (RaceReference.Create(recording.Name, text, race, live, after), file);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// What differs from the reference in the folder, or nothing. Everything this run gave is then written beside the tests.
    /// </summary>
    public static string Differences(RaceReference now, string? folder = null)
    {
        var differences = new List<string>();
        foreach (var (part, text) in now.Parts)
        {
            var reference = RaceReference.Read(now.Name, part, folder);
            if (reference is null) { differences.Add($"{part}: there is no reference."); }
            else if (RaceReference.Differences(reference, text) is { Length: > 0 } found) { differences.Add($"{part} is not as in its reference:\n{found}"); }
        }
        if (differences.Count == 0) { return ""; }
        var target = Path.Combine(AppContext.BaseDirectory, "race-references-now");
        now.Write(target);
        return $"{string.Join("\n", differences)}\nEverything this run gave: {Path.Combine(target, now.Name)}";
    }
}

internal sealed class RaceDiffersException(string message, Exception? inner = null) : Exception(message, inner);
