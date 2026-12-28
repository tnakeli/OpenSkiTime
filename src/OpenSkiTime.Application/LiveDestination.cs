using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>Fields that identify the race offered to Live, including a change to or from a FIS race.</summary>
public static class LiveDestination
{
    public static bool Changes(CompetitionValues before, CompetitionValues after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return before.RaceType != after.RaceType || before.FisCode != after.FisCode ||
            before.Date != after.Date || before.Discipline != after.Discipline ||
            // A calendar first created for a TD has the same unspecified field as no calendar.
            (before.Calendar?.Gender ?? "") != (after.Calendar?.Gender ?? "") ||
            before.Calendar?.RaceId != after.Calendar?.RaceId ||
            (before.Calendar?.Season ?? FisSeason.FromDate(before.Date)) != (after.Calendar?.Season ?? FisSeason.FromDate(after.Date));
    }

    public static IReadOnlyDictionary<Guid, CompetitionValues> CalendarChanges(SeriesDetails series, IReadOnlyList<CompetitionValues> incoming)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(incoming);
        var existing = series.Competitions;
        var matches = CalendarCompetitionMerge.Match(existing.Select(x => x.Values).ToArray(), incoming, out var ambiguous);
        if (ambiguous) { throw new DomainValidationException("The calendar has ambiguous competition matches."); }
        var changes = new Dictionary<Guid, CompetitionValues>();
        for (var i = 0; i < matches.Length; i++)
        {
            if (matches[i] is not { } index) { continue; }
            var race = existing[index];
            var updated = CalendarCompetitionMerge.Merge(race.Values, incoming[i]);
            if (Changes(race.Values, updated)) { changes.Add(race.Id, updated); }
        }
        return changes;
    }
}
