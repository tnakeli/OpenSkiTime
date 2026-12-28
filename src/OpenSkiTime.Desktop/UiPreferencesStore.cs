using System.Text.Json;

namespace OpenSkiTime.Desktop;

/// <summary>Local display preferences of this user, kept outside event files.</summary>
public sealed record UiPreferences(bool AdvancedMode, IReadOnlyList<PdfReportScope> CollapsedPdfGroups, bool TimingDetails = false)
{
    public bool AiControl { get; init; }
    public bool AiChanges { get; init; }
    public bool SkipAiApprovals { get; init; }
    public bool AiPseudonyms { get; init; }
    public static UiPreferences Default { get; } = new(false, []);
}

public sealed class UiPreferencesStore(string? directory = null)
{
    private readonly string _path = Path.Combine(directory ?? LocalDataDirectory.Path, "ui-preferences.json");
    // CollapsedPdfGroups was added later: files without it read as no folded groups, and older versions ignore it.
    // TimingDetails came later still: a file without it reads as details hidden.
    internal string LocalDirectory => Path.GetDirectoryName(_path)!;
    private sealed record Document(int Version, bool AdvancedMode, string[]? CollapsedPdfGroups = null, bool TimingDetails = false,
        bool AiControl = false, bool AiChanges = false, bool SkipAiApprovals = false, bool AiPseudonyms = false);

    public UiPreferences Load()
    {
        if (!File.Exists(_path)) { return UiPreferences.Default; }
        var saved = JsonSerializer.Deserialize<Document>(File.ReadAllText(_path));
        if (saved is not { Version: 1 }) { return UiPreferences.Default; }
        // Unknown group names (from a newer version) are skipped rather than failing the other preferences.
        var names = saved.CollapsedPdfGroups ?? [];
        return new(saved.AdvancedMode, Enum.GetValues<PdfReportScope>().Where(x => names.Contains(x.ToString(), StringComparer.Ordinal)).ToArray(),
            saved.TimingDetails)
        {
            AiPseudonyms = saved.AiPseudonyms, AiControl = saved.AiControl, AiChanges = saved.AiControl && saved.AiChanges,
            SkipAiApprovals = saved.AiControl && saved.AiChanges && saved.SkipAiApprovals
        };
    }

    // Each preference is written over the current file, so one window saving its folded groups keeps the advanced mode
    // another window saved meanwhile.
    public void SaveAdvancedMode(bool advancedMode) => Update(x => x with { AdvancedMode = advancedMode });

    public void SaveTimingDetails(bool timingDetails) => Update(x => x with { TimingDetails = timingDetails });

    public void SaveAiPseudonyms(bool enabled) => Update(x => x with { AiPseudonyms = enabled });

    public void SaveAiControl(bool enabled, bool changes = false, bool skipApprovals = false) => Update(x => x with
    {
        AiControl = enabled, AiChanges = enabled && changes, SkipAiApprovals = enabled && changes && skipApprovals
    });

    public void SaveCollapsedPdfGroups(IEnumerable<PdfReportScope> collapsed)
    {
        ArgumentNullException.ThrowIfNull(collapsed);
        var groups = collapsed.Distinct().Order().ToArray();
        Update(x => x with { CollapsedPdfGroups = groups });
    }

    // The read, change and write run under a lock file shared by every OpenSkiTime process of this user, so two windows
    // saving at the same moment cannot write over each other's change.
    private void Update(Func<UiPreferences, UiPreferences> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var gate = Lock();
        Save(change(LoadForUpdate()));
    }

    // Another window holds the lock only for one small write; after two seconds the save fails like any other write error.
    private FileStream Lock()
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    // An unreadable file is replaced: the value being saved matters more than settings that can no longer be read.
    private UiPreferences LoadForUpdate()
    {
        try { return Load(); }
        catch (JsonException) { return UiPreferences.Default; }
    }

    private void Save(UiPreferences preferences)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Document(1, preferences.AdvancedMode,
                    preferences.CollapsedPdfGroups.Select(x => x.ToString()).ToArray(), preferences.TimingDetails,
                    preferences.AiControl, preferences.AiChanges, preferences.SkipAiApprovals, preferences.AiPseudonyms));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }
}
