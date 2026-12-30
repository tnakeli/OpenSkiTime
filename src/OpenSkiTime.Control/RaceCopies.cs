using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

internal static class RaceCopies
{
    private sealed record Source(SeriesCopySource Event, FilePreview? File);
    private sealed record Proposal(ReadBasis Basis, Source Source, string From, string To, CopyTarget Part,
        SavedRaceCopy Copy, Guid? ChangedDestination);

    private static async Task<Source> SourceAsync(CommandArguments args, SeriesWorkspace workspace, ReadDispatcher reads, CancellationToken ct,
        int? categoryYear = null)
    {
        if (args.Text("path") is not { } path) { return new(await workspace.ReadOpenCopySourceAsync(ct), null); }
        try
        {
            var files = reads.Files;
            if (categoryYear is { } year && string.Equals(Path.GetExtension(path), CategoryRuleFile.Extension, StringComparison.OrdinalIgnoreCase))
            {
                var rulesFile = await files.PreviewAsync(path, ControlFileKind.CategoryRules, source: true, ct);
                var bytes = await files.ReadAsync(rulesFile, CategoryRuleFile.MaxBytes, ct);
                var rules = CategoryRuleFile.Read(bytes, year);
                return new(new(rulesFile.Path, Path.GetFileName(rulesFile.Path), [], rules), rulesFile);
            }
            var file = await files.PreviewAsync(path, ControlFileKind.Series, source: true, ct);
            var other = await workspace.ReadCopySourceAsync(file.Path, ct);
            await files.RecheckAsync(file, ct);
            return new(other, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SeriesFileException)
        { throw new ControlException(ControlErrors.Blocked, "Cannot read this event. Check the source file and close other writers."); }
    }

    private static async Task<Proposal> PreviewAsync(Guid instance, CommandArguments args, SeriesWorkspace workspace,
        ReadDispatcher reads, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var part = Enum.Parse<CopyTarget>(args.Text("part")!);
        var name = args.Text("competition");
        var id = args.Id("source_id");
        var source = await SourceAsync(args, workspace, reads, ct, part == CopyTarget.CategoryRules ? series.Values.EndDate.Year : null);
        var from = source.Event.SeriesName;
        var to = series.Values.Name;
        Guid? destination = null;
        Guid? changedDestination = null;
        SavedRaceCopy copy;
        if (part == CopyTarget.CategoryRules)
        {
            if (source.File is null || name is not null || id is not null)
            { throw CommandArguments.Invalid("Give a category rules file or another event file and no races for CategoryRules."); }
            copy = SavedRaceCopy.Rules(source.Event.CategoryRules, view);
        }
        else
        {
            var selected = source.Event.Races.FirstOrDefault(x => x.Competition.Id == id)
                ?? throw CommandArguments.Invalid("Give a source race ID from copy.sources.");
            var target = ReadQuery.Resolve(series, name ?? throw CommandArguments.Invalid("Give a destination competition."));
            if (source.File is null && target.Id == id) { throw CommandArguments.Invalid("Choose a different source race."); }
            destination = target.Id;
            var race = await workspace.ReadRaceAsync(target.Id, RaceParts.None, ct);
            if (race.Series.Id != series.Id || race.Series.Revision != series.Revision) { throw ReadQuery.Conflict(); }
            from += " · " + selected.Competition.Values.ShortLabel;
            to += " · " + race.Competition.Values.ShortLabel;
            copy = part == CopyTarget.CourseAndDelegate
                ? SavedRaceCopy.Course(selected.Competition.Values, race)
                : SavedRaceCopy.Race(part, selected.Information, race);
            // Copying a delegate can create a calendar with the series season instead of the race date's season.
            if (copy.Competition is { } updated && LiveDestination.Changes(race.Competition.Values, updated))
            { changedDestination = target.Id; }
        }
        if (workspace.Session.Generation != generation) { throw ReadQuery.Conflict(); }
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision, destination,
            Evidence: ReadQuery.Digest(new { part, id, source.File, from, to, copy }));
        return new(basis, source, from, to, part, copy, changedDestination);
    }

    public static async Task<ControlReply> ReadAsync(ReadQuery query, SeriesWorkspace workspace, ReadDispatcher reads,
        CancellationToken ct)
    {
        if (query.Name == "copy.sources")
        {
            var source = await SourceAsync(query.Args, workspace, reads, ct);
            var races = source.Event.Races.Select(x => new
            {
                x.Competition.Id, x.Competition.Values.Name, x.Competition.Values.ShortLabel,
                x.Competition.Values.Date, x.Competition.Values.Discipline, x.Competition.Values.RunCount
            }).ToArray();
            var context = new { source.Event.SeriesName, categories = source.Event.CategoryRules.Count };
            query.Basis = query.Basis with { Evidence = ReadQuery.Digest(new { source.File, context, races }) };
            return query.Page(races, context);
        }
        var proposal = await PreviewAsync(query.Basis.Instance, query.Args, workspace, reads, ct);
        query.Basis = proposal.Basis;
        return query.Page(proposal.Copy.Differences, new { proposal.From, proposal.To, proposal.Part });
    }

    public static async Task<PreparedChange> PrepareAsync(Guid instance, ControlCommand command, CommandArguments args,
        SeriesWorkspace workspace, ReadDispatcher reads, ControlLive? live, CancellationToken ct)
    {
        var proposal = await PreviewAsync(instance, args, workspace, reads, ct);
        var basis = proposal.Basis;
        var hash = ReadQuery.Digest(basis);
        if (args.Text("basis") != hash) { throw ReadQuery.Conflict(); }
        var copy = proposal.Copy;
        if (copy.Differences.Count == 0) { throw CommandArguments.Invalid("The values are already the same."); }
        var id = basis.Competition;
        var revision = basis.SeriesRevision!.Value;
        var edit = proposal.Part switch
        {
            CopyTarget.CategoryRules => new OpenEdit(EditorKind.Categories),
            CopyTarget.CourseAndDelegate => new OpenEdit(EditorKind.Competition, id, id),
            _ => new OpenEdit(EditorKind.RaceInformation, Competition: id)
        };
        var file = proposal.Source.File;
        var preview = $"{proposal.From} → {proposal.To} · {copy.Differences.Count} fields" +
            (file is null ? "" : $" · {file.Path}");
        var change = new PreparedChange(new(basis.Generation, basis.Series!.Value, id), command.Risk, $"Copy {proposal.Part}", preview, hash,
            edit, async (context, token) =>
            {
                if (file is not null)
                {
                    try { await reads.Files.RecheckAsync(file, token); }
                    catch (Exception ex) when (ex is ControlException or IOException or UnauthorizedAccessException)
                    { throw new SeriesConflictException(); }
                }
                if (copy.Categories is { } categories)
                { await workspace.ReplaceCategoryRulesAsync(categories, revision, context, token); }
                else if (copy.Competition is { } competition)
                { await workspace.SaveCompetitionAsync(id, competition, revision, context, token); }
                else { await workspace.SavePreparedRaceInformationAsync(id!.Value, copy.Information!, revision, false, context, token); }
            });
        return proposal.ChangedDestination is { } race ? LiveDestinationGuard.ReviewEdit(workspace, change, reads, live,
            new Dictionary<Guid, CompetitionValues> { [race] = copy.Competition! }) : change;
    }
}
