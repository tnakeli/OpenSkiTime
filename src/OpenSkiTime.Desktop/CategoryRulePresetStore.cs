using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed class CategoryRulePresetStore(string? localDataDirectory = null)
{
    private readonly string _path = Path.Combine(localDataDirectory ?? LocalDataDirectory.Path,
        "category-rules.json");

    public async Task SaveAsync(IReadOnlyList<CategoryRuleValues> rules, string name = CategoryRulePreset.DefaultName,
        IReadOnlyList<CategoryRuleValues>? expected = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0 || rules.Any(x => x is null))
        { throw new DomainValidationException("Add category rules before saving a reusable set."); }
        name = CategoryRulePreset.CleanName(name);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Other windows share this file. Keep the read, comparison and atomic replacement under one lock.
        using var writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var sets = (await ReadAsync()).ToList();
        var current = CategoryRulePreset.Find(sets, name);
        if (expected is not null && !current.Rules.SequenceEqual(expected)) { throw new SeriesConflictException(); }
        sets.Remove(current);
        sets.Add(current with { Rules = rules });
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, new PresetFile(2, null, sets));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }

    public async Task<IReadOnlyList<CategoryRuleValues>> LoadAsync(string name = CategoryRulePreset.DefaultName)
    {
        var saved = CategoryRulePreset.Find(await ReadAsync(), name);
        return saved.Rules.Count != 0 ? saved.Rules : throw new DomainValidationException($"No category set named '{saved.Name}' was found on this computer.");
    }

    internal async Task<IReadOnlyList<CategoryRulePreset>> ReadAsync()
    {
        PresetFile? file;
        try { file = JsonSerializer.Deserialize<PresetFile>(await File.ReadAllTextAsync(_path)); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException) { throw new DomainValidationException("The saved category sets cannot be read."); }
        IReadOnlyList<CategoryRulePreset> sets = file switch
        {
            { Version: 1, Rules: { } legacy, Sets: null } => [new(CategoryRulePreset.DefaultName, legacy)],
            { Version: 2, Sets: { } named, Rules: null } => named,
            _ => []
        };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sets.Count == 0 || sets.Any(x => x is null || CategoryRulePreset.CleanName(x.Name) != x.Name
            || !names.Add(x.Name) || x.Rules is not { Count: > 0 } || x.Rules.Any(rule => rule is null)))
        {
            throw new DomainValidationException("The saved category sets are empty, invalid or unsupported.");
        }
        return sets.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record PresetFile(int Version, IReadOnlyList<CategoryRuleValues>? Rules, IReadOnlyList<CategoryRulePreset>? Sets);
}
