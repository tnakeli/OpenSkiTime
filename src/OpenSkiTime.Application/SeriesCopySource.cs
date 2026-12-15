using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>One race of a copy source, with its race information (saved, or empty when none was saved).</summary>
public sealed record CopySourceRace(CompetitionDetails Competition, RaceInformation Information)
{
    public string Label => $"{Competition.Values.ShortLabel} · {Competition.Values.Date:dd.MM.yyyy} · {Competition.Values.Discipline.DisplayName()}";
}

/// <summary>The races of an event series to copy race parameters from: the open series or another event file.</summary>
public sealed record SeriesCopySource(string FilePath, string SeriesName, IReadOnlyList<CopySourceRace> Races,
    IReadOnlyList<CategoryRuleValues> CategoryRules);

/// <summary>Reads another event series file for copying without changing it.</summary>
public interface ISeriesCopySourceReader
{
    Task<SeriesCopySource> ReadCopySourceAsync(string filePath, CancellationToken ct = default);
}
