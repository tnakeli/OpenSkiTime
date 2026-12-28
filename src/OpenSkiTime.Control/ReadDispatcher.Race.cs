using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private static ReadBasis RaceBasis(ReadBasis basis, RaceReading reading, Guid competition, RaceParts parts)
    {
        var race = reading.Race;
        return basis with
        {
            Series = race.Series.Id, SeriesRevision = race.Series.Revision, Competition = competition,
            RunSelection = parts.HasFlag(RaceParts.Timing) ? reading.RunSelection : null,
            Evidence = ReadQuery.Digest(new
            {
                information = race.SavedInformation?.Revision, report = race.TimingReport?.Revision, reading.ActiveList,
                runs = reading.Runs.Select(x => new { x.List.Id, x.List.Revision, x.Timing.AuditVersion,
                    observations = x.Timing.Observations.Select(o => new { o.Observation.Key, o.Bib, o.State }) }),
                supporting = race.SupportingClocks.Select(x => new { x.ListId, count = x.Packets.Count, sessions = x.Sessions.Count })
            })
        };
    }

    private async Task<ControlReply> RaceAsync(ReadQuery query, CancellationToken ct)
    {
        var named = query.Args.Text("competition");
        var implicitRun = query.Name.StartsWith("timing.", StringComparison.Ordinal) && named is null;
        var session = workspace.Session;
        if (implicitRun && query.Args.Number("run") is not null || named is not null &&
            query.Name.StartsWith("timing.", StringComparison.Ordinal) && query.Args.Number("run") is null)
        { throw CommandArguments.Invalid("Give both the competition and run, or leave both out."); }
        var target = implicitRun ? session.Armed ?? session.Viewed : null;
        var competition = named is not null ? ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), named).Id :
            target?.CompetitionId ?? throw new ControlException(ControlErrors.Blocked, "Choose a competition and run.");
        var parts = query.Name switch
        {
            "announcements.list" => RaceParts.Announcements,
            "timing.clocks" or "timing.eet-preview" => RaceParts.Timing | RaceParts.SupportingClocks,
            "report.show" or "report.files" => RaceParts.Reports,
            "report.missing" => ReportParts,
            "results.show" or "results.penalty" or "results.files" or "pdf.status" => RaceParts.Timing | RaceParts.Reports,
            _ when query.Name.StartsWith("timing.", StringComparison.Ordinal) => RaceParts.Timing,
            _ => RaceParts.None
        };
        var reading = await workspace.ReadRaceViewAsync(competition, parts, decoders, ct);
        var race = reading.Race;
        if (named is not null && ReadQuery.Resolve(race.Series, named).Id != competition ||
            implicitRun && (session.Armed ?? session.Viewed) != target) { throw ReadQuery.Conflict(); }

        query.Basis = RaceBasis(query.Basis, reading, competition, parts);
        if (query.Name is "results.show" or "results.penalty" or "results.files" or "report.missing")
        { query.Basis = ResultsBasis(query.Basis, reading); }
        var c = race.Competition.Values;
        if (query.Name is "competitions.show" or "raceinfo.show")
        { query.Basis = query.Basis with { Evidence = null }; }
        switch (query.Name)
        {
            case "competitions.show":
                return query.Answer(new
                {
                    race.Competition.Id, c.Name, c.ShortLabel, c.Date, c.Discipline, c.RaceType, c.RunCount, c.IntermediateCount,
                    c.FisCode, c.CourseName, c.StartAltitudeMeters, c.FinishAltitudeMeters, c.VerticalDropMeters,
                    c.HomologationNumber, c.CourseLengthMeters,
                    calendar = c.Calendar is { } cal ? new { cal.Season, cal.Location, cal.Nation, cal.Category, cal.Gender, cal.RaceId,
                        technicalDelegate = cal.TechnicalDelegate is { } td ? new { surname = td.LastName, td.FirstName, td.Nation, td.Number } : null } : null
                });
            case "competitions.checklist": return Checklist(query, race);
            case "raceinfo.show":
                var info = race.Information.WithRunsFor(race.Competition.Values);
                return query.Answer(new { info.Category, info.Jury, info.Runs, revision = race.SavedInformation?.Revision });
            case "announcements.list":
                var announcements = race.Announcements;
                query.Basis = query.Basis with { Evidence = ReadQuery.Digest(announcements) };
                return query.Answer(announcements.Select(x => new { x.Id, x.Text, x.PostedAt, x.Operator }));
            case "startlists.list":
                return query.Answer(race.StartLists.Revisions.Select(x => new
                {
                    x.Id, x.Plan.RunNumber, x.Plan.Gender, x.Revision, x.CreatedAt, x.Operator, x.Reason,
                    starters = x.Plan.Entries.Count, x.HasCapture, x.SourceNeedsRebuild
                }));
            case "startlists.show" or "startlists.evidence":
                return StartList(query, race);
            case "report.show" or "report.missing" or "report.files":
                return await ReportAsync(query, reading, ct);
            case "results.show" or "results.penalty" or "results.files" or "pdf.status":
                return await ResultsAsync(query, reading);
            default:
                return await TimingAsync(query, reading, target?.RunNumber ?? query.Args.Number("run")!.Value);
        }
    }

    private ControlReply Checklist(ReadQuery query, RaceSnapshot race)
    {
        static string Number(int? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "";
        var c = race.Competition.Values;
        var fis = c.RaceType == RaceType.Fis;
        var calendar = c.Calendar;
        var td = calendar?.TechnicalDelegate;
        var info = race.Information;
        return query.Answer(new
        {
            competition = RaceSetupChecklist.Competition(new(c.ShortLabel, c.Name, c.Date.ToString("O", CultureInfo.InvariantCulture),
                calendar?.Location ?? "", calendar?.Nation ?? "", fis, calendar?.Category ?? "", c.FisCode ?? "", Number(calendar?.Season))),
            course = RaceSetupChecklist.CourseAndDelegate(new(fis, c.CourseName ?? "", c.HomologationNumber ?? "",
                Number(c.StartAltitudeMeters), Number(c.FinishAltitudeMeters), Number(c.VerticalDropMeters), Number(c.CourseLengthMeters),
                td?.LastName ?? "", td?.FirstName ?? "", td?.Nation ?? "", td?.Number ?? "")),
            organization = RaceSetupChecklist.Organization(info.Jury.Where(x => x.Function != "TechnicalDelegate")
                .Select(x => (RaceInformation.JuryFunctionLabel(x.Function), x.Person.LastName)).ToArray(),
                info.Runs.Select(x => new RaceSetupChecklist.RunPeople(x.Number, x.CourseSetter.LastName, x.Forerunners?.Count ?? 0)).ToArray()),
            runs = RaceSetupChecklist.Runs(info.Runs.Select(x => new RaceSetupChecklist.RunCourse(x.Number, Number(x.Gates), Number(x.TurningGates),
                x.StartTime, x.Course, Number(x.StartAltitude), Number(x.FinishAltitude), Number(x.Drop), Number(x.Length), x.Homologation)).ToArray(), fis),
            timingReport = desktop(query.Name).TimingReportSetup
        });
    }

    private static ControlReply StartList(ReadQuery query, RaceSnapshot race)
    {
        var run = query.Args.Number("run");
        var revision = query.Args.Number("revision");
        var id = query.Args.Text("list");
        var matches = (revision is null && id is null ? race.CurrentLists : race.StartLists.Revisions)
            .Where(x => x.Plan.RunNumber == run && (revision is null || x.Revision == revision)
                && (id is null || x.Id.ToString().Equals(id, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length != 1) { throw CommandArguments.Invalid("Choose one saved run and revision from startlists.list."); }
        var list = matches[0];
        var plan = list.Plan;
        query.Basis = ListBasis(query.Basis.Instance, query.Basis.Generation, race, list);
        if (query.Name == "startlists.evidence")
        {
            return query.Answer(new
            {
                list.Id, list.Revision, plan.RunNumber, plan.RuleVersion, plan.Seed, plan.Options, plan.PointsList,
                plan.Setup, plan.SourceListId, plan.Changes, list.Operator, list.Reason, list.SourceNeedsRebuild
            });
        }
        var previous = plan.SourceResults.ToDictionary(x => x.CompetitorId);
        return query.Page(plan.Entries.OrderBy(e => e.Position).Select(e => new
        {
            e.Position, e.Bib, e.Entrant.CompetitorId, e.Entrant.Athlete.Surname, e.Entrant.Athlete.FirstName,
            e.Entrant.Athlete.FederationCode, e.Entrant.Athlete.Nation, e.Entrant.Athlete.Club, e.Entrant.Class,
            e.Entrant.Points, e.Group, previousHundredths = previous.GetValueOrDefault(e.Entrant.CompetitorId)?.Hundredths
        }), new { list.Id, plan.CompetitionId, plan.RunNumber, list.Revision, list.SourceNeedsRebuild });
    }
}
