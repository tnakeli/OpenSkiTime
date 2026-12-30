using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>Classify on the application side. A caller never supplies a risk, approval or operator.</summary>
public sealed partial class ControlDispatcher(SeriesWorkspace workspace, ReadDispatcher reads,
    Func<ChangeRequests?> changes, Func<EventFileOperation, CancellationToken, Task>? changeFile = null,
    Func<ControlView, CommandTarget, CancellationToken, Task>? navigate = null, IWeatherService? weather = null,
    IFisEventService? fis = null, IRegistrationLookup? registrations = null, Func<FisPointsList?>? loadedList = null,
    CaptureService? capture = null, Func<TimingControl, CancellationToken, Task>? timingControl = null,
    ControlSubmissions? submissions = null, ControlLive? live = null) : IControlDispatcher
{
    public string? SeriesName => reads.SeriesName;

    public Task<ControlReply> ExecuteAsync(ControlHello client, ControlRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Command is null || CommandCatalogue.Find(request.Command) is not { } command)
        { throw CommandArguments.Invalid("Unknown command. Check the command catalogue."); }
        if (command.Risk == RiskClass.Read) { return reads.ExecuteAsync(client, request, ct); }
        return reads.RespondAsync(request, () => ChangeAsync(client, request, command, ct));
    }

    private Task<ControlReply> ChangeAsync(ControlHello client, ControlRequest request, ControlCommand command, CancellationToken ct)
    {
        if (command.Risk == RiskClass.ApplicationOnly)
        { throw new ControlException(ControlErrors.Blocked, "Only the operator can do this in OpenSkiTime."); }
        if (changes() is not { } coordinator)
        { throw new ControlException(ControlErrors.Blocked, "Change access is off. The operator can allow changes in Settings."); }
        if (command.Name == "report.stop")
        { return coordinator.SubmitLocalAsync(client, request, _ => Task.FromResult(coordinator.PrepareDeviceStop(client, command, request)), ct); }
        if (command.Name == "report.configure")
        {
            return coordinator.SubmitLocalAsync(client, request,
                _ => Task.FromResult(reads.Reports.Configure(client, workspace, command, request, coordinator)), ct);
        }
        if (command.Name == "devices.configure")
        {
            return coordinator.SubmitLocalAsync(client, request,
                _ => Task.FromResult(reads.Devices.Configure(client, workspace, command, request, reads.Files, reads.CaptureNeedsStorage())), ct);
        }
        if (command.Name == "timing.retry-storage")
        { return coordinator.SubmitLocalAsync(client, request, _ => Task.FromResult(PrepareStorageRetry(client, command, request)), ct); }
        if (command.Name is "timing.late-entry" or "timing.set-aside")
        { return coordinator.SubmitAsync(client, request, token => PrepareTimedListAsync(client, command, request, token), ct); }
        if (CommandCatalogue.IsTimingCorrection(command.Name))
        { return coordinator.SubmitAsync(client, request, token => PrepareCorrectionAsync(client, command, request, token), ct); }
        if (command.Name.StartsWith("timing.", StringComparison.Ordinal))
        { return coordinator.SubmitTimingAsync(client, request, token => PrepareTimingAsync(client, command, request, token), ct); }
        if (ChangeRequests.IsLookup(command.Name))
        { return coordinator.StartLookupAsync(client, request, token => PrepareLookupAsync(client, command, request, coordinator, token), ct); }
        if (command.Name == "app.navigate")
        { return coordinator.SubmitLocalAsync(client, request, token => PrepareNavigationAsync(client, command, request, token), ct); }
        if (command.Name is "pdf.preview" or "pdf.eet" or "pdf.eet-draft" or "pdf.forerunners")
        { return coordinator.SubmitLocalAsync(client, request, token => PrepareAsync(client, command, request, token), ct); }
        if (command.Name is "pdf.generate" or "pdf.regenerate")
        { return coordinator.SubmitPdfAsync(client, request, token => PrepareAsync(client, command, request, token), reads.Files, ct); }
        if (command.Area == "live" && command.Name is not ("live.publish" or "live.withdraw"))
        { return coordinator.SubmitLocalAsync(client, request, token => PrepareAsync(client, command, request, token), ct); }
        if (command.Name is "results.export" or "results.replace" or "report.export" or "report.replace" or "categories.export" or "categories.replace")
        { return coordinator.SubmitLocalAsync(client, request, token => PrepareAsync(client, command, request, token), ct); }
        if (command.Name is "backups.configure" or "categories.store")
        { return coordinator.SubmitLocalAsync(client, request, token => PreparePreferenceAsync(client, command, request, token), ct); }
        if (command.Name is "points.store" or "points.replace")
        { return coordinator.SubmitLocalAsync(client, request, _ =>
            {
                var args = new CommandArguments(command, request.Arguments);
                if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
                if (reads.CaptureNeedsStorage()) { throw new ControlException(ControlErrors.Blocked, "Timing is waiting for storage."); }
                return Task.FromResult(reads.Points.PrepareStore(client.Instance, workspace, coordinator, command, args));
            }, ct);
        }
        if (command.Name == "categories.load")
        { return coordinator.SubmitAsync(client, request, token => PreparePreferenceAsync(client, command, request, token), ct); }
        if (command.Name is "series.create" or "series.open" or "series.upgrade" or "series.close" or "series.backup" or "fis.create")
        { return coordinator.SubmitLocalAsync(client, request, token => PrepareFileAsync(client, command, request, token), ct); }
        return coordinator.SubmitAsync(client, request, token => PrepareAsync(client, command, request, token), ct);
    }

    private void CheckClientLeave()
    {
        if (workspace.CanSwitchFileFromClient) { return; }
        if (capture is null) { throw new ControlException(ControlErrors.Blocked, "Timing cannot be stopped in this window."); }
        capture.CheckClientLeave();
    }

    private async Task<PreparedChange> PrepareNavigationAsync(ControlHello client, ControlCommand command, ControlRequest request, CancellationToken ct)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        if (navigate is null) { throw new ControlException(ControlErrors.Blocked, "Navigation is unavailable."); }
        CheckClientLeave();
        var generation = workspace.Session.Generation;
        var current = workspace.Session.Series;
        var basis = new ReadBasis(client.Instance, generation, current?.Id, current?.Revision);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var view = Enum.Parse<ControlView>(args.Text("view")!);
        if (current is null && view is not (ControlView.Series or ControlView.Settings or ControlView.TimingDevices or ControlView.TimingReportSettings))
        { throw new ControlException(ControlErrors.Blocked, "Open an event first."); }
        Guid? race = null;
        var draw = view is ControlView.StartLists or ControlView.RunInput;
        var run = args.Number("run");
        if (draw && (args.Text("competition") is null || run is null) || !draw && run is not null)
        { throw CommandArguments.Invalid("Give both race and run for StartLists or RunInput. Omit run for other views."); }
        if (args.Text("competition") is { } name)
        {
            if (!draw && view is not (ControlView.Results or ControlView.TimingReport or ControlView.PdfFactory))
            { throw CommandArguments.Invalid("This view does not select a race."); }
            var saved = await workspace.ReadRaceIndexAsync(ct);
            if (saved.Revision != current!.Revision || saved.Id != current.Id) { throw ReadQuery.Conflict(); }
            var selected = ReadQuery.Resolve(saved, name);
            if (view == ControlView.Results && selected.Values.RaceType != RaceType.Fis)
            { throw CommandArguments.Invalid("Results requires a FIS competition."); }
            if (run is { } number && (number > selected.Values.RunCount || view == ControlView.RunInput && number == 1 ||
                !DrawPlanning.IsRunAvailable(await workspace.ReadStartListsAsync(selected.Id, ct), number)))
            { throw CommandArguments.Invalid("Choose an available run. RunInput requires a later run."); }
            race = selected.Id;
        }
        var target = new CommandTarget(generation, current?.Id ?? Guid.Empty, race, run);
        return new(target, command.Risk, "Show view", view.ToString(), ReadQuery.Digest(new { basis, view, race, run }),
            new(EditorKind.Dialog), (_, token) => navigate(view, target, token));
    }

    private async Task<PreparedChange> PrepareAsync(ControlHello client, ControlCommand command, ControlRequest request, CancellationToken ct)
    {
        if (reads.CaptureNeedsStorage())
        { throw new ControlException(ControlErrors.Blocked, "Timing is waiting for storage. Check app.status."); }
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        if (command.Area == "pdf" || command.Name is "live.publish" or "live.withdraw")
        {
            var pdf = await reads.PreparePdfAsync(client.Instance, command, args, ct);
            return command.Name == "live.publish" || command.Name == "pdf.rename" && pdf.Risk == RiskClass.Approval
                ? reads.ReviewDocument(pdf, live) : pdf;
        }
        if (command.Area is "live" or "announcements")
        { return await reads.PrepareLiveAsync(client.Instance, command, args, live, ct); }
        if (command.Name is "import.apply" or "import.add")
        { return await ImportTable.PrepareAsync(client.Instance, command, args, workspace, reads.Files, ct); }
        if (command.Area == "raceinfo" || command.Name == "weather.apply")
        { return await PrepareRaceInformationAsync(client.Instance, command, args, ct); }
        if (command.Name == "copy.apply")
        { return await RaceCopies.PrepareAsync(client.Instance, command, args, workspace, reads, live, ct); }
        if (command.Name == "skialp.import")
        { return await reads.TestImport.PrepareAsync(client.Instance, command, args, workspace, reads.Files, ct); }
        if (command.Name is "fis.apply" or "fis.save" or "fis.course")
        { return await PrepareFisAsync(client.Instance, command, args, ct); }
        if (command.Name == "fissi.apply")
        { return await PrepareRegistrationsAsync(client.Instance, command, args, ct); }
        if (command.Name is "points.add" or "points.apply")
        { return await reads.Points.PrepareAsync(client.Instance, workspace, command, args, ct); }
        if (command.Area == "startlists")
        { return await reads.PrepareListChangeAsync(client.Instance, command, args, ct); }
        if (command.Area == "report")
        { return await reads.PrepareReportAsync(client.Instance, command, args, submissions, ct); }
        if (command.Area == "results")
        { return await reads.PrepareResultsAsync(client.Instance, command, args, loadedList?.Invoke(), submissions, ct); }
        var generation = workspace.Session.Generation;
        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var race = args.Text("competition") is { } name ? ReadQuery.Resolve(series, name) : null;
        var id = command.Area == "competitors" ? reads.CompetitorId(args, "id") : args.Id("id");
        var competition = command.Area == "competitions" ? race?.Id : null;
        var evidence = command.Area == "competitors" && id is { } athlete ? ReadQuery.Digest(athlete) : null;
        var basis = new ReadBasis(client.Instance, generation, series.Id, series.Revision, competition, Evidence: evidence);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, series.Id, race?.Id);
        var fingerprint = ReadQuery.Digest(new { basis, command.Name, request.Arguments });
        PreparedChange Plan(OpenEdit edit, string title, string preview, Func<CommandContext, CancellationToken, Task> save) =>
            new(target, command.Risk, title, preview, fingerprint, edit, save);

        switch (command.Name)
        {
            case "series.edit":
            {
                if (args.Id("series") != series.Id) { throw ReadQuery.Conflict(); }
                var values = SeriesFields(args, series.Values);
                return Plan(new(EditorKind.Series), "Edit event", values.Name,
                    (context, token) => workspace.SaveSeriesAsync(values, series.Revision, context, token));
            }
            case "competitions.save":
            {
                var values = RaceFields(args, series.Values, race?.Values);
                var shareCourse = args.Flag("share_course") == true;
                var shareTd = args.Flag("share_td") == true;
                var affected = shareCourse || shareTd ? null : race?.Id;
                var change = Plan(new(EditorKind.Competition, affected, affected), "Save competition", values.ShortLabel,
                    (context, token) => workspace.SaveCompetitionAsync(race?.Id, values, series.Revision, shareCourse, shareTd, context, token));
                return race is not null && LiveDestination.Changes(race.Values, values)
                    ? LiveDestinationGuard.ReviewEdit(workspace, change, reads, live,
                        new Dictionary<Guid, CompetitionValues> { [race.Id] = values }) : change;
            }
            case "competitions.remove":
            {
                var remove = race ?? throw ReadQuery.Conflict();
                if (await workspace.ReadRaceInformationAsync(remove.Id, ct) is not null)
                { throw CommandArguments.Invalid("This competition has saved race information and cannot be removed."); }
                var entries = view.Desk.Participations.Count(x => x.CompetitionId == remove.Id && x.Participates);
                var change = Plan(new(EditorKind.Competition, remove.Id, remove.Id), "Remove competition",
                    $"{series.Values.Name} · {remove.Values.ShortLabel} · {remove.Values.Name} · {entries} entries",
                    (context, token) => workspace.RemoveCompetitionAsync(remove.Id, series.Revision, context, token));
                return LiveDestinationGuard.Protect(workspace, change, remove.Id);
            }
            case "competitors.save":
            case "competitors.remove":
            {
                var old = id is null ? null : view.Desk.Competitors.FirstOrDefault(x => x.Id == id) ?? throw ReadQuery.Conflict();
                var edit = new OpenEdit(EditorKind.Competitor, id ?? request.Id, race?.Id);
                if (command.Name == "competitors.remove")
                {
                    if (old is null) { throw ReadQuery.Conflict(); }
                    var entries = view.Desk.Participations.Count(x => x.CompetitorId == old.Id && x.Participates);
                    return Plan(edit, "Remove competitor",
                        $"{series.Values.Name} · {old.Values.Surname} {old.Values.FirstName} · {old.Values.FederationCode} · {old.Values.Club} · {entries} entries · {old.Id}",
                        (context, token) => workspace.ApplyDeskBatchAsync(new(series.Id, series.Revision, [], [old.Id]), context, token));
                }
                var entered = args.Flag("entered");
                if ((race is null) != (entered is null)) { throw CommandArguments.Invalid("Give both competition and entered."); }
                var values = CompetitorFields(args, old?.Values, series.Values.EndDate.Year, view.Desk);
                var row = new DeskBatchRow(id, values, race is null ? [] : [new(race.Id, entered, false, null)]);
                return Plan(edit, "Save competitor", values.Surname,
                    (context, token) => workspace.ApplyDeskBatchAsync(new(series.Id, series.Revision, [row], []), context, token));
            }
            case "categories.export":
            case "categories.replace":
            {
                var rules = view.Desk.Categories.Select(x => x.Values).ToArray();
                var bytes = CategoryRuleFile.Write(rules, series.Values.EndDate.Year);
                FilePreview file;
                try { file = await reads.Files.PreviewAsync(args.Text("path")!, ControlFileKind.CategoryRules, source: false, ct); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new ControlException(ControlErrors.Blocked, "Check access to the selected category rules file and try again."); }
                if (file.Exists != (command.Name == "categories.replace"))
                { throw new ControlException(ControlErrors.Blocked, file.Exists ? "Review the existing file with categories.replace." : "Use categories.export for a new file."); }
                return new(target, command.Risk, file.Exists ? "Replace category rules file" : "Export category rules",
                    $"{series.Values.Name} · {rules.Length} category rules · {file.Path}", ReadQuery.Digest(new { fingerprint, file }),
                    new(EditorKind.Categories), async (_, token) =>
                    {
                        if (workspace.Session.Generation != generation) { throw new SeriesConflictException(); }
                        await reads.Files.WriteAsync(file, bytes, token);
                    });
            }
            case "categories.save":
            case "categories.remove":
            case "categories.defaults":
            {
                var old = id is null ? null : view.Desk.Categories.FirstOrDefault(x => x.Id == id) ?? throw ReadQuery.Conflict();
                var edit = new OpenEdit(EditorKind.Categories, id);
                if (command.Name == "categories.remove")
                {
                    if (old is null) { throw ReadQuery.Conflict(); }
                    return Plan(edit, "Remove category", $"{series.Values.Name} · {old.Values.Label} · {old.Values.BirthYearMin}–{old.Values.BirthYearMax}",
                        (context, token) => workspace.RemoveCategoryRuleAsync(old.Id, series.Revision, context, token));
                }
                if (command.Name == "categories.defaults")
                {
                    var season = FisSeason.FromSeries(series.Values.Season, series.Values.StartDate);
                    var rules = DefaultCategories.ForSeason(season);
                    return Plan(edit, "Replace all categories",
                        $"{series.Values.Name} · {view.Desk.Categories.Count} saved categories → {rules.Count} defaults for {season}",
                        (context, token) => workspace.ReplaceCategoryRulesAsync(rules, series.Revision, context, token));
                }
                var previous = old?.Values;
                var values = new CategoryRuleValues(args.Text("label") ?? previous?.Label ?? "",
                    args.Number("min_year") ?? previous?.BirthYearMin ?? throw Missing("min_year"),
                    args.Number("max_year") ?? previous?.BirthYearMax ?? throw Missing("max_year"),
                    args.Text("gender") switch { "Any" => null, null => previous?.Gender, var g => Enum.Parse<Gender>(g) },
                    args.Number("order") ?? previous?.DisplayOrder ?? view.Desk.Categories.Count).Validated(series.Values.EndDate.Year);
                return Plan(edit, "Save category", values.Label,
                    (context, token) => workspace.SaveCategoryRuleAsync(id, values, series.Revision, context, token));
            }
            default: throw CommandArguments.Invalid("Unsupported change.");
        }
    }

    private static ControlException Missing(string field) => CommandArguments.Invalid($"Give {field} when adding a new item.");

    private static SeriesValues SeriesFields(CommandArguments args, SeriesValues? old) => new SeriesValues(
        args.Text("name") ?? old?.Name ?? "", args.Text("location") ?? old?.Location ?? "",
        args.Text("organizer") ?? old?.Organizer ?? "", args.Date("start_date") ?? old?.StartDate ?? throw Missing("start_date"),
        args.Date("end_date") ?? old?.EndDate ?? throw Missing("end_date"), args.Text("nation") ?? old?.Nation ?? "",
        args.Text("season") ?? old?.Season ?? "").Validated();

    private CompetitorValues CompetitorFields(CommandArguments args, CompetitorValues? old, int year, CompetitorDeskDetails desk)
    {
        var clear = args.Text("clear");
        if (clear is not null && (old is null || (clear == "year" ? args.Number(clear) is not null : args.Text(clear) is not null)))
        { throw CommandArguments.Invalid("Clear a saved field without also giving it a value."); }
        string? Value(string name, string? saved) => clear == name ? null : args.Text(name) ?? saved;
        var club = Value("club", old?.Club);
        if (args.Text("club_name") is { } literal)
        {
            if (args.Text("club") is not null || clear == "club" || !literal.TrimStart().StartsWith("Club ", StringComparison.OrdinalIgnoreCase)
                || ProtectedReplies.LooksGenerated(literal))
            { throw CommandArguments.Invalid("Give one club name or alias."); }
            club = literal;
        }
        else if (args.Text("club") is { } supplied && ProtectedReplies.IsReference(supplied) &&
            (reads.Aliases is not null || ProtectedReplies.LooksGenerated(supplied)))
        {
            club = reads.Aliases?.FindClub(supplied) ?? throw ProtectedReplies.InvalidReference();
            if (!desk.Competitors.Any(person => person.Values.Club == club)) { throw ReadQuery.Conflict(); }
        }
        if (reads.Aliases is not null && (ProtectedReplies.IsReference(args.Text("surname")) ||
            ProtectedReplies.IsReference(args.Text("first_name"))))
        { throw ProtectedReplies.InvalidReference(); }
        return new CompetitorValues(args.Text("surname") ?? old?.Surname ?? "", Value("first_name", old?.FirstName) ?? "",
            clear == "year" ? null : args.Number("year") ?? old?.BirthYear, Value("code", old?.FederationCode),
            Value("nation", old?.Nation), club, clear == "gender" ? null :
                args.Text("gender") is { } gender ? Enum.Parse<Gender>(gender) : old?.Gender).Validated(year);
    }

    private static CompetitionValues RaceFields(CommandArguments args, SeriesValues series, CompetitionValues? old)
    {
        var date = args.Date("date") ?? old?.Date ?? throw Missing("date");
        var calendar = old?.Calendar;
        var td = calendar?.TechnicalDelegate;
        if (args.Text("td_surname") is not null || args.Text("td_first_name") is not null ||
            args.Text("td_number") is not null || args.Text("td_nation") is not null)
        {
            td = new(args.Text("td_surname") ?? td?.LastName ?? "", args.Text("td_first_name") ?? td?.FirstName ?? "",
                args.Text("td_nation") ?? td?.Nation ?? "", args.Text("td_number") ?? td?.Number ?? "", td?.OriginalName ?? "");
        }
        if (td is not null || args.Number("season") is not null || args.Text("location") is not null ||
            args.Text("nation") is not null || args.Text("category") is not null || args.Text("field") is not null)
        {
            calendar = new(args.Number("season") ?? calendar?.Season ?? FisSeason.FromSeries(series.Season, date),
                args.Text("location") ?? calendar?.Location ?? series.Location, args.Text("nation") ?? calendar?.Nation ?? series.Nation,
                args.Text("category") ?? calendar?.Category ?? "", args.Text("field") ?? calendar?.Gender ?? "",
                td, calendar?.Source ?? "", calendar?.RaceId);
        }
        return new CompetitionValues(args.Text("name") ?? old?.Name ?? "", args.Text("label") ?? old?.ShortLabel ?? "", date,
            args.Text("discipline") is { } discipline ? Enum.Parse<Discipline>(discipline) : old?.Discipline ?? throw Missing("discipline"),
            args.Text("type") is { } type ? Enum.Parse<RaceType>(type) : old?.RaceType ?? throw Missing("type"),
            args.Number("runs") ?? old?.RunCount ?? throw Missing("runs"), old?.IntermediateCount ?? 0,
            args.Text("codex") ?? old?.FisCode, args.Text("course") ?? old?.CourseName,
            args.Number("start_altitude") ?? old?.StartAltitudeMeters, args.Number("finish_altitude") ?? old?.FinishAltitudeMeters,
            args.Number("drop") ?? old?.VerticalDropMeters, args.Text("homologation") ?? old?.HomologationNumber,
            calendar, args.Number("length") ?? old?.CourseLengthMeters).Validated();
    }
}
