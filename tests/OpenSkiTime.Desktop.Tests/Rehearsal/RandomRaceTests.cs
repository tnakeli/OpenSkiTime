using System.Diagnostics;
using System.Globalization;
using Avalonia.Headless.XUnit;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Random races. Every pull request runs two of them. The nightly workflow writes hundreds with the application of the
/// baseline and runs the same ones again with the present application. See docs/race-rehearsal.md.
/// </summary>
public sealed class RandomRaceTests
{
    public const string WriteVariable = "OPENSKITIME_WRITE_RANDOM_RACES", ReplayVariable = "OPENSKITIME_REPLAY_RANDOM_RACES",
        FirstSeedVariable = "OPENSKITIME_RANDOM_SEED", MinutesVariable = "OPENSKITIME_RANDOM_MINUTES", CountVariable = "OPENSKITIME_RANDOM_COUNT";
    private const string EventFile = "event.ost";

    [AvaloniaTheory]
    [InlineData(12)]
    [InlineData(9)]
    public async Task ARandomRaceFollowsTheRulesAndRunsTheSameWayAgain(int seed)
    {
        var recording = await RandomRace.RunAsync(seed);
        var (first, file) = await RaceReplay.RunAsync(recording);
        RandomRace.CheckJournal(file, recording.Script.Steps);
        var (second, _) = await RaceReplay.RunAsync(recording);
        foreach (var (part, text) in first.Parts) { Assert.Equal(text, second.Parts[part]); }
    }

    /// <summary>Makes random races and writes them to a folder with everything they gave, until the time is up.</summary>
    [AvaloniaFact]
    public async Task WriteRandomRaces()
    {
        if (Environment.GetEnvironmentVariable(WriteVariable) is not { Length: > 0 } folder) { Assert.Skip($"Set {WriteVariable} to write random races."); return; }
        var seed = Number(FirstSeedVariable, 1); var count = Number(CountVariable, int.MaxValue); var minutes = Number(MinutesVariable, 5);
        var watch = Stopwatch.StartNew();
        var report = new Report(folder, "written");
        for (; count > 0 && watch.Elapsed.TotalMinutes < minutes; count--, seed++)
        {
            await report.AddAsync(RandomRace.Name(seed), async () =>
            {
                var recording = await RandomRace.RunAsync(seed);
                var (reference, file) = await RaceReplay.RunAsync(recording);
                recording.Write(folder);
                reference.Write(folder);
                await File.WriteAllBytesAsync(Path.Combine(folder, recording.Name, EventFile), file);
                return recording.Script.Steps.Count;
            });
        }
        report.End();
    }

    /// <summary>Runs the random races of a folder again. An earlier version of the application may have written them.</summary>
    [AvaloniaFact]
    public async Task RunWrittenRandomRacesAgain()
    {
        if (Environment.GetEnvironmentVariable(ReplayVariable) is not { Length: > 0 } folder) { Assert.Skip($"Set {ReplayVariable} to run written random races again."); return; }
        var names = RaceRecording.Names(folder);
        Assert.NotEmpty(names);
        var report = new Report(folder, "run again");
        foreach (var name in names)
        {
            await report.AddAsync(name, async () =>
            {
                var recording = RaceRecording.Read(name, folder);
                var (now, file) = await RaceReplay.RunAsync(recording);
                RandomRace.CheckJournal(file, recording.Script.Steps);
                // The event files are compared by the tables and columns that the earlier version had.
                var older = await File.ReadAllBytesAsync(Path.Combine(folder, name, EventFile));
                var baseline = EventFileText.Read(older, version: recording.Script.Version);
                var current = baseline.HasHistoryTables ? EventFileText.Read(file, older) : EventFileText.ReadAgainstSchemaFive(file, older);
                var text = RaceReference.Differences(baseline.Text, current.Text);
                if (text.Length > 0) { throw new RaceDiffersException("The event file is not as before:\n" + text); }
                var others = OtherParts(now, baseline, folder);
                if (RaceReplay.Differences(others, folder) is { Length: > 0 } differences) { throw new RaceDiffersException(differences); }
                return recording.Script.Steps.Count;
            });
        }
        report.End();
    }

    private static RaceReference OtherParts(RaceReference now, EventFileText baseline, string folder)
    {
        var parts = now.Parts.Where(x => x.Key != RaceReference.EventFilePart).ToDictionary();
        // The 0b writer predates schema 6. Only omit the history it could not record.
        // Supplied references and recordings made with history tables must always match.
        if (!baseline.HasHistoryTables && RaceReference.Read(now.Name, RaceReference.HistoryPart, folder) is null)
        { parts.Remove(RaceReference.HistoryPart); }
        return now with { Parts = parts };
    }

    [Fact]
    public async Task OnlyARecordingWithoutHistoryTablesCanOmitTheChangeLogReference()
    {
        var folder = Directory.CreateTempSubdirectory("openskitime-random-reference-");
        try
        {
            var recording = RaceRecording.Read("late-entry");
            var old = EventFileText.Read(recording.EventFile);
            var upgraded = await RaceRecording.WithCopyAsync(recording.EventFile, async workspace =>
            {
                var path = Path.Combine(folder.FullName, EventFile);
                await workspace.BackupAsync(path);
                return EventFileText.Read(await File.ReadAllBytesAsync(path));
            });
            var now = new RaceReference("random-4000", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [RaceReference.EventFilePart] = "compared separately", ["live"] = "live timing", [RaceReference.HistoryPart] = "history"
            });
            var legacy = OtherParts(now, old, folder.FullName);
            Assert.Equal("live", Assert.Single(legacy.Parts).Key);
            Assert.Contains(RaceReference.HistoryPart, OtherParts(now, upgraded, folder.FullName).Parts.Keys);
            now.Write(folder.FullName);
            Assert.Contains(RaceReference.HistoryPart, OtherParts(now, old, folder.FullName).Parts.Keys);
        }
        finally { folder.Delete(true); }
    }

    private static int Number(string variable, int usual)
        => int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : usual;

    /// <summary>One line for every race, also while the test is still running.</summary>
    private sealed class Report(string folder, string action)
    {
        private readonly List<string> _failed = [];
        private int _count;

        public async Task AddAsync(string name, Func<Task<int>> run)
        {
            var watch = Stopwatch.StartNew();
            string line;
            try { var steps = await run(); line = string.Create(CultureInfo.InvariantCulture, $"ok      {name}: {steps} steps"); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                line = $"FAILED  {name}: {ex.Message.Split('\n')[0]}";
                _failed.Add(name);
                Directory.CreateDirectory(Path.Combine(folder, "failed"));
                await File.WriteAllTextAsync(Path.Combine(folder, "failed", name + ".txt"), $"{ex}\n\n{(ex as RandomRaceException)?.Steps}");
            }
            _count++;
            Directory.CreateDirectory(folder);
            await File.AppendAllTextAsync(Path.Combine(folder, "races.txt"), string.Create(CultureInfo.InvariantCulture, $"{line} ({watch.Elapsed.TotalSeconds:0.0} s, {action})\n"));
        }

        public void End()
        {
            Assert.True(_count > 0, "No race was run.");
            Assert.True(_failed.Count == 0, $"{_failed.Count} of {_count} races failed: {string.Join(", ", _failed.Take(20))}. See {Path.Combine(folder, "failed")}.");
        }
    }
}
