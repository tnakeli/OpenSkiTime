using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ControlDispatcher
{
    private sealed record RegistrationPreview(FissiRegistrationPlan Plan, DeskBatch Batch) : LookupData
    {
        internal override ControlReply Page(ReadQuery query)
        {
            query.Basis = query.Basis with { SeriesRevision = Batch.ExpectedRevision };
            return query.Page(Plan.Rows.Select((row, i) => new
            {
                row.CompetitorId, row.IsNew, row.Values, row.Entries, row.ChangedFields, row.Warnings, row.ReviewNotes,
                Batch.Rows[i].FisPointsSpecified, Batch.Rows[i].FisPoints
            }), new { Batch.SeriesId, Batch.ExpectedRevision, Plan.Races, Plan.Warnings });
        }
    }

    private async Task<OnlineQuery> PrepareRegistrationLookupAsync(Guid instance, CommandArguments args, CancellationToken ct)
    {
        if (registrations is null || !workspace.IsOpen)
        { throw new ControlException(ControlErrors.Blocked, "Open an event with registration services available."); }
        var generation = workspace.Session.Generation;
        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        if (series.Competitions.Count == 0) { throw CommandArguments.Invalid("Add competitions before fetching registrations."); }
        var list = loadedList?.Invoke();
        return new(new(generation, series.Id), async token =>
        {
            var locks = await workspace.ReadStartListLocksAsync(series.Competitions, token);
            if (locks.Revisions.Any(x => x != series.Revision) || workspace.Session.Generation != generation)
            { throw new SeriesConflictException(); }
            var found = await registrations.ReadAsync(series.Competitions, locks.Competitions, token);
            // Keep the original snapshot throughout. A new list, edit or event switch invalidates the entire proposal.
            var current = await workspace.ReadRaceIndexAsync(token);
            if (current.Id != series.Id || current.Revision != series.Revision || workspace.Session.Generation != generation)
            { throw new SeriesConflictException(); }
            var plan = FissiRegistrationPlan.Build(series, view.Desk, found, locks.Competitions, locks.Competitors, list?.Athletes);
            return new RegistrationPreview(plan, plan.ToBatch(view.Desk, list));
        });
    }

    private async Task<PreparedChange> PrepareRegistrationsAsync(Guid instance, ControlCommand command, CommandArguments args,
        CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var preview = (changes() ?? throw ReadQuery.Conflict()).LookupResult<RegistrationPreview>(args);
        var series = await workspace.ReadRaceIndexAsync(ct);
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision, Evidence: ReadQuery.Digest(args.Id("operation")!.Value));
        if (args.Text("basis") != ReadQuery.Digest(basis) || preview.Batch.SeriesId != series.Id ||
            preview.Batch.ExpectedRevision != series.Revision) { throw ReadQuery.Conflict(); }
        var plan = preview.Plan;
        if (plan.Rows.Count == 0) { throw CommandArguments.Invalid("No registration changes to save."); }
        if (args.Flag("reviewed") != true)
        { throw new ControlException(ControlErrors.Blocked, "Review each race, match, warning and entry removal first."); }
        var warnings = plan.Warnings.Count + plan.Rows.Sum(x => x.Warnings.Count + x.ReviewNotes.Count);
        var summary = $"{series.Values.Name} · {plan.Rows.Count(x => x.IsNew)} new competitors · {plan.Rows.Count(x => !x.IsNew)} changed" +
            $" · {plan.Races.Sum(x => x.Added)} entries added · {plan.Races.Sum(x => x.Removed)} removed · {warnings} warnings or notes";
        return new(new(generation, series.Id), command.Risk, "Apply fissi.fi registrations", summary,
            ReadQuery.Digest(new { basis, preview.Batch }), new(EditorKind.Import),
            (context, token) => workspace.ApplyDeskBatchAsync(preview.Batch, context, token));
    }
}
