using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>A local copy of one event's age classes. An empty selection names a set that does not exist yet.</summary>
public sealed record CategoryRulePreset(string Name, IReadOnlyList<CategoryRuleValues> Rules)
{
    public const string DefaultName = "Saved rules";

    public static string CleanName(string name)
    {
        var clean = name?.Trim();
        if (string.IsNullOrEmpty(clean) || clean.Length > 80 || clean.Any(char.IsControl))
        { throw new DomainValidationException("Enter a category set name of 1 to 80 characters."); }
        return clean;
    }

    public static CategoryRulePreset Find(IReadOnlyList<CategoryRulePreset> sets, string name)
    {
        var clean = CleanName(name);
        return sets.FirstOrDefault(x => string.Equals(x.Name, clean, StringComparison.OrdinalIgnoreCase)) ?? new(clean, []);
    }
}
