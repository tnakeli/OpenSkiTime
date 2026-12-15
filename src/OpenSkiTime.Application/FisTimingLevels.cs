namespace OpenSkiTime.Application;

/// <summary>One FIS timing level with a short description of the race categories it covers.</summary>
public sealed record FisTimingLevelChoice(int Level, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// FIS timing levels of alpine race categories (Timing Booklet 2.67, section 1.1, page 4). Para Alpine has a separate
/// table and is not covered.
/// </summary>
public static class FisTimingLevels
{
    public static IReadOnlyList<FisTimingLevelChoice> All { get; } =
    [
        new(0, "0 · OWG, WSC, World Cup"),
        new(1, "1 · Continental cups, WJC, UVS"),
        new(2, "2 · National championships (NC)"),
        new(3, "3 · FIS, junior, NJR, CIT, YOG"),
        new(4, "4 · Entry League (ENL)"),
    ];

    private static readonly Dictionary<string, int> s_byCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OWG"] = 0, ["WSC"] = 0, ["WC"] = 0, ["WQUA"] = 0, ["COM"] = 0,
        ["ANC"] = 1, ["EC"] = 1, ["ECOM"] = 1, ["EQUA"] = 1, ["FEC"] = 1, ["NAC"] = 1, ["SAC"] = 1, ["UVS"] = 1, ["WJC"] = 1,
        ["NC"] = 2,
        ["FIS"] = 3, ["FQUA"] = 3, ["JUN"] = 3, ["NJC"] = 3, ["NJR"] = 3, ["UNI"] = 3, ["CIT"] = 3, ["CITWC"] = 3,
        ["YOG"] = 3, ["AWG"] = 3, ["CISM"] = 3, ["EYOF"] = 3,
        ["ENL"] = 4,
    };

    /// <summary>The timing level of a FIS race category, or null for an unknown or empty category.</summary>
    public static int? ForCategory(string? category)
        => category is { } code && s_byCategory.TryGetValue(code.Trim(), out var level) ? level : null;
}
