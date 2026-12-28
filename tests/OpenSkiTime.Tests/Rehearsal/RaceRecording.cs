using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>What was done to run a recorded race, and with which application.</summary>
internal sealed record RaceScript(string Name, string Purpose, string RecordedWith, IReadOnlyList<RaceStep> Steps)
{
    /// <summary>The version of the application that made the recording, as its reports and XML files show it.</summary>
    [JsonIgnore] public string Version => ProductInfo.FromInformationalVersion(RecordedWith[(RecordedWith.LastIndexOf(' ') + 1)..]);
}

/// <summary>
/// A race run with a released application and kept as a reference: the event file it saved, the steps that were done and
/// the outcome as text. See docs/race-rehearsal.md.
/// </summary>
internal sealed partial record RaceRecording(string Name, RaceScript Script, string Outcome, byte[] EventFile)
{
    public const string EventFileSuffix = ".ost.gz", StepsSuffix = ".steps.json", OutcomeSuffix = ".outcome.txt";
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "race-baseline");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, IndentSize = 1, NewLine = "\n", PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true
    };

    public static IReadOnlyList<string> Names(string? folder = null) => Directory.Exists(folder ?? Folder)
        ? Directory.GetFiles(folder ?? Folder, "*" + StepsSuffix).Select(x => Path.GetFileName(x)[..^StepsSuffix.Length]).Order(StringComparer.Ordinal).ToArray() : [];

    public static RaceRecording Read(string name, string? folder = null)
    {
        folder ??= Folder;
        using var packed = new GZipStream(File.OpenRead(Path.Combine(folder, name + EventFileSuffix)), CompressionMode.Decompress);
        using var file = new MemoryStream();
        packed.CopyTo(file);
        return new(name, JsonSerializer.Deserialize<RaceScript>(File.ReadAllBytes(Path.Combine(folder, name + StepsSuffix)), Json)!,
            File.ReadAllText(Path.Combine(folder, name + OutcomeSuffix)), file.ToArray());
    }

    public void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        using (var packed = new GZipStream(File.Create(Path.Combine(folder, Name + EventFileSuffix)), CompressionLevel.SmallestSize)) { packed.Write(EventFile); }
        File.WriteAllText(Path.Combine(folder, Name + StepsSuffix), JsonSerializer.Serialize(Script, Json) + "\n");
        File.WriteAllText(Path.Combine(folder, Name + OutcomeSuffix), Outcome);
    }

    /// <summary>Everyone the event file names as the one who did something, read from the database without the application.</summary>
    public static IReadOnlySet<string> Operators(byte[] eventFile) => ReadDatabase(eventFile, connection =>
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in Rows(connection, "SELECT name FROM sqlite_master WHERE type = 'table'").Select(x => (string)x[0].Value!).ToArray())
        {
            foreach (var (column, value) in Rows(connection, $"SELECT * FROM \"{table}\"").SelectMany(x => x))
            {
                if (value is not string text) { continue; }
                if (OperatorColumn().IsMatch(column)) { found.Add(text); }
                foreach (Match x in OperatorInJson().Matches(text)) { found.Add(x.Groups[1].Value); }
            }
        }
        return found;
    });

    /// <summary>The results XML files as they are in the database, byte by byte.</summary>
    public static IReadOnlyDictionary<Guid, byte[]> ApprovedXml(byte[] eventFile) => ReadDatabase(eventFile, connection =>
        Rows(connection, "SELECT Id, Xml FROM ApprovedResults").ToDictionary(x => Guid.Parse((string)x[0].Value!), x => (byte[])x[1].Value!));

    [GeneratedRegex("(Operator|By)$")] private static partial Regex OperatorColumn();
    [GeneratedRegex("\"[A-Za-z]*(?:Operator|By)\":\"([^\"]*)\"")] private static partial Regex OperatorInJson();

    public static IEnumerable<(string Column, object? Value)[]> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read()) { yield return Enumerable.Range(0, reader.FieldCount).Select(i => (reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i))).ToArray(); }
    }

    public static T ReadDatabase<T>(byte[] eventFile, Func<SqliteConnection, T> read)
    {
        var path = Path.Combine(Path.GetTempPath(), "openskitime-recording-" + Guid.NewGuid().ToString("N") + ".ost");
        try
        {
            File.WriteAllBytes(path, eventFile);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);
            connection.Open();
            return read(connection);
        }
        finally { File.Delete(path); }
    }

    public static SeriesWorkspace CreateWorkspace(RaceEnvironment? environment = null)
    {
        var decoders = new AlgeDecoderFactory();
        return new(new SqliteSeriesFileStore(decoders, environment), decoders, environment);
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
            await workspace.OpenUpgradedAsync(path);
            return await use(workspace);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
