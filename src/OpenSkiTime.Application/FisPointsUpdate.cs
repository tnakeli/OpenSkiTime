using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>Fields supplied by the list. Missing optional fields leave even an unfinished editor value alone.</summary>
public sealed record FisIdentity(string Code, string Surname, string? FirstName, int? BirthYear, Gender? Gender,
    string? Nation, string? Club)
{
    public static FisIdentity? From(FisAthlete? athlete) =>
        athlete is null || string.IsNullOrWhiteSpace(athlete.Surname) ? null :
            new(athlete.Code, athlete.Surname, athlete.FirstName.Length > 0 ? athlete.FirstName : null, athlete.BirthYear,
                athlete.Gender, athlete.Nation is { Length: 3 } nation ? nation : null,
                string.IsNullOrWhiteSpace(athlete.Club) ? null : athlete.Club);

    public CompetitorValues Merge(CompetitorValues? old) => new(Surname, FirstName ?? old?.FirstName ?? "",
        BirthYear ?? old?.BirthYear, Code, Nation ?? old?.Nation, Club ?? old?.Club, Gender ?? old?.Gender);
}

public sealed record FisPointsUpdate(DeskBatch Batch, int DuplicateCodes, int MissingCodes)
{
    public static CompetitorFisPoints Points(FisPointsList list, FisAthlete? athlete, decimal? general = null)
    {
        ArgumentNullException.ThrowIfNull(list);
        return CompetitorFisPoints.FromList(list.ListCode, athlete?.Points) with { All = general };
    }

    /// <summary>A code selects a new athlete. Otherwise update each unique saved code, preserving general points.</summary>
    public static FisPointsUpdate Prepare(SeriesOverview view, FisPointsList list, string? code)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(list);
        var series = view.Series;
        var year = series.Values.EndDate.Year;
        var rows = new List<DeskBatchRow>();
        var missing = 0;
        var duplicates = 0;
        var groups = view.Desk.Competitors.Where(x => !string.IsNullOrWhiteSpace(x.Values.FederationCode))
            .GroupBy(x => x.Values.FederationCode!.Trim(), StringComparer.OrdinalIgnoreCase);
        if (code is not null)
        {
            if (groups.Any(g => g.Key.Equals(code, StringComparison.OrdinalIgnoreCase)))
            { throw new DomainValidationException("This code is already in the event."); }
            if (!list.Athletes.TryGetValue(code, out var athlete) || FisIdentity.From(athlete) is not { } identity)
            { throw new DomainValidationException("Select a code from the saved list with points.search."); }
            rows.Add(new(null, identity.Merge(null).Validated(year), [], Points(list, athlete), true));
        }
        else
        {
            foreach (var group in groups)
            {
                if (group.Count() != 1) { duplicates++; continue; }
                var existing = group.Single();
                list.Athletes.TryGetValue(group.Key, out var athlete);
                var before = view.Desk.FisPointsOf(existing.Id);
                var after = Points(list, athlete, before?.All);
                var values = FisIdentity.From(athlete)?.Merge(existing.Values).Validated(year) ?? existing.Values;
                if (before == after && values == existing.Values) { continue; }
                if (athlete is null) { missing++; }
                rows.Add(new(existing.Id, values, [], after, true));
            }
        }
        return new(new(series.Id, series.Revision, rows, [], [list.Info]), duplicates, missing);
    }
}
