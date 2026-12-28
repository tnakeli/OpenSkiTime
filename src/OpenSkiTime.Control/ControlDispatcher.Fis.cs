using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed partial class ControlDispatcher
{
    private sealed record CheckedEvent(FisEventPreview Preview) : LookupData
    {
        internal override ControlReply Page(ReadQuery query)
        {
            if (Preview.ExistingRevision is { } revision) { query.Basis = query.Basis with { SeriesRevision = revision }; }
            return query.Page(Preview.Races,
                new { mode = Preview.ExistingRevision.HasValue ? "Merge" : "Create", Preview.Event, Preview.ExistingRevision });
        }
    }

    private sealed record CourseChoice(FisCourseFilter Filter, FisCourseHomologation Course);
    private sealed record RaceChoice(long Revision, CompetitionValues Values, bool IsCancelled, string Note);

    private async Task<OnlineQuery> PrepareFisLookupAsync(Guid instance, ControlCommand command, CommandArguments args,
        ChangeRequests coordinator, CancellationToken ct)
    {
        if (fis is null) { throw new ControlException(ControlErrors.Blocked, "FIS lookup service is unavailable."); }
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        var raceLookup = command.Name is "fis.race" or "fis.courses";
        if (raceLookup)
        {
            if (series is null) { throw new ControlException(ControlErrors.Blocked, "Open an event first."); }
            series = await workspace.ReadRaceIndexAsync(ct);
        }
        var race = args.Text("competition") is { } selector ? ReadQuery.Resolve(series!, selector) : null;
        var basis = new ReadBasis(instance, generation, series?.Id, series?.Revision, race?.Id,
            Evidence: args.Id("operation") is { } operation ? ReadQuery.Digest(operation) : null);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, series?.Id ?? Guid.Empty, race?.Id);

        if (command.Name == "fis.calendar")
        {
            var season = args.Number("season")!.Value;
            var search = args.Text("search");
            return new(target, async token =>
            {
                var calendar = await fis.CalendarAsync(season, token);
                var events = calendar.Events.Where(e => search is null ||
                    e.Display.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    e.Organizer.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    e.Competitions.Any(r => r.FisCode == search)).ToArray();
                return new LookupRows<FisCalendarEvent>(events, new { season, calendar.SkippedRaces },
                    e => new { e.Id, e.Name, e.Location, e.Nation, e.Organizer, e.StartDate, e.EndDate, e.CompetitionCount, e.MissingCodexCount });
            });
        }
        if (command.Name == "fis.check")
        {
            var selected = coordinator.LookupItem<FisCalendarEvent>(args);
            var create = args.Text("mode") == "Create";
            if (!create && (args.Text("location") ?? args.Text("organizer") ?? args.Text("nation")) is not null)
            { throw CommandArguments.Invalid("Supply missing event details only in Create mode."); }
            // The calendar page describes a service response. Build a merge from the saved race index,
            // which may be ahead of the version the desktop has finished displaying.
            if (!create)
            {
                if (series is null) { throw new ControlException(ControlErrors.Blocked, "Open an event first."); }
                series = await workspace.ReadRaceIndexAsync(ct);
            }
            var preview = FisEventPreview.Prepare(selected, create ? null : series,
                args.Text("location") ?? "", args.Text("organizer") ?? "", args.Text("nation") ?? "");
            return new(target, async token =>
            {
                await fis.ValidateAsync(selected, token);
                return new CheckedEvent(preview);
            });
        }
        if (command.Name == "fis.courses")
        {
            var filter = FisCourseFilter.For(race!.Values, series!.Values);
            return new(target, async token =>
            {
                var courses = await fis.CoursesAsync(filter, token);
                return new LookupRows<CourseChoice>(courses.Select(x => new CourseChoice(filter, x)).ToArray(),
                    filter, x => x.Course);
            });
        }
        var year = args.Number("season")!.Value;
        var codex = args.Text("codex")!;
        if (codex.Length != 4 || !codex.All(char.IsAsciiDigit))
        { throw CommandArguments.Invalid("Enter a four-digit FIS codex."); }
        var old = race?.Values;
        if (old is not null && (old.RaceType != RaceType.Fis ||
            old.FisCode is { } code && code.PadLeft(4, '0') != codex ||
            old.Calendar is { } existing && existing.Season != year))
        { throw CommandArguments.Invalid("The selected race has a different type, season or codex."); }
        var date = DateOnly.FromDateTime(workspace.Environment.Clock.GetUtcNow().UtcDateTime);
        return new(target, async token =>
        {
            var data = await fis.RaceAsync(year, codex, date, token);
            var draft = old ?? new CompetitionValues("", "", data.Competition.Date, Discipline.Other, RaceType.Fis, 2, 0);
            if (old?.Calendar?.RaceId is { } saved && saved != data.Competition.Id)
            { throw new DomainValidationException("The saved race has a different FIS race ID."); }
            var values = FisEventPreparation.Competition(data, draft, old is null, year, codex,
                old?.Calendar?.Location ?? series!.Values.Location, old?.Calendar?.Nation ?? series!.Values.Nation,
                old?.Calendar?.TechnicalDelegate);
            return new LookupRows<RaceChoice>([new(series!.Revision, values, data.Competition.IsCancelled, data.Note)]);
        });
    }

    private async Task<PreparedChange> PrepareFisAsync(Guid instance, ControlCommand command, CommandArguments args, CancellationToken ct)
    {
        var coordinator = changes() ?? throw ReadQuery.Conflict();
        var generation = workspace.Session.Generation;
        var series = await workspace.ReadRaceIndexAsync(ct);
        var race = args.Text("competition") is { } selector ? ReadQuery.Resolve(series, selector) : null;
        var operation = args.Id("operation")!.Value;
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision, race?.Id,
            Evidence: command.Name == "fis.apply" ? ReadQuery.Digest(operation) : null);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, series.Id, race?.Id);
        if (command.Name == "fis.apply")
        {
            var preview = coordinator.LookupResult<CheckedEvent>(args).Preview;
            if (preview.ExistingRevision != series.Revision) { throw ReadQuery.Conflict(); }
            var merge = new PreparedChange(target, command.Risk, "Merge FIS calendar",
                $"{series.Values.Name} → {preview.Event.Name} · {preview.Event.Location} · {preview.Races.Count} races",
                ReadQuery.Digest(new { basis, preview }), new(EditorKind.Import),
                (context, token) => workspace.ApplyCalendarAsync(preview.Event, preview.Races, series.Revision, context, token));
            return LiveDestinationGuard.ReviewEdit(workspace, merge, reads, live, LiveDestination.CalendarChanges(series, preview.Races));
        }
        CompetitionValues values;
        if (command.Name == "fis.course")
        {
            var choice = coordinator.LookupItem<CourseChoice>(args, race!.Id);
            if (choice.Filter != FisCourseFilter.For(race.Values, series.Values)) { throw ReadQuery.Conflict(); }
            values = FisCourseFilter.Apply(race.Values, choice.Course);
        }
        else
        {
            var choice = coordinator.LookupItem<RaceChoice>(args, race?.Id);
            if (choice.Revision != series.Revision) { throw ReadQuery.Conflict(); }
            values = choice.Values;
        }
        var change = new PreparedChange(target, command.Risk, "Save FIS competition", values.ShortLabel,
            ReadQuery.Digest(new { basis, operation, values }), new(EditorKind.Competition, race?.Id, race?.Id),
            (context, token) => workspace.SaveCompetitionAsync(race?.Id, values, series.Revision, context, token));
        return race is not null && LiveDestination.Changes(race.Values, values)
            ? LiveDestinationGuard.ReviewEdit(workspace, change, reads, live,
                new Dictionary<Guid, CompetitionValues> { [race.Id] = values }) : change;
    }
}
