using System.Text.Json;

namespace OpenSkiTime.AiControl;

/// <summary>
/// How a client finds a running application: one file for each instance in the user's local data folder, there only while
/// AI control is on. A file left behind by a crash is harmless, because the application answers with its instance ID.
/// </summary>
public sealed record InstanceRecord(Guid Instance, string Pipe, int Protocol, string Version, int ProcessId, DateTimeOffset StartedAt)
{
    private const long MaxFileBytes = 16 * 1024;

    /// <summary>The folder of everything the application keeps for this Windows user outside the event files.</summary>
    public static string LocalData => Environment.GetEnvironmentVariable("OPENSKITIME_LOCAL_DATA") is { Length: > 0 } custom
        ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime");

    public static string Folder(string localData) => Path.Combine(localData, "Control");

    private string FileIn(string localData) => Path.Combine(Folder(localData), Instance.ToString("N") + ".json");

    public void Write(string localData)
    {
        Directory.CreateDirectory(Folder(localData));
        var path = FileIn(localData);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this, ControlJson.Default.InstanceRecord));
        File.Move(temporary, path, overwrite: true);
    }

    public void Delete(string localData) => File.Delete(FileIn(localData));

    /// <summary>The records in the folder, the application started last first. Unreadable files are left out.</summary>
    public static IReadOnlyList<InstanceRecord> ReadAll(string localData)
    {
        var folder = Folder(localData);
        if (!Directory.Exists(folder)) { return []; }
        var found = new List<InstanceRecord>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) || id == Guid.Empty) { continue; }
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length > MaxFileBytes) { continue; }
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                if (JsonSerializer.Deserialize(bytes, ControlJson.Default.InstanceRecord) is { } record &&
                    record.Instance == id && record.Pipe == ControlProtocol.PipeName(id) && record.ProcessId > 0)
                { found.Add(record); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { /* Being written or removed at this moment, or not ours. */ }
        }
        return found.OrderByDescending(x => x.StartedAt).ToArray();
    }
}
