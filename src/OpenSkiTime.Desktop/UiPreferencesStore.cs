using System.Text.Json;

namespace OpenSkiTime.Desktop;

/// <summary>Local display preferences of this user, kept outside event files.</summary>
public sealed record UiPreferences(bool AdvancedMode, IReadOnlyList<PdfReportScope> CollapsedPdfGroups)
{
    public static UiPreferences Default { get; } = new(false, []);
}

public sealed class UiPreferencesStore(string? directory = null)
{
    private readonly string _path = Path.Combine(directory ?? LocalDataDirectory.Path, "ui-preferences.json");
    // CollapsedPdfGroups was added later: files without it read as no folded groups, and older versions ignore it.
    private sealed record Document(int Version, bool AdvancedMode, string[]? CollapsedPdfGroups = null);

    public UiPreferences Load()
    {
        if (!File.Exists(_path)) { return UiPreferences.Default; }
        var saved = JsonSerializer.Deserialize<Document>(File.ReadAllText(_path));
        if (saved is not { Version: 1 }) { return UiPreferences.Default; }
        // Unknown group names (from a newer version) are skipped rather than failing the other preferences.
        var names = saved.CollapsedPdfGroups ?? [];
        return new(saved.AdvancedMode, Enum.GetValues<PdfReportScope>().Where(x => names.Contains(x.ToString(), StringComparer.Ordinal)).ToArray());
    }

    // Each preference is written over the current file, so one window saving its folded groups keeps the advanced mode
    // another window saved meanwhile.
    public void SaveAdvancedMode(bool advancedMode) => Save(LoadForUpdate() with { AdvancedMode = advancedMode });

    public void SaveCollapsedPdfGroups(IEnumerable<PdfReportScope> collapsed)
    {
        ArgumentNullException.ThrowIfNull(collapsed);
        Save(LoadForUpdate() with { CollapsedPdfGroups = collapsed.Distinct().Order().ToArray() });
    }

    // An unreadable file is replaced: the value being saved matters more than settings that can no longer be read.
    private UiPreferences LoadForUpdate()
    {
        try { return Load(); }
        catch (JsonException) { return UiPreferences.Default; }
    }

    private void Save(UiPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Document(1, preferences.AdvancedMode,
                    preferences.CollapsedPdfGroups.Select(x => x.ToString()).ToArray()));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }
}
