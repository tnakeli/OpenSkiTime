using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed class CategoryRulePresetStore(string? localDataDirectory = null)
{
    private readonly string _path = Path.Combine(localDataDirectory ?? LocalDataDirectory.Path,
        "category-rules.json");

    public async Task SaveAsync(IReadOnlyList<CategoryRuleValues> rules, IReadOnlyList<CategoryRuleValues>? expected = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Count == 0) { throw new DomainValidationException("Add category rules before saving a reusable set."); }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new Preset(1, rules)));
            if (expected is not null && !(await ReadAsync()).SequenceEqual(expected)) { throw new SeriesConflictException(); }
            File.Move(temporary, _path, overwrite: expected is not { Count: 0 });
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }

    public async Task<IReadOnlyList<CategoryRuleValues>> LoadAsync()
    {
        var saved = await ReadAsync();
        return saved.Count != 0 ? saved : throw new DomainValidationException("No saved category rule set was found on this computer.");
    }

    internal async Task<IReadOnlyList<CategoryRuleValues>> ReadAsync()
    {
        if (!File.Exists(_path)) { return []; }
        Preset? preset;
        try { preset = JsonSerializer.Deserialize<Preset>(await File.ReadAllTextAsync(_path)); }
        catch (JsonException) { throw new DomainValidationException("The saved category rule set cannot be read."); }
        if (preset is not { Version: 1, Rules: { Count: > 0 } } || preset.Rules.Any(x => x is null))
        {
            throw new DomainValidationException("The saved category rule set is empty or unsupported.");
        }
        return preset.Rules;
    }

    private sealed record Preset(int Version, IReadOnlyList<CategoryRuleValues> Rules);
}
