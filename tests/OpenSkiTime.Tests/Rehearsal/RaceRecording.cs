using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>What was done to run a recorded race, and with which application.</summary>
internal sealed record RaceScript(string Name, string Purpose, string RecordedWith, IReadOnlyList<RaceStep> Steps);

/// <summary>
/// A race run with a released application and kept as a reference: the event file it saved, the steps that were done and
/// the outcome as text. See docs/race-rehearsal.md.
/// </summary>
internal sealed record RaceRecording(string Name, RaceScript Script, string Outcome, byte[] EventFile)
{
    public const string EventFileSuffix = ".ost.gz", StepsSuffix = ".steps.json", OutcomeSuffix = ".outcome.txt";
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "race-baseline");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, IndentSize = 1, NewLine = "\n", PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true
    };

    public static IReadOnlyList<string> Names() => Directory.Exists(Folder)
        ? Directory.GetFiles(Folder, "*" + StepsSuffix).Select(x => Path.GetFileName(x)[..^StepsSuffix.Length]).Order(StringComparer.Ordinal).ToArray() : [];

    public static RaceRecording Read(string name)
    {
        using var packed = new GZipStream(File.OpenRead(Path.Combine(Folder, name + EventFileSuffix)), CompressionMode.Decompress);
        using var file = new MemoryStream();
        packed.CopyTo(file);
        return new(name, JsonSerializer.Deserialize<RaceScript>(File.ReadAllBytes(Path.Combine(Folder, name + StepsSuffix)), Json)!,
            File.ReadAllText(Path.Combine(Folder, name + OutcomeSuffix)), file.ToArray());
    }

    public void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        using (var packed = new GZipStream(File.Create(Path.Combine(folder, Name + EventFileSuffix)), CompressionLevel.SmallestSize)) { packed.Write(EventFile); }
        File.WriteAllText(Path.Combine(folder, Name + StepsSuffix), JsonSerializer.Serialize(Script, Json) + "\n");
        File.WriteAllText(Path.Combine(folder, Name + OutcomeSuffix), Outcome);
    }

    public static SeriesWorkspace CreateWorkspace()
    {
        var decoders = new AlgeDecoderFactory();
        return new(new SqliteSeriesFileStore(decoders), decoders);
    }

    /// <summary>Works on a copy of an event file, so the file itself is never opened by the application.</summary>
    public static async Task<T> WithCopyAsync<T>(byte[] eventFile, Func<SeriesWorkspace, Task<T>> use)
    {
        var folder = Directory.CreateTempSubdirectory("openskitime-rehearsal-").FullName;
        try
        {
            var path = Path.Combine(folder, "race.ost");
            await File.WriteAllBytesAsync(path, eventFile);
            await using var workspace = CreateWorkspace();
            await workspace.OpenAsync(path);
            return await use(workspace);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
