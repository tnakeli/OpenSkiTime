using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>Merge calendar data into the same draft whether it comes from a form or a saved event.</summary>
public static class FisEventPreparation
{
    public static SeriesValues Series(FisCalendarEvent selected, bool creating, string name, string location, string organizer, string nation)
    {
        ArgumentNullException.ThrowIfNull(selected);
        return new(!creating && !selected.HasEventName ? name : selected.Name,
            string.IsNullOrWhiteSpace(selected.Location) ? location : selected.Location,
            string.IsNullOrWhiteSpace(selected.Organizer) ? organizer : selected.Organizer,
            selected.StartDate, selected.EndDate, string.IsNullOrWhiteSpace(selected.Nation) ? nation : selected.Nation,
            $"{selected.Season - 1}/{selected.Season % 100:00}");
    }

    public static IReadOnlyList<CompetitionValues> Preview(FisCalendarEvent selected, IReadOnlyList<CompetitionValues> existing,
        out bool ambiguous)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var races = selected.Competitions;
        // The save rejects an ambiguous match. The editor then shows the races as supplied.
        var matched = CalendarCompetitionMerge.Match(existing, races, out ambiguous);
        var preview = new CompetitionValues[races.Count];
        for (var i = 0; i < races.Count; i++)
        {
            var race = races[i];
            preview[i] = !ambiguous && matched[i] is { } index ? CalendarCompetitionMerge.Merge(existing[index],
                selected.HasEventName ? race : race with { Name = existing[index].Name }).Validated() : race;
        }
        return preview;
    }

    public static CompetitionValues Competition(FisCompetitionData data, CompetitionValues draft, bool creating,
        int season, string codex, string location, string nation, CompetitionTechnicalDelegateInfo? previousTd)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(draft);
        var race = data.Competition;
        var discipline = race.EventCode.ToUpperInvariant() switch
        { "SL" => Discipline.Slalom, "GS" => Discipline.GiantSlalom, "SG" => Discipline.SuperG, "DH" => Discipline.Downhill,
            "AC" => Discipline.AlpineCombined, _ => throw new DomainValidationException("This FIS event is not supported. No fields were changed.") };
        var importedTd = data.TechnicalDelegate;
        if (previousTd is not null && importedTd is { Number.Length: 0 }
            && string.Equals(importedTd.LastName, previousTd.LastName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(importedTd.FirstName, previousTd.FirstName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(importedTd.Nation, previousTd.Nation, StringComparison.OrdinalIgnoreCase))
        { importedTd = importedTd with { Number = previousTd.Number }; }
        var calendar = new CompetitionCalendarData(season, race.PlaceName ?? location, race.PlaceNationCode ?? nation,
            race.CategoryCode, race.GenderCode ?? "", importedTd ?? previousTd, data.Source, race.Id > 0 ? race.Id : null).Validated();
        return (draft with
        {
            Name = data.EventName ?? (string.IsNullOrWhiteSpace(draft.Name) ? $"{calendar.Location} {race.EventCode}" : draft.Name),
            ShortLabel = string.IsNullOrWhiteSpace(draft.ShortLabel) ? $"{race.EventCode} {calendar.Gender} {codex}" : draft.ShortLabel,
            Date = race.Date, Discipline = discipline, RaceType = RaceType.Fis, FisCode = codex, Calendar = calendar,
            RunCount = creating && discipline is Discipline.Downhill or Discipline.SuperG ? 1 : draft.RunCount
        }).Validated();
    }
}
