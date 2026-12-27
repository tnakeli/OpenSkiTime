using System.Diagnostics;
using System.Globalization;
using Avalonia.Headless.XUnit;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Kills the application in the middle of recorded races and lets the races go on. Every pull request does it a few times
/// and the nightly workflow at random moments until its time is up. See docs/race-rehearsal.md.
/// </summary>
public sealed class CrashTests
{
    public const string FolderVariable = "OPENSKITIME_CRASH_FOLDER", MinutesVariable = "OPENSKITIME_CRASH_MINUTES", SeedVariable = "OPENSKITIME_CRASH_SEED",
        ReportVariable = "OPENSKITIME_CRASH_REPORT", RaceVariable = "OPENSKITIME_CRASH_RACE";

    // The others happen at the present time, are too long or are interrupted already. An EET uses only times of one clock
    // session, so after an interruption the application calculates it from other racers.
    private static readonly string[] s_races = ["club-blocks", "fis-slalom", "input-out-of-order", "late-entry", "raw-input",
        "redraw-and-moves", "run-change-clocks", "speed-race", "wrong-assignment"];

    /// <summary>The process that is killed. It does nothing in an ordinary test run.</summary>
    [AvaloniaFact]
    public async Task RunUntilKilled()
    {
        if (Environment.GetEnvironmentVariable(FolderVariable) is not { Length: > 0 } folder) { Assert.Skip("Runs only in a process that another test kills."); return; }
        await CrashedRace.RunUntilKilledAsync(folder);
    }

    [AvaloniaFact]
    public async Task ARaceGoesOnAfterTheApplicationWasKilled()
    {
        var race = await CrashedRace.PrepareAsync("wrong-assignment");
        // An impulse saved but not yet given to its racer, a decision that is not saved, and one that is.
        Assert.EndsWith("DeviceSends: a part of it was saved", await race.RunAsync(race.FirstChangeOfLast<DeviceSends>(saved: true)), StringComparison.Ordinal);
        Assert.EndsWith("Classify: nothing of it was saved", await race.RunAsync(race.FirstChangeOfLast<Classify>(saved: false)), StringComparison.Ordinal);
        Assert.EndsWith("Classify: all of it was saved", await race.RunAsync(race.FirstChangeOfLast<Classify>(saved: true)), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task RacesGoOnAfterCrashesAtRandomMoments()
    {
        if (!double.TryParse(Environment.GetEnvironmentVariable(MinutesVariable), NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes)) { Assert.Skip($"Set {MinutesVariable} to kill the application at random moments."); return; }
        var seed = int.TryParse(Environment.GetEnvironmentVariable(SeedVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : 1;
        var report = Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } path ? path : Path.Combine(AppContext.BaseDirectory, "crashes.txt");
        var random = new Random(seed);
        var watch = Stopwatch.StartNew();
        var races = Environment.GetEnvironmentVariable(RaceVariable) is { Length: > 0 } one ? [one] : s_races.OrderBy(_ => random.Next()).ToArray();
        var failures = new List<string>();
        var count = 0;
        for (var i = 0; watch.Elapsed.TotalMinutes < minutes; i++)
        {
            // Preparing a race takes as long as running it, so each is killed several times.
            var name = races[i % races.Length];
            var race = await CrashedRace.PrepareAsync(name);
            for (var j = 0; j < 8 && watch.Elapsed.TotalMinutes < minutes; j++, count++)
            {
                var plan = new CrashPlan(name, random.Next(1, race.Changes + 1), random.Next(2) == 0);
                string line;
                try { var how = await race.RunAsync(plan); line = $"ok      {plan}, {how}"; }
                catch (RaceDiffersException ex) { line = $"FAILED  {ex.Message.ReplaceLineEndings("\n        ")}"; failures.Add(plan.ToString()); }
                await File.AppendAllTextAsync(report, line + "\n");
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} interrupted races failed: {string.Join("; ", failures.Take(20))}. See {report}.");
    }
}
