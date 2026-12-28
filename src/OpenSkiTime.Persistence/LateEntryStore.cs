using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : ILateEntryStore
{
    public Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(AddLateCompetitor request, LateEntryTimingState? timing,
        CommandContext context, CancellationToken ct = default)
        => WriteDeskAsync(RaceChange.LateEntry, context, async (db, series) =>
        {
            var row = await db.StartLists.SingleOrDefaultAsync(x => x.Id == request.ListId, ct)
                ?? throw new DomainValidationException("Select a saved Run 1 start list.");
            var run = await db.Runs.SingleAsync(x => x.Id == row.RunId, ct);
            if (run.Number != 1 || await db.StartLists.AnyAsync(x => x.RunId == run.Id && x.Revision > row.Revision, ct))
            { throw new DomainValidationException("Select the current Run 1 start list."); }
            db.About(run.CompetitionId, run.Number);
            if (row.ApprovedAt is not null || await db.ApprovedResults.AnyAsync(x => x.FirstListId == row.Id, ct))
            { throw new DomainValidationException("This list has approved results. Refer the proposed correction to the Jury."); }

            var list = await ReadListAsync(db, row, ct);
            var plan = list.Plan;
            var approvedDrafts = await (from approval in db.Set<ApprovedTimingReportRow>()
                join draft in db.Set<TimingReportRow>()
                    on new { approval.CompetitionId, Revision = approval.DraftRevision } equals new { draft.CompetitionId, draft.Revision }
                where approval.CompetitionId == run.CompetitionId
                select draft).ToArrayAsync(ct);
            if (approvedDrafts.Any(x => Report(x).Values.Header.Gender == (plan.Gender == Gender.Male ? "M" : "W")))
            { throw new DomainValidationException("This field has an approved timing report. Refer the proposed correction to the Jury."); }

            var competition = await db.Competitions.SingleAsync(x => x.Id == run.CompetitionId, ct);
            var competitionValues = Values(competition);
            if (!competitionValues.HasSameStartOrderRules(plan.Competition))
            { throw new DomainValidationException("Competition rules changed. Review the start list before adding a competitor."); }

            var laterLists = await db.StartLists.Where(x => db.Runs.Any(r => r.Id == x.RunId
                && r.CompetitionId == run.CompetitionId && r.Gender == run.Gender && r.Number > 1)).ToArrayAsync(ct);
            foreach (var later in laterLists.GroupBy(x => x.RunId).Select(x => x.MaxBy(y => y.Revision)!))
            {
                if (later.StartedAt is not null || await HasTimingInputAsync(db, later.Id, ct))
                { throw new DomainValidationException("A later run has started. Refer the proposed correction to the Jury for review."); }
            }
            if (laterLists.Length > 0 && string.IsNullOrWhiteSpace(request.JuryReference))
            { throw new DomainValidationException("A later start list must be recreated. Record the Jury reference for this change."); }

            var candidates = await db.Competitors.Where(x => x.SeriesId == series.Id).ToArrayAsync(ct);
            var athlete = request.Athlete.Validated(series.EndDate.Year);
            var competitor = candidates.SingleOrDefault(x => x.Id == request.CompetitorId);
            if (request.CompetitorId is not null && (competitor is null || Values(competitor) != athlete))
            { throw new DomainValidationException("The selected athlete's details differ. Re-select the saved competitor or resolve the identity in Competitors."); }
            if (competitor is null && candidates.Any(x =>
                (athlete.FederationCode is { } code && string.Equals(x.FederationCode, code, StringComparison.OrdinalIgnoreCase))
                || (string.Equals(x.Surname, athlete.Surname, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.FirstName, athlete.FirstName, StringComparison.OrdinalIgnoreCase)
                    && (x.BirthYear is null || athlete.BirthYear is null || x.BirthYear == athlete.BirthYear))))
            { throw new DomainValidationException("An existing competitor matches this code or name. Select that competitor or resolve the conflict in Competitors."); }
            if (athlete.Gender is not { } gender)
            { throw new DomainValidationException("Select the competitor's gender."); }
            var calendarGender = competitionValues.Calendar?.Gender;
            if (!CompetitionGenderRule.Allows(calendarGender, gender))
            {
                throw new DomainValidationException(CompetitionGenderRule.Violation(
                    $"{athlete.Surname} {athlete.FirstName}".Trim(), gender, competition.ShortLabel,
                    CompetitionGenderRule.Required(calendarGender)!.Value) + " Nothing was saved.");
            }
            var competitorId = competitor?.Id ?? _environment.NewId();

            var otherLists = await db.StartLists.Where(x => db.Runs.Any(r => r.Id == x.RunId
                && r.CompetitionId == run.CompetitionId && r.Gender != run.Gender && r.Number == 1)).ToArrayAsync(ct);
            var reservedLists = otherLists.GroupBy(x => x.RunId).SelectMany(g =>
                new[] { g.MaxBy(x => x.Revision), g.Where(x => x.ApprovedAt is not null).MaxBy(x => x.Revision) })
                .OfType<StartListRow>().Select(x => x.Id).ToArray();
            if (await db.StartListEntries.AnyAsync(x => reservedLists.Contains(x.ListId)
                && (x.Bib == request.Bib || x.CompetitorId == competitorId), ct))
            { throw new DomainValidationException("This bib or competitor is already used by another field."); }

            var auditVersion = await db.TimingAudit.Where(x => x.ListId == row.Id).MaxAsync(x => (long?)x.Id, ct) ?? 0;
            var sessions = db.Captures.Where(x => x.ListId == row.Id);
            var sessionCount = await sessions.CountAsync(ct);
            var hasCapture = sessionCount > 0;
            var snapshot = timing?.Snapshot;
            if (timing is not null && (timing.Snapshot.ListId != row.Id || timing.Snapshot.AuditVersion != auditVersion
                || timing.SessionCount != sessionCount
                || (timing.StoppedPacketCount is { } count && count != await db.RawPackets
                    .LongCountAsync(x => sessions.Any(s => s.Id == x.SessionId), ct))))
            { throw new DomainValidationException("Timing changed. Review the waiting queue and try again."); }
            if (snapshot is null && (hasCapture || auditVersion != 0))
            {
                snapshot = TimingReplay.Restore(await ReadTimingAsync(db, row.Id, ct), inputDecoders
                    ?? throw new SeriesFileException("Timing replay is unavailable."));
            }
            var started = snapshot is null ? [] : snapshot.Results.Where(x => HasStartEvidence(x, snapshot.Audit)).ToArray();
            if (started.Any(x => x.Entry.Position >= request.Position))
            { throw new DomainValidationException("Choose a position after competitors who already have timing or an in-run result."); }

            var saved = await FisPointsStore.ReadAsync(db, ct);
            var incomingPoints = request.Points?.Validated();
            var incomingList = request.PointsList?.Validated();
            if ((incomingPoints is null) != (incomingList is null)
                || (incomingPoints is not null && incomingPoints.ListCode != incomingList!.Code))
            { throw new DomainValidationException("The selected FIS points and edition do not match."); }
            var existingList = saved.Lists.FirstOrDefault(x => string.Equals(x.Code, incomingList?.Code, StringComparison.OrdinalIgnoreCase));
            if (existingList is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(existingList),
                JsonSerializer.SerializeToElement(incomingList)))
            { throw new DomainValidationException("The loaded FIS edition conflicts with the edition saved in this series."); }
            var priorPoints = saved.Points.GetValueOrDefault(competitorId);
            var points = incomingPoints ?? priorPoints;
            var listInfo = incomingList ?? saved.Lists.FirstOrDefault(x => string.Equals(x.Code, points?.ListCode, StringComparison.OrdinalIgnoreCase));
            if (listInfo is null || (plan.Competition.RaceType == RaceType.Fis && listInfo.Code == CompetitorFisPoints.GeneralListCode))
            { points = null; listInfo = null; }
            var disciplinePoints = points?.For(CompetitorFisPoints.DisciplineCode(plan.Competition.Discipline));
            var otherEditionPoints = plan.Competition.RaceType == RaceType.Fis && !plan.PointsList.IsSameEdition(listInfo?.ToSource())
                ? disciplinePoints : null;
            var entrant = new DrawEntrant(competitorId, athlete, otherEditionPoints is null ? disciplinePoints : null, request.Category.Trim());
            var change = new StartListChange(StartListChangeKind.AddLateEntry, request.Reason, ToPosition: request.Position,
                LateEntry: new(entrant, request.Bib, request.Operator.Trim(), request.At, listInfo?.ToSource(),
                    request.MissingPointsAcknowledged, request.JuryReference?.Trim(), otherEditionPoints));
            var updated = FisStartOrder.Apply(plan, change);
            if (snapshot is not null)
            {
                var queue = TimingEngine.CurrentDecision(new(DecisionKind.StartOrder), snapshot.Audit);
                var proposed = TimingEngine.OperatedStartOrder(updated, queue.StartOrder);
                var startedBibs = started.Select(x => x.Bib).ToHashSet();
                if (proposed.SkipWhile(x => x != request.Bib).Any(startedBibs.Contains))
                { throw new DomainValidationException("The operated start queue puts this position ahead of a competitor who already has timing or an in-run result. Choose a later position."); }
            }

            if (competitor is null)
            {
                competitor = new CompetitorRow { Id = competitorId, SeriesId = series.Id };
                Assign(competitor, athlete);
                db.Competitors.Add(competitor);
            }
            var participation = await db.Participations.SingleOrDefaultAsync(x =>
                x.CompetitionId == run.CompetitionId && x.CompetitorId == competitorId, ct);
            if (participation is null)
            {
                participation = new ParticipationRow { SeriesId = series.Id, CompetitionId = run.CompetitionId, CompetitorId = competitorId };
                db.Participations.Add(participation);
            }
            participation.Participates = true;

            // Move the affected primary keys out of the way before placing them at their new positions.
            var offset = updated.Entries.Count;
            var shifted = db.StartListEntries.Where(x => x.ListId == row.Id && x.Position >= request.Position);
            await shifted.ExecuteUpdateAsync(x => x.SetProperty(e => e.Position, e => e.Position + offset), ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE StartListEntries
                SET Position = Position - {offset - 1}, EntryJson = json_set(EntryJson, '$.Position', Position - {offset - 1})
                WHERE ListId = {row.Id.ToString().ToUpperInvariant()} AND Position >= {request.Position + offset}
                """, ct);
            var added = updated.Entries[request.Position - 1];
            db.StartListEntries.Add(new StartListEntryRow { ListId = row.Id, Position = added.Position,
                Bib = added.Bib, CompetitorId = competitorId, EntryJson = JsonSerializer.Serialize(added) });
            row.PlanJson = JsonSerializer.Serialize(updated with { Entries = [] });
            if (incomingPoints is not null)
            {
                // The points table references the competitor. Both saves still belong to the same transaction.
                await db.SaveChangesAsync(ct);
                await FisPointsStore.WriteAsync(db, priorPoints is null ? [(competitorId, incomingPoints)] : [],
                    existingList is null ? [incomingList!] : [], ct);
            }
            return list with { Plan = updated, HasCapture = hasCapture };
        }, request.ExpectedRevision, ct);

    private static bool HasStartEvidence(TimingResult result, IReadOnlyList<TimingAudit> audit)
        => result.Status is TimingStatus.OnCourse or TimingStatus.Finished or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.Review
            || result.StartKey is not null || result.FinishKey is not null
            || result.Splits.Any(x => x.ObservationKey is not null)
            || (result.Status is TimingStatus.DNS or TimingStatus.NPS
                && TimingEngine.CurrentDecision(new(DecisionKind.Time, CompetitorId: result.CompetitorId), audit).Hundredths is not null);
}
