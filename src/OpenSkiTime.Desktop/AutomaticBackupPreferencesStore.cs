using System.Text.Json;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Desktop;

public sealed class AutomaticBackupPreferencesStore(string? directory = null)
{
    private readonly string _directory = directory ?? LocalDataDirectory.Path;
    private string PreferencesPath => Path.Combine(_directory, "automatic-backups.json");

    public AutomaticBackupSettings Defaults => new(true, Path.Combine(_directory, "Backups"));

    public AutomaticBackupSettings Load()
    {
        if (!File.Exists(PreferencesPath)) { return Defaults; }
        using var stream = File.OpenRead(PreferencesPath);
        var settings = JsonSerializer.Deserialize<AutomaticBackupSettings>(stream);
        return settings is not null && !string.IsNullOrWhiteSpace(settings.Directory) ? settings : Defaults;
    }

    public void Save(AutomaticBackupSettings settings)
    {
        Directory.CreateDirectory(_directory);
        var temporary = PreferencesPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, PreferencesPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
