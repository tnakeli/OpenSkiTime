using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private async Task<ControlReply> OverviewAsync(ReadQuery query, CancellationToken ct)
    {
        var id = CompetitorId(query.Args, "id");
        long? listRevision = null;
        Guid? listCompetition = null;
        if (query.Name == "competitors.show" && (id is null || query.Args.Text("competition") is not null ||
            query.Args.Number("run") is not null || query.Args.Number("bib") is not null || query.Args.Text("list") is not null))
        {
            if (id is not null || query.Args.Text("competition") is not { } target ||
                query.Args.Number("run") is not { } run || query.Args.Number("bib") is not { } bib)
            { throw CommandArguments.Invalid("Give either an ID or a competition, run and bib."); }
            var index = await workspace.ReadRaceIndexAsync(ct);
            var competition = ReadQuery.Resolve(index, target);
            listCompetition = competition.Id;
            var deskLists = await workspace.ReadStartListsAsync(competition.Id, ct);
            if (index.Revision != deskLists.SeriesRevision) { throw ReadQuery.Conflict(); }
            var listId = query.Args.Id("list");
            var lists = RaceSnapshot.Current(deskLists).Where(x => x.Plan.RunNumber == run &&
                (listId is null || x.Id == listId)).ToArray();
            if (lists.Length != 1 || lists[0].SourceNeedsRebuild)
            { throw CommandArguments.Invalid("Choose one current start list from startlists.list."); }
            var entriesOnList = lists[0].Plan.Entries.Where(x => x.Bib == bib).ToArray();
            if (entriesOnList.Length != 1) { throw CommandArguments.Invalid("The bib must identify one starter."); }
            id = entriesOnList[0].Entrant.CompetitorId;
            listRevision = deskLists.SeriesRevision;
        }
        var view = await workspace.ReadOverviewAsync(id, query.Name == "pdf.status", ct);
        if (listRevision is not null && (view.Series.Revision != listRevision ||
            ReadQuery.Resolve(view.Series, query.Args.Text("competition")!).Id != listCompetition))
        { throw ReadQuery.Conflict(); }
        var series = view.Series;
        var desk = view.Desk;
        var race = query.Name != "competitors.show" && query.Args.Text("competition") is { } name ? ReadQuery.Resolve(series, name) : null;
        query.Basis = query.Basis with { Series = series.Id, SeriesRevision = series.Revision, Competition = race?.Id };
        var entries = desk.Participations.Where(x => x.Participates);
        switch (query.Name)
        {
            case "series.show":
                return query.Answer(new
                {
                    series.Id, series.Values.Name, series.Values.Location, series.Values.Organizer, series.Values.StartDate,
                    series.Values.EndDate, series.Values.Nation, series.Values.Season, races = series.Competitions.Count,
                    competitors = desk.Competitors.Count
                });
            case "competitions.list":
                var byRace = entries.ToLookup(p => p.CompetitionId);
                var lists = view.Runs.ToLookup(x => x.CompetitionId);
                return query.Answer(series.Competitions.Select(c => new
                {
                    c.Id, c.Values.ShortLabel, c.Values.Name, c.Values.Date, c.Values.Discipline, c.Values.RaceType,
                    c.Values.FisCode, c.Values.RunCount, entries = byRace[c.Id].Count(),
                    runs = lists[c.Id].Select(x => x.Number).Distinct()
                }));
            case "competitors.find":
                var entered = entries.ToLookup(x => x.CompetitorId, x => x.CompetitionId);
                var category = query.Args.Text("category");
                return query.Page(desk.Competitors.Where(x => (race is null || entered[x.Id].Contains(race.Id))
                        && Matches(x.Id, x.Values, query.Args.Text("text")))
                    .OrderBy(x => x.Values.Surname, StringComparer.Ordinal).ThenBy(x => x.Values.FirstName, StringComparer.Ordinal)
                    .ThenBy(x => x.Id).Select(x => new
                    {
                        x.Id, x.Values.Surname, x.Values.FirstName, x.Values.BirthYear, x.Values.FederationCode, x.Values.Nation,
                        x.Values.Club, x.Values.Gender, category = CategoryResolver.Resolve(x.Values, desk.Categories),
                        races = entered[x.Id].Order()
                    }).Where(x => category is null || x.category.Equals(category, StringComparison.OrdinalIgnoreCase)));
            case "competitors.show":
                var competitor = desk.Competitors.FirstOrDefault(x => x.Id == id) ??
                    throw CommandArguments.Invalid("Competitor not found. See competitors.find.");
                query.Basis = query.Basis with { Evidence = ReadQuery.Digest(competitor.Id) };
                var athlete = competitor.Values;
                var points = desk.FisPointsOf(competitor.Id);
                var participation = desk.Participations.Where(x => x.CompetitorId == id).ToDictionary(x => x.CompetitionId);
                return query.Answer(new
                {
                    id, athlete.Surname, athlete.FirstName, athlete.BirthYear, athlete.FederationCode, athlete.Nation,
                    athlete.Club, athlete.Gender, category = CategoryResolver.Resolve(athlete, desk.Categories),
                    points = points is null ? null : new { points.ListCode, points.Dh, points.Sg, points.Sl, points.Gs, points.Ac, points.All },
                    races = series.Competitions.Select(c => new
                    {
                        c.Id, c.Values.ShortLabel, entered = participation.GetValueOrDefault(c.Id)?.Participates ?? false,
                        importedBib = participation.GetValueOrDefault(c.Id)?.ImportedBib,
                        places = from run in view.Runs where run.CompetitionId == c.Id
                                 join place in view.Places on run.ListId equals place.ListId
                                 select new { run.Number, run.ListId, run.Revision, place.Bib, place.Position }
                    })
                });
            case "categories.list":
                var counts = desk.Competitors.ToLookup(x => CategoryResolver.Resolve(x.Values, desk.Categories));
                return query.Answer(desk.Categories.Select(c => new
                {
                    c.Id, c.Values.Label, c.Values.BirthYearMin, c.Values.BirthYearMax, c.Values.Gender, c.Values.DisplayOrder,
                    competitors = counts[c.Values.Label].Count()
                }));
            case "points.lists":
                return query.Answer((desk.PointsLists ?? []).Select(x => new
                {
                    x.Code, x.Name, x.ValidFrom, x.ValidTo,
                    competitors = desk.FisPoints?.Values.Count(p => p.ListCode.Equals(x.Code, StringComparison.OrdinalIgnoreCase)) ?? 0
                }));
            case "pdf.status":
                return PdfStatus(query, new(workspace.FilePath!, series, null, desk, view.PdfSettings!, [], [], null, null));
            default: throw CommandArguments.Invalid("Unknown event series command.");
        }
    }

    internal Guid? CompetitorId(CommandArguments args, string key) =>
        Aliases is { } aliases && args.Text(key) is { } alias
            ? aliases.FindCompetitor(alias) ?? throw ProtectedReplies.InvalidReference()
            : args.Id(key);

    private bool Matches(Guid id, CompetitorValues athlete, string? text) => text is null ||
        (Aliases is { } aliases
            ? aliases.FindCompetitor(text) == id || aliases.FindClub(text) is { } club && athlete.Club == club
            : new[] { athlete.Surname + " " + athlete.FirstName, athlete.FirstName + " " + athlete.Surname,
                athlete.FederationCode, athlete.Nation, athlete.Club }
                .Any(value => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true));
}
