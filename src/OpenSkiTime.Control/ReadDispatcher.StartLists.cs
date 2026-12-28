using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private sealed record BlockOptions(string[] Classes, FirstRunKind First = FirstRunKind.DrawAll, int Group = 15,
        PointsDirection Direction = PointsDirection.LowerIsBetter, bool IgnoreZero = false,
        LaterRunKind Later = LaterRunKind.ReverseStartOrder, int? Reverse = 30,
        NonFinishers NonFinishers = NonFinishers.StartLast, int? FirstBib = null)
    {
        public StartBlock ToBlock()
        {
            if (Classes is not { Length: > 0 } || Classes.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 100 || c.Any(char.IsControl))
                || Group is < 1 or > 1000 || Reverse is < 1 || FirstBib is < 1 or > 99999)
            { throw CommandArguments.Invalid("Check block classes, group, reversal and first bib."); }
            return new(string.Join(" + ", Classes), Classes, new(First, Group, Direction, IgnoreZero),
                new(Later, Reverse, NonFinishers), "", FirstBib);
        }

        public static BlockOptions From(StartBlock block) => new([.. block.Classes], block.FirstRun.Kind,
            block.FirstRun.FirstGroupSize, block.FirstRun.Direction, block.FirstRun.ZeroIsNoPoints,
            block.LaterRun.Kind, block.LaterRun.ReverseCount, block.LaterRun.NonFinishers, block.FirstBib);
    }

    private static readonly JsonSerializerOptions s_blockSettings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 5, RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static StartBlock[]? ReadBlocks(string? text)
    {
        if (text is null) { return null; }
        try
        {
            var blocks = JsonSerializer.Deserialize<BlockOptions[]>(text, s_blockSettings);
            if (blocks is { Length: > 0 } && blocks.All(x => x is not null)) { return blocks.Select(x => x.ToBlock()).ToArray(); }
        }
        catch (JsonException) { /* Do not echo raw JSON from the request. */ }
        throw CommandArguments.Invalid("Give a non-empty JSON array of Club blocks. Check classes and option names.");
    }

    private sealed record DrawReview(ReadBasis Basis, CompetitorDeskDetails Desk, StartListPreparation Proposal, FilePreview? Results)
    {
        public string Command => Proposal.RedrawBlock is not null ? "startlists.block"
            : Proposal.Current is not null && (Proposal.Checked.RunNumber == 1 || Proposal.LostMoves.Count > 0)
                ? "startlists.redraw" : "startlists.prepare";
    }

    private async Task<(FilePreview File, string Text)> ReadRunResultsAsync(string path, CancellationToken ct)
    {
        try
        {
            var file = await Files.PreviewAsync(path, ControlFileKind.TabSeparated, true, ct);
            var bytes = await Files.ReadAsync(file, ControlFiles.TableByteLimit, ct);
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            return (file, new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset));
        }
        catch (DecoderFallbackException) { throw CommandArguments.Invalid("Save the run results as UTF-8."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Cannot read the local results table."); }
    }

    private static string? SkippedBibs(CommandArguments args) => args.Text("skip") is not { } text ? null
        : text.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : text;

    private async Task<DrawReview> ReviewDrawAsync(Guid instance, CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var run = args.Number("run")!.Value;
        var reading = await workspace.ReadRaceViewAsync(id, run == 1 ? RaceParts.None : RaceParts.Timing, decoders, ct);
        var race = reading.Race;
        if (ReadQuery.Resolve(race.Series, name).Id != id || workspace.Session.Generation != generation) { throw ReadQuery.Conflict(); }
        (FilePreview File, string Text)? results = args.Text("results_path") is { } path ? await ReadRunResultsAsync(path, ct) : null;
        var options = new StartListOptions(run, args.Text("field") is { } field ? Enum.Parse<Gender>(field) : null,
            args.Number("first_group"), args.Number("first_bib"), SkippedBibs(args), args.Number("reverse"),
            ReadBlocks(args.Text("blocks")), args.Number("block"), results?.Text);
        var proposal = StartListPreparation.Prepare(reading, decoders, options);
        var evidence = ReadQuery.Digest(new
        {
            options, file = results?.File, proposal.Checked, proposal.LostMoves, proposal.TimingVersion,
            source = proposal.Source?.Id, previous = proposal.Current?.Id, reading.ActiveList
        });
        var basis = new ReadBasis(instance, generation, race.Series.Id, race.Series.Revision, id, proposal.Current?.Id,
            proposal.Current?.Revision, run == 1 ? null : reading.RunSelection, evidence);
        return new(basis, race.Desk, proposal, results?.File);
    }

    private async Task<ControlReply> PreviewStartListAsync(ReadQuery query, CancellationToken ct)
    {
        DrawReview review;
        try { review = await ReviewDrawAsync(query.Basis.Instance, query.Args, ct); }
        catch (DomainValidationException ex) { throw new ControlException(ControlErrors.Blocked, ex.Message); }
        var proposal = review.Proposal;
        var plan = proposal.Checked;
        query.Basis = review.Basis;
        var context = new
        {
            review.Command, plan.CompetitionId, plan.RunNumber, plan.Gender, plan.Options, plan.PointsList.Code,
            blocks = plan.Setup?.Blocks.Select(BlockOptions.From), proposal.RedrawBlock, proposal.LostMoves,
            replaces = proposal.Current?.Id, source = proposal.Source?.Id, usesTiming = proposal.TimingVersion is not null
        };
        // No prospective order, positions, bibs, draw groups or seeds are visible for a randomized draw.
        if (plan.RunNumber == 1)
        {
            return query.Page(plan.Entries.Select(x => x.Entrant).OrderBy(x => x.Points is null).ThenBy(x => x.Points)
                .ThenBy(x => x.Athlete.FederationCode, StringComparer.Ordinal).ThenBy(x => x.CompetitorId), context);
        }
        return query.Page(plan.Entries, context);
    }

    internal async Task<PreparedChange> PrepareListChangeAsync(Guid instance, ControlCommand command, CommandArguments args,
        CancellationToken ct)
    {
        if (command.Name is "startlists.move" or "startlists.bibs") { return await EditListAsync(instance, command, args, ct); }
        var review = await ReviewDrawAsync(instance, args, ct);
        var fingerprint = ReadQuery.Digest(review.Basis);
        if (args.Text("basis") != fingerprint) { throw ReadQuery.Conflict(); }
        if (command.Name != review.Command)
        { throw new ControlException(ControlErrors.Blocked, $"Use {review.Command} for this preview."); }
        var proposal = review.Proposal;
        var plan = proposal.Checked;
        var title = command.Name switch
        {
            "startlists.block" => $"Redraw block {proposal.RedrawBlock}",
            "startlists.redraw" when plan.RunNumber == 1 => "Redraw start list",
            _ => "Prepare start list"
        };
        var summary = $"{plan.Competition.ShortLabel} · Run {plan.RunNumber} · {plan.Gender?.ToString() ?? "All"} · {plan.Entries.Count} starters" +
            (proposal.LostMoves.Count == 0 ? "" : $" · Drops {proposal.LostMoves.Count} moves: {string.Join(", ", proposal.LostMoves)}");
        return new(new(review.Basis.Generation, review.Desk.SeriesId, plan.CompetitionId, plan.RunNumber), command.Risk,
            title, summary, fingerprint, new(EditorKind.StartList, Competition: plan.CompetitionId), async (context, token) =>
            {
                if (review.Results is { } file)
                {
                    try { await Files.RecheckAsync(file, token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ControlException)
                    { throw new SeriesConflictException(); }
                }
                var save = proposal.Materialize(review.Desk, workspace.Environment, context.Operator);
                await workspace.SaveStartListAsync(save, context, token);
            });
    }

    private static ReadBasis ListBasis(Guid instance, long generation, RaceSnapshot race, StartListRevision list) =>
        new(instance, generation, race.Series.Id, race.Series.Revision, race.Competition.Id, list.Id, list.Revision,
            Evidence: ReadQuery.Digest(new { list.StartedAt, list.HasCapture, list.SourceNeedsRebuild, list.Plan.RunNumber }));

    private async Task<PreparedChange> EditListAsync(Guid instance, ControlCommand command, CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var race = await workspace.ReadRaceAsync(id, RaceParts.None, ct);
        var run = args.Number("run")!.Value;
        var list = race.CurrentLists.SingleOrDefault(x => x.Id == args.Id("list") && x.Plan.RunNumber == run) ?? throw ReadQuery.Conflict();
        var basis = ListBasis(instance, generation, race, list);
        if (args.Text("basis") != ReadQuery.Digest(basis) || ReadQuery.Resolve(race.Series, name).Id != id) { throw ReadQuery.Conflict(); }
        StartListPreparation.CheckUnlocked(race, run, list.Plan.Gender, list);
        var at = workspace.Environment.Clock.GetUtcNow();
        var user = workspace.Session.Operator;
        StartListChange change;
        string reason;
        if (command.Name == "startlists.move")
        {
            var entry = list.Plan.Entries.SingleOrDefault(x => x.Bib == args.Number("bib")) ??
                throw CommandArguments.Invalid("Choose a bib from this list.");
            var position = args.Number("position")!.Value;
            if (run > 2 && args.Text("jury") is not null) { throw CommandArguments.Invalid("Use a reason alone after Run 2."); }
            var jury = run <= 2 ? new JuryDecision(args.Text("jury") ?? throw CommandArguments.Invalid("Give a Jury reference."), user, at) : null;
            change = new(StartListChangeKind.Move, args.Text("reason")!, entry.Entrant.CompetitorId, position, Jury: jury);
            reason = $"Bib {entry.Bib} {entry.Entrant.Athlete.Surname} moved from position {entry.Position} to {position}: {change.Reason.Trim()}";
        }
        else
        {
            if (run != 1) { throw CommandArguments.Invalid("Assign bibs in Run 1."); }
            change = DrawPlanning.AssignBibs(args.Number("first_bib")!.Value, SkippedBibs(args) ?? "");
            reason = change.Reason;
        }
        var plan = change.Kind == StartListChangeKind.Move ? FisStartOrder.ApplyNewMove(list.Plan, change) : FisStartOrder.Apply(list.Plan, change);
        var save = new SaveStartList(plan, race.Series.Revision, user, reason.Length > 200 ? reason[..200] : reason, at, list.SourceTimingVersion);
        return new(new(generation, race.Series.Id, id, run), command.Risk, "Change start list", reason,
            ReadQuery.Digest(new { basis, change }), new(EditorKind.StartList, Competition: id),
            (context, token) => workspace.SaveStartListAsync(save, context, token));
    }
}
