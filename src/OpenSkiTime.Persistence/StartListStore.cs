using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession
{
    public async Task<StartListDesk> ReadStartListsAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            return await ReadStartListsAsync(db, competitionId, ct);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("The saved start lists could not be read.", ex); }
    }

    private async Task<StartListDesk> ReadStartListsAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().SingleAsync(ct);
        var runIds = await db.Runs.Where(x => x.CompetitionId == competitionId).Select(x => x.Id).ToArrayAsync(ct);
        var lists = await db.StartLists.AsNoTracking().Where(x => runIds.Contains(x.RunId)).ToListAsync(ct);
        var listIds = lists.Select(x => x.Id).ToArray();
        var capturedIds = new HashSet<Guid>();
        foreach (var id in listIds) { if (await HasTimingInputAsync(db, id, ct, queueMovesLock: false)) { capturedIds.Add(id); } }
        var revisions = new List<StartListRevision>();
        foreach (var list in lists)
        { revisions.Add((await ReadListAsync(db, list, ct)) with { HasCapture = capturedIds.Contains(list.Id) }); }
        var latest = revisions.GroupBy(x => (x.Plan.Gender, x.Plan.RunNumber))
            .ToDictionary(x => x.Key, x => x.MaxBy(y => y.Revision)!);
        foreach (var list in revisions.OrderBy(x => x.Plan.RunNumber).ToArray())
        {
            if (list.Plan.RunNumber == 1 || !latest.TryGetValue((list.Plan.Gender, list.Plan.RunNumber - 1), out var source)
                || !LateSourceChanged(list, source)) { continue; }
            var stale = list with { SourceNeedsRebuild = true };
            revisions[revisions.IndexOf(list)] = stale;
            if (latest[(list.Plan.Gender, list.Plan.RunNumber)].Id == list.Id) { latest[(list.Plan.Gender, list.Plan.RunNumber)] = stale; }
        }
        return new(series.Revision, revisions.OrderBy(x => x.Plan.RunNumber).ThenBy(x => x.Revision).ToArray());
    }

    public async Task<StartListDesk> SaveStartListAsync(SaveStartList request, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = request.Plan;
        await WriteDeskAsync(RaceChange.StartList, context, async (db, _) =>
        {
            db.About(plan.CompetitionId, plan.RunNumber);
            if (string.IsNullOrWhiteSpace(request.Operator) || string.IsNullOrWhiteSpace(request.Reason))
            { throw new DomainValidationException("Enter the operator and reason for this start-list revision."); }
            await ValidateStartPlanAsync(db, plan, ct, savingRevision: true);
            // The order recalculated from the committed results of the run before must match this list (a flexible list ordered
            // without results does not depend on them).
            await ValidateTimingSourceAsync(db, plan, request.ExpectedTimingVersion, ct, savingRevision: true);
            // Only the current revision counts: an earlier one is superseded, with any training times set aside on it.
            var current = await db.StartLists.AsNoTracking().Where(x => db.Runs.Any(r => r.Id == x.RunId
                && r.CompetitionId == plan.CompetitionId && r.Number == plan.RunNumber)).ToArrayAsync(ct);
            var locked = false;
            foreach (var row in current.GroupBy(x => x.RunId).Select(x => x.MaxBy(y => y.Revision)!))
            { locked |= await HasTimingInputAsync(db, row.Id, ct, queueMovesLock: false); }
            if (locked)
            { throw new DomainValidationException("Timing capture has begun for this run. Its start list can no longer be redrawn."); }
            var field = RunField(plan.Gender);
            var run = await db.Runs.SingleOrDefaultAsync(x => x.CompetitionId == plan.CompetitionId
                && x.Gender == field && x.Number == plan.RunNumber, ct);
            var previousPlan = current.Where(x => x.RunId == run?.Id).MaxBy(x => x.Revision);
            var previousChanges = previousPlan is null ? null : StoredJson.Read<StartListPlan>(previousPlan.PlanJson, "start-list plan").Changes;
            static string LateHistory(IReadOnlyList<StartListChange>? changes) =>
                JsonSerializer.Serialize((changes ?? []).Where(x => x.Kind == StartListChangeKind.AddLateEntry));
            if (LateHistory(previousChanges) != LateHistory(plan.Changes))
            { throw new DomainValidationException("Use Add competitor to record a late entry. Recorded late entries must be preserved."); }
            // The moves of the whole history are checked together. A move identical to one of the revision this one replaces is
            // kept (a legacy move saved before the Jury decision was recorded stays valid only this way). They must keep their
            // relative order: a rebuilt Run 2 list replays moves in order and may drop some, but reordering any two (a legacy
            // move across a documented one included) changes the start order without a decision. Every other move is new,
            // needs its Jury reference, operator, reason and time, and comes after all kept moves.
            var previousMoves = (previousChanges ?? []).Where(x => x.Kind == StartListChangeKind.Move)
                .Select(x => JsonSerializer.Serialize(x)).ToList();
            var keptFrom = 0;
            var addedMove = false;
            var skipped = new List<string>();
            // Later runs keep their reason-only moves and are not checked here.
            foreach (var move in (plan.RunNumber <= 2 ? plan.Changes ?? [] : []).Where(x => x.Kind == StartListChangeKind.Move))
            {
                var text = JsonSerializer.Serialize(move);
                var found = previousMoves.IndexOf(text, keptFrom);
                // Not found after the kept position: a recorded move that was skipped over (kept moves jumped past it) and comes
                // back was reordered. Any other move is new, also when an identical decision was recorded and kept earlier (the
                // same decision may be repeated). A legacy move without Jury metadata fails here, so it cannot be reordered.
                if (found < 0 && skipped.Contains(text))
                { throw new DomainValidationException("Recorded start-order moves must keep their order; a new move is added after them."); }
                if (found < 0) { FisStartOrder.RequireJuryDecision(move, plan.RunNumber); addedMove = true; }
                else if (addedMove)
                { throw new DomainValidationException("Recorded start-order moves must keep their order; a new move is added after them."); }
                else { skipped.AddRange(previousMoves.Skip(keptFrom).Take(found - keptFrom)); keptFrom = found + 1; }
            }
            if (run is null)
            {
                run = new RunRow { Id = _environment.NewId(), CompetitionId = plan.CompetitionId, Gender = field, Number = plan.RunNumber };
                db.Runs.Add(run);
            }
            var revision = (await db.StartLists.Where(x => x.RunId == run.Id).MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1;
            var list = new StartListRow { Id = _environment.NewId(), RunId = run.Id, Revision = revision,
                CreatedAt = request.At, Operator = request.Operator.Trim(), Reason = request.Reason.Trim(),
                PlanJson = JsonSerializer.Serialize(plan with { Entries = [] }), SourceTimingVersion = request.ExpectedTimingVersion };
            db.StartLists.Add(list);
            foreach (var entry in plan.Entries)
            {
                db.StartListEntries.Add(new StartListEntryRow { ListId = list.Id, Position = entry.Position,
                    Bib = entry.Bib, CompetitorId = entry.Entrant.CompetitorId, EntryJson = JsonSerializer.Serialize(entry) });
            }
            return true;
        }, request.ExpectedRevision, ct);
        return await ReadStartListsAsync(plan.CompetitionId, ct);
    }

    public async Task<StartListDesk> MarkRunStartedAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await WriteDeskAsync(RaceChange.RunStart, context, async (db, _) =>
        {
            if (string.IsNullOrWhiteSpace(context.Operator)) { throw new DomainValidationException("Enter the operator before marking the run started."); }
            var row = await db.StartLists.SingleOrDefaultAsync(x => x.Id == listId, ct)
                ?? throw new DomainValidationException("The start list no longer exists.");
            if (row.StartedAt is not null
                || await db.StartLists.AnyAsync(x => x.RunId == row.RunId && x.Revision > row.Revision, ct))
            { throw new DomainValidationException("Only the current start list can be marked started, once."); }
            var list = await ReadListAsync(db, row, ct);
            await ValidateStartPlanAsync(db, list.Plan, ct);
            await ValidateTimingSourceAsync(db, list.Plan, row.SourceTimingVersion, ct);
            db.About(list.Plan.CompetitionId, list.Plan.RunNumber);
            row.StartedAt = context.At;
            row.StartedBy = context.Operator.Trim();
            return list.Plan.CompetitionId;
        }, expectedRevision, ct);
        return await ReadStartListsAsync(result.Value, ct);
    }

    private static async Task<StartListRevision> ReadListAsync(SeriesDbContext db, StartListRow row, CancellationToken ct)
    {
        var plan = StoredJson.Read<StartListPlan>(row.PlanJson, "start-list plan");
        var entries = await db.StartListEntries.AsNoTracking().Where(x => x.ListId == row.Id).OrderBy(x => x.Position).ToArrayAsync(ct);
        return new(row.Id, row.Revision, row.CreatedAt, row.ApprovedAt, row.Operator, row.Reason,
            plan with { Entries = entries.Select(x => StoredJson.Read<StartListEntry>(x.EntryJson, "start-list entry")).ToArray() })
            { StartedAt = row.StartedAt, StartedBy = row.StartedBy, SourceTimingVersion = row.SourceTimingVersion };
    }

    // The run before was timed here, so its results are the input of the next start list; a view that was only opened
    // leaves external (pasted) results in charge. Reads and decides on the caller's transaction, atomically with the write.
    // Without a decoder factory the results cannot be recalculated, so only the audit version of the run before is compared.
    private async Task ValidateTimingSourceAsync(SeriesDbContext db, StartListPlan plan, string? savedVersion, CancellationToken ct, bool savingRevision = false)
    {
        if (plan.SourceListId is not { } id || ResultsIndependent(plan)) { return; }
        var data = await ReadTimingAsync(db, id, ct);
        if (!TimingReplay.HasSourceTiming(data, inputDecoders)) { return; }
        if (inputDecoders is null)
        {
            if (!TimingReplay.InputVersionMatches(savedVersion, TimingReplay.InputVersion(data)))
            { throw new DomainValidationException($"Run {data.List.Plan.RunNumber} timing changed. Recreate the next start list before starting this run."); }
            return;
        }
        var snapshot = TimingReplay.Restore(data, inputDecoders, _activeCaptureIds.ToHashSet());
        var decision = LaterRunSource.Evaluate(plan, data.List, snapshot);
        if (decision.Blocks) { throw new DomainValidationException(decision.Message); }
        if (!savingRevision) { return; }
        // A saved list records the audit version its results were read at. Without it, or with the newest version next to
        // results that already lag behind it, a later audited time correction could not be told from an unexplained change
        // when the official results are assembled.
        var run = data.List.Plan.RunNumber;
        if (savedVersion is null)
        { throw new DomainValidationException($"Reload the Run {run} results before saving this start list."); }
        if (!TimingReplay.InputVersionPlausible(savedVersion, TimingReplay.InputVersion(data)))
        { throw new DomainValidationException($"The Run {run} results version is not valid. Reload the results before saving this start list."); }
        // The results must be those of the version they claim: the current ones, or what the run's audit replayed up to that
        // version gives. An arbitrary older version cannot vouch for other results.
        var atVersion = TimingReplay.InputVersionMatches(savedVersion, TimingReplay.InputVersion(data)) ? snapshot
            : TimingReplay.Restore(TimingReplay.AtVersion(data, savedVersion)!, inputDecoders, _activeCaptureIds.ToHashSet());
        if (!atVersion.Complete || !plan.SourceResults.SequenceEqual(atVersion.ToRunFinishes()))
        { throw new DomainValidationException($"The saved Run {run} results do not match the committed timing at the recorded version. Reload the results before saving this start list."); }
    }


    private static bool ResultsIndependent(StartListPlan plan) => plan.Setup is not null && plan.SourceResults.Count == 0;

    // A run's field is stored in the Gender column; "Other" is the list for all genders.
    internal static Gender RunField(Gender? gender) => gender ?? Gender.Other;

    private static bool LateSourceChanged(StartListRevision list, StartListRevision source)
    {
        if (source.SourceNeedsRebuild || list.Plan.SourceListId != source.Id) { return true; }
        var late = (source.Plan.Changes ?? []).Where(x => x.LateEntry is not null)
            .Select(x => x.LateEntry!.Entrant.CompetitorId);
        var known = ResultsIndependent(list.Plan)
            ? list.Plan.Entries.Select(x => x.Entrant.CompetitorId).ToHashSet()
            : list.Plan.SourceResults.Select(x => x.CompetitorId).ToHashSet();
        return late.Any(x => !known.Contains(x));
    }

    private static async Task<bool> HasStaleLateSourceAsync(SeriesDbContext db, StartListRevision list, CancellationToken ct)
    {
        while (list.Plan.SourceListId is not null)
        {
            var plan = list.Plan;
            var field = RunField(plan.Gender);
            var row = await db.StartLists.Where(x => db.Runs.Any(r => r.Id == x.RunId && r.CompetitionId == plan.CompetitionId
                && r.Gender == field && r.Number == plan.RunNumber - 1)).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            if (row is null) { return true; }
            var source = await ReadListAsync(db, row, ct);
            if (LateSourceChanged(list, source)) { return true; }
            list = source;
        }
        return false;
    }

    private static async Task ValidateStartPlanAsync(SeriesDbContext db, StartListPlan plan, CancellationToken ct, bool savingRevision = false)
    {
        var competition = await db.Competitions.SingleOrDefaultAsync(x => x.Id == plan.CompetitionId, ct)
            ?? throw new DomainValidationException("Select an existing competition.");
        if (!Values(competition).HasSameStartOrderRules(plan.Competition)) { throw new DomainValidationException("Competition rules changed. Prepare a new start list."); }
        var flexible = plan.Setup is not null;
        if (flexible && competition.RaceType == RaceType.Fis)
        { throw new DomainValidationException("A FIS competition uses the FIS draw. Use a Club race for a flexible start order."); }
        if (!flexible && plan.Gender is null) { throw new DomainValidationException("The FIS draw needs Men or Women."); }
        var field = RunField(plan.Gender);
        // A later revision of a run would invalidate the bibs and order behind the run after it.
        if (savingRevision && await db.Runs.AnyAsync(x => x.CompetitionId == plan.CompetitionId && x.Gender == field && x.Number > plan.RunNumber, ct))
        {
            var current = await db.StartLists.Where(x => db.Runs.Any(r => r.Id == x.RunId && r.CompetitionId == plan.CompetitionId
                && r.Gender == field && r.Number == plan.RunNumber)).OrderByDescending(x => x.Revision).FirstAsync(ct);
            if (plan.RunNumber == 1 || !await HasStaleLateSourceAsync(db, await ReadListAsync(db, current, ct), ct))
            { throw new DomainValidationException($"Run {plan.RunNumber + 1} already references this list. Run {plan.RunNumber} can no longer be redrawn."); }
        }
        StartListPlan expected;
        if (plan.RunNumber == 1)
        {
            var otherRuns = await db.Runs.Where(x => x.CompetitionId == plan.CompetitionId && x.Gender != field && x.Number == 1).ToArrayAsync(ct);
            if (otherRuns.Length > 0 && (field == Gender.Other || otherRuns.Any(x => x.Gender == Gender.Other)))
            { throw new DomainValidationException("A start list for all genders cannot be combined with separate Men and Women lists in one competition."); }
            foreach (var otherRun in otherRuns.Select(x => x.Id))
            {
                var lists = await db.StartLists.Where(x => x.RunId == otherRun).OrderByDescending(x => x.Revision).ToArrayAsync(ct);
                var reservedLists = new[] { lists.FirstOrDefault(), lists.FirstOrDefault(x => x.ApprovedAt is not null) }
                    .OfType<StartListRow>().Select(x => x.Id).Distinct().ToArray();
                var reserved = await db.StartListEntries.Where(x => reservedLists.Contains(x.ListId)).Select(x => x.Bib).ToArrayAsync(ct);
                if (plan.Entries.Any(x => reserved.Contains(x.Bib)))
                { throw new DomainValidationException("These bibs are already used by the other field in this competition. Choose a different first bib in Draw settings."); }
            }
            expected = plan.Setup is { } setup
                ? FlexStartOrder.FirstRun(plan.CompetitionId, plan.Competition, plan.Gender, FisStartOrder.BaseEntrants(plan).ToArray(),
                    plan.PointsList, plan.Options, setup)
                : FisStartOrder.FirstRun(plan.CompetitionId, plan.Competition, plan.Gender!.Value,
                    FisStartOrder.BaseEntrants(plan).ToArray(), plan.PointsList, plan.Options, plan.Seed);
        }
        else
        {
            var source = await db.StartLists.SingleOrDefaultAsync(x => x.Id == plan.SourceListId, ct)
                ?? throw new DomainValidationException("The source start list is missing.");
            var previous = await ReadListAsync(db, source, ct);
            if (await HasStaleLateSourceAsync(db, previous, ct))
            { throw new DomainValidationException("Recreate the affected start lists in run order before using this list."); }
            if (previous.StartedAt is null && !await db.Runs.AnyAsync(x => x.CompetitionId == plan.CompetitionId && x.Gender == field
                && x.Number == plan.RunNumber, ct))
            { throw new DomainValidationException($"Mark Run {plan.RunNumber - 1} started before preparing Run {plan.RunNumber}."); }
            if (previous.Plan.CompetitionId != plan.CompetitionId || previous.Plan.Gender != plan.Gender || previous.Plan.RunNumber != plan.RunNumber - 1)
            { throw new DomainValidationException("The source list belongs to a different competition, gender or run."); }
            if (await db.StartLists.AnyAsync(x => x.RunId == source.RunId && x.Revision > source.Revision, ct))
            { throw new DomainValidationException($"A newer Run {plan.RunNumber - 1} revision exists. Use that revision first."); }
            expected = plan.Setup is { } setup
                ? FlexStartOrder.LaterRun(previous, plan.SourceResults, setup)
                : FisStartOrder.SecondRun(previous, plan.SourceResults, plan.Options.ReverseCount);
        }
        // Recorded order and bib changes are replayed on top of the recalculated draw or later-run order.
        expected = FisStartOrder.WithChanges(expected, plan.Changes);
        if (JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(plan))
        { throw new DomainValidationException("Start-list order does not match the recorded draw rules and inputs."); }
        var enteredIds = await db.Participations.Where(x => x.CompetitionId == plan.CompetitionId && x.Participates)
            .Select(x => x.CompetitorId).ToArrayAsync(ct);
        var athletes = await db.Competitors.Where(x => enteredIds.Contains(x.Id)).ToArrayAsync(ct);
        if (!flexible)
        {
            if (athletes.Any(x => x.Gender is null or Gender.Other))
            { throw new DomainValidationException("Assign Men or Women to every entered competitor before drawing."); }
            if (athletes.Any(x => x.Gender != plan.Gender))
            { throw new DomainValidationException("The FIS profile draws the whole competition. Use separate competitions for Men and Women."); }
        }
        else if (plan.Gender is { } only) { athletes = athletes.Where(x => x.Gender == only).ToArray(); }
        var scoped = athletes.ToDictionary(x => x.Id);
        // The entries are those of Run 1, the first list of the chain this list continues.
        var referenceEntries = plan.Entries;
        var link = plan.SourceListId;
        while (link is { } sourceId)
        {
            var source = await db.StartLists.SingleAsync(x => x.Id == sourceId, ct);
            var linked = await ReadListAsync(db, source, ct);
            referenceEntries = linked.Plan.Entries;
            link = linked.Plan.SourceListId;
        }
        if (scoped.Count != referenceEntries.Count || referenceEntries.Any(x => !scoped.TryGetValue(x.Entrant.CompetitorId, out var a)
            || Values(a) != x.Entrant.Athlete))
        { throw new DomainValidationException("Entries or competitor details changed. Prepare the start list again."); }
    }
}
