using System.Text;
using System.Text.Json;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// The exact result of running a recorded race with a fixed clock, fixed draw seeds and fixed identities: every row of the
/// event file, who asked for each change, what live timing published after every step, the text of every PDF and the XML files
/// for FIS.
/// </summary>
internal sealed record RaceReference(string Name, IReadOnlyDictionary<string, string> Parts)
{
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "race-references");
    public const string EventFilePart = "event-file";
    public const string HistoryPart = "changes";
    private const string Suffix = ".txt";
    private static readonly JsonSerializerOptions s_line = new(RaceRecording.Json) { WriteIndented = false };

    /// <summary>What a race office does after the recorded race. The recordings were made without it.</summary>
    public static IReadOnlyList<RaceStep> AfterRace(RaceScript script)
    {
        var last = script.Steps[^1].Clock ?? throw new InvalidOperationException($"The recording {script.Name} does not say when a step was done.");
        var steps = new List<RaceStep>();
        foreach (var competition in script.Steps.OfType<AddCompetition>().Select(x => x.Competition))
        {
            if (competition.RaceType == RaceType.Fis) { steps.Add(new SaveTimingReportXml(competition.ShortLabel)); }
            steps.Add(new GeneratePdfs(competition.ShortLabel));
        }
        return steps.Select((x, i) => x with { Clock = last.AddMinutes(i + 1) }).ToArray();
    }

    public static RaceReference Create(string name, byte[] eventFile, string folder, LiveText live, IEnumerable<RaceStep> afterRace)
    {
        var file = EventFileText.Read(eventFile);
        var after = new StringBuilder();
        foreach (var step in afterRace)
        {
            after.Append("STEP ").Append(JsonSerializer.Serialize(step with { Saw = null, Clock = null }, s_line)).Append('\n');
            foreach (var x in step.Saw!) { after.Append(' ').Append(x).Append('\n'); }
        }
        foreach (var path in Directory.GetFiles(folder, "*.xml").Order(StringComparer.Ordinal))
        { after.Append("\nXML ").Append(Path.GetFileName(path)).Append('\n').Append(File.ReadAllText(path).ReplaceLineEndings("\n").TrimEnd()).Append('\n'); }
        return new(name, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EventFilePart] = file.Text, ["live"] = file.Name(live.Text), ["pdf"] = file.Name(PdfText.Read(folder)), ["fis"] = file.Name(after.ToString()),
            [HistoryPart] = file.History()
        });
    }

    public static string? Read(string name, string part, string? folder = null) => PathOf(folder ?? Folder, name, part) is var path && File.Exists(path) ? File.ReadAllText(path) : null;

    public void Write(string folder)
    {
        foreach (var (part, text) in Parts)
        {
            Directory.CreateDirectory(Path.Combine(folder, Name));
            File.WriteAllText(PathOf(folder, Name, part), text);
        }
    }

    private static string PathOf(string folder, string name, string part) => Path.Combine(folder, name, part + Suffix);

    /// <summary>The first differences with their line numbers, or nothing when the texts are the same.</summary>
    public static string Differences(string expected, string actual)
    {
        if (expected == actual) { return ""; }
        string[] before = expected.Split('\n'), now = actual.Split('\n');
        var start = 0;
        while (start < before.Length && start < now.Length && before[start] == now[start]) { start++; }
        int oldEnd = before.Length, newEnd = now.Length;
        while (oldEnd > start && newEnd > start && before[oldEnd - 1] == now[newEnd - 1]) { oldEnd--; newEnd--; }
        var text = new StringBuilder();
        void Lines(string mark, string[] lines, int end)
        {
            foreach (var i in Enumerable.Range(start, Math.Min(end - start, 6))) { text.Append(mark).Append(i + 1).Append(": ").Append(lines[i].Length > 300 ? lines[i][..300] + "…" : lines[i]).Append('\n'); }
            if (end - start > 6) { text.Append(mark).Append(end - start - 6).Append(" more lines\n"); }
        }
        Lines("- ", before, oldEnd);
        Lines("+ ", now, newEnd);
        return text.ToString();
    }
}
