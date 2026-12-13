using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Persistence;

internal sealed class TimingReportRow
{
    public Guid CompetitionId { get; set; }
    public int Revision { get; set; }
    public string ValuesJson { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }
    public string Operator { get; set; } = "";
    public string Reason { get; set; } = "";
}
internal sealed class TimingReportImageRow
{
    public Guid Id { get; set; }
    public Guid CompetitionId { get; set; }
    public TimingReportImageRole Role { get; set; }
    public string FileName { get; set; } = "";
    public string MediaType { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
    public string RecognizedText { get; set; } = "";
    public string Engine { get; set; } = "";
    public DateTimeOffset ImportedAt { get; set; }
    public int RunNumber { get; set; }
    public string DeviceLabel { get; set; } = "";
}
internal sealed class ApprovedTimingReportRow
{
    public Guid Id { get; set; }
    public Guid CompetitionId { get; set; }
    public int Revision { get; set; }
    public int DraftRevision { get; set; }
    public string SourceFingerprint { get; set; } = "";
    public DateTimeOffset ApprovedAt { get; set; }
    public string ApprovedBy { get; set; } = "";
    public string XmlFileName { get; set; } = "";
    public byte[] Xml { get; set; } = [];
}
internal sealed class TimingReportSubmissionRow
{
    public long Id { get; set; }
    public Guid ApprovalId { get; set; }
    public Guid Uuid { get; set; }
    public string Status { get; set; } = "";
    public string Response { get; set; } = "";
    public DateTimeOffset At { get; set; }
}
internal sealed partial class SqliteSeriesFileSession : ITimingReportStore
{
    public async Task<IReadOnlyList<SavedTimingReport>> ReadTimingReportHistoryAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
        return (await db.Set<TimingReportRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId)
            .OrderBy(x => x.Revision).ToArrayAsync(ct)).Select(Report).ToArray();
    }
    public async Task<TimingReportSubmission?> ReadTimingReportSubmissionAsync(Guid approvalId, CancellationToken ct = default)
    {
        CheckOpen();
        await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
        var row = await db.Set<TimingReportSubmissionRow>().AsNoTracking().Where(x => x.ApprovalId == approvalId).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        return row is null ? null : new(row.ApprovalId, row.Uuid, row.Status, row.Response, row.At);
    }
    public async Task<long> SaveTimingReportSubmissionAsync(TimingReportSubmission submission, long expectedSeriesRevision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (submission.ApprovalId == Guid.Empty || submission.Uuid == Guid.Empty || string.IsNullOrWhiteSpace(submission.Status)
            || submission.Response.Length > 1_000_000 || submission.Status.Length > 20_000)
        { throw new DomainValidationException("The timing report submission status is invalid."); }
        var result = await WriteDeskAsync(async (db, series) =>
        {
            if (!await db.Set<ApprovedTimingReportRow>().AnyAsync(x => x.Id == submission.ApprovalId, ct))
            { throw new DomainValidationException("The approved timing report no longer exists."); }
            db.Add(new TimingReportSubmissionRow { ApprovalId = submission.ApprovalId, Uuid = submission.Uuid,
                Status = submission.Status, Response = submission.Response, At = submission.At }); return 0;
        }, expectedSeriesRevision, ct, allowCaptureOwner: true);
        return result.Revision;
    }
    public async Task<SavedTimingReport?> ReadTimingReportAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
        var row = await db.Set<TimingReportRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        return row is null ? null : Report(row);
    }
    public Task<long> SaveTimingReportAsync(TimingReportDraft draft, long expectedSeriesRevision, string operatorName,
        string reason, DateTimeOffset at, CancellationToken ct = default)
        => SaveTimingReportCoreAsync(draft, expectedSeriesRevision, operatorName, reason, at, ct);
    public Task<long> ApplyTimingReportImportAsync(TimingReportDraft draft, long expectedSeriesRevision, string operatorName,
        string reason, DateTimeOffset at, CancellationToken ct = default)
        => SaveTimingReportCoreAsync(draft, expectedSeriesRevision, operatorName, reason, at, ct);
    private async Task<long> SaveTimingReportCoreAsync(TimingReportDraft draft, long expectedSeriesRevision, string operatorName,
        string reason, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(operatorName) || string.IsNullOrWhiteSpace(reason))
        { throw new DomainValidationException("Name the operator and reason for the timing report change."); }
        // Capture one immutable representation before awaiting; callers cannot mutate array contents mid-commit.
        var json = JsonSerializer.Serialize(draft);
        if (json.Length > 2_000_000) { throw new DomainValidationException("Timing report data is too large."); }
        var saved = await WriteDeskAsync(async (db, series) =>
        {
            if (!await db.Competitions.AnyAsync(x => x.Id == draft.CompetitionId, ct)) { throw new DomainValidationException("Choose an existing competition."); }
            var revision = (await db.Set<TimingReportRow>().Where(x => x.CompetitionId == draft.CompetitionId).MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1;
            db.Add(new TimingReportRow { CompetitionId = draft.CompetitionId, Revision = revision, ValuesJson = json,
                SavedAt = at, Operator = operatorName.Trim(), Reason = reason.Trim() });
            return revision;
        }, expectedSeriesRevision, ct, allowCaptureOwner: true);
        return saved.Revision;
    }
    public async Task<IReadOnlyList<TimingReportImage>> ReadTimingReportImagesAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
        return (await db.Set<TimingReportImageRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId).ToArrayAsync(ct))
            .OrderBy(x => x.ImportedAt).ThenBy(x => x.Id).Select(x => new TimingReportImage(x.Id, x.CompetitionId, x.Role,
                x.FileName, x.MediaType, x.Bytes, x.RecognizedText, x.Engine, x.ImportedAt) { RunNumber = x.RunNumber, DeviceLabel = x.DeviceLabel }).ToArray();
    }
    public async Task<long> SaveTimingReportImagesAsync(IReadOnlyList<TimingReportImage> images, long expectedSeriesRevision,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count is < 1 or > 100 || images.Select(x => x.Id).Distinct().Count() != images.Count
            || images.Any(x => x.Id == Guid.Empty || x.Bytes.Length is 0 or > 25_000_000 || !Enum.IsDefined(x.Role)
                || x.RunNumber is < 1 or > 3 || string.IsNullOrWhiteSpace(x.FileName) || x.FileName != Path.GetFileName(x.FileName) || x.RecognizedText.Length > 2_000_000)
            || images.Sum(x => (long)x.Bytes.Length) > 100_000_000)
        { throw new DomainValidationException("Import 1–100 images, at most 25 MB each and 100 MB per batch."); }
        var rows = images.Select(x => new TimingReportImageRow { Id = x.Id, CompetitionId = x.CompetitionId, Role = x.Role,
            FileName = x.FileName, MediaType = x.MediaType, Bytes = x.Bytes.ToArray(), RecognizedText = x.RecognizedText,
            Engine = x.Engine, ImportedAt = x.ImportedAt, RunNumber = x.RunNumber, DeviceLabel = x.DeviceLabel }).ToArray();
        await _captureOwnership.WaitAsync(ct);
        try
        {
            var saved = await WriteDeskAsync(async (db, series) =>
            {
                var ids = rows.Select(x => x.CompetitionId).Distinct().ToArray();
                if (await db.Competitions.CountAsync(x => ids.Contains(x.Id), ct) != ids.Length) { throw new DomainValidationException("An image competition no longer exists."); }
                db.AddRange(rows); return rows.Length;
            }, expectedSeriesRevision, ct, allowCaptureOwner: true);
            return saved.Revision;
        }
        finally { _captureOwnership.Release(); }
    }

    private HashSet<Guid> ActiveReportSessions() => [.. _activeCaptureIds];

    public async Task<IReadOnlyList<ApprovedTimingReport>> ReadApprovedTimingReportsAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
        return (await db.Set<ApprovedTimingReportRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId)
            .OrderBy(x => x.Revision).ToArrayAsync(ct)).Select(Approval).ToArray();
    }
    private sealed record ReportTiming(TimingReportRow Row, TimingReportDraft Draft, int RunCount, List<TimingReplayData> Sources,
        List<(int Run, TimingReportCaptureIssue Issue, int Starters)> CaptureIssues);

    // The saved draft revision, the race metadata checks and the latest timing of every run of the draft's gender, read through
    // the caller's context and transaction so a write validates against the very snapshot it mutates.
    private async Task<ReportTiming> LoadReportTimingAsync(SeriesDbContext db, Guid competitionId, int draftRevision, bool confirming, CancellationToken ct)
    {
        var row = await db.Set<TimingReportRow>().Where(x => x.CompetitionId == competitionId)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct)
            ?? throw new DomainValidationException("Save the timing report before approving.");
        if (row.Revision != draftRevision)
        {
            var changed = new DomainValidationException("Timing report changed; review the latest draft.");
            throw confirming ? TimingReportApprovalFailure.Tag(changed, TimingReportApprovalFailureKind.StaleConfirmation) : changed;
        }
        var draft = Report(row).Values;
        var competition = await db.Competitions.SingleAsync(x => x.Id == competitionId, ct);
        var discipline = competition.Discipline switch { Discipline.Downhill => "DH", Discipline.SuperG => "SG", Discipline.GiantSlalom => "GS", Discipline.Slalom => "SL", _ => "" };
        if (draft.Header.Date != competition.Date || draft.Header.Discipline != discipline || draft.Header.Codex != competition.FisCode)
        { throw new DomainValidationException("Race metadata changed. Refresh the timing report header before approving."); }
        if (draft.Runs.Length != competition.RunCount || !draft.Runs.Select(x => x.Run).Order().SequenceEqual(Enumerable.Range(1, competition.RunCount)))
        { throw new DomainValidationException("Include every competition run before approving."); }
        var runIds = await db.Runs.Where(x => x.CompetitionId == competitionId).Select(x => x.Id).ToArrayAsync(ct);
        var lists = await db.StartLists.Where(x => runIds.Contains(x.RunId)).ToArrayAsync(ct);
        var latest = lists.GroupBy(x => x.RunId).Select(x => x.MaxBy(y => y.Revision)!).ToArray();
        var sources = new List<TimingReplayData>();
        var captureIssues = new List<(int Run, TimingReportCaptureIssue Issue, int Starters)>();
        foreach (var list in latest)
        {
            var data = await ReadTimingAsync(db, list.Id, ct);
            if ((data.List.Plan.Gender == Gender.Male ? "M" : "W") != draft.Header.Gender) { continue; }
            // A run without usable capture is reported together with the other blockers instead of hiding them.
            if (data.Sessions.Count == 0) { captureIssues.Add((data.List.Plan.RunNumber, TimingReportCaptureIssue.NotStarted, data.List.Plan.Entries.Count)); continue; }
            if (data.Sessions.Any(x => (!x.CleanStop || x.StoppedAt is null) && !_activeCaptureIds.Contains(x.Id)))
            { captureIssues.Add((data.List.Plan.RunNumber, TimingReportCaptureIssue.Interrupted, data.List.Plan.Entries.Count)); }
            else if (TimingReplay.UsesTraining(data))
            { throw new DomainValidationException("Simulation timing cannot be certified as an official timing report."); }
            sources.Add(data);
        }
        return new(row, draft, competition.RunCount, sources, captureIssues);
    }

    private (TimingReplayData Source, TimingSnapshot Snapshot)[] RestoreReportSnapshots(IEnumerable<TimingReplayData> sources, ITimingDecoderFactory decoders)
        => sources.Select(x => (Source: x, Snapshot: TimingReplay.Restore(x, decoders, ActiveReportSessions()))).ToArray();

    // The extra Unassigned impulses an operator may confirm for this draft revision, read from committed state; null when the
    // report is ready or something other than extra impulses blocks it (then approval lists the blockers as before).
    public async Task<TimingReportExtraImpulsePreparation?> PrepareExtraImpulseConfirmationAsync(Guid competitionId, int draftRevision,
        ITimingDecoderFactory decoders, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            var state = await LoadReportTimingAsync(db, competitionId, draftRevision, false, ct);
            if (state.CaptureIssues.Count > 0 || state.Sources.Count != state.RunCount) { return null; }
            var fingerprint = TimingReportProjection.Fingerprint(state.Sources);
            if (state.Draft.SourceFingerprint != fingerprint)
            { throw new DomainValidationException("Timing data changed since report review. Refresh A data and review again."); }
            var readiness = TimingReportReadiness.Evaluate(RestoreReportSnapshots(state.Sources, decoders).Select(x => (x.Source.List.Plan.RunNumber, x.Snapshot)));
            return readiness.CanConfirmExtraImpulses ? new(state.Row.Revision, fingerprint, readiness.ExtraImpulseTargets) : null;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("Timing data could not be read. Preserve this file and check storage.", ex); }
    }

    public async Task<ApprovedTimingReport> ApproveTimingReportAsync(ApproveTimingReportRequest request, ITimingDecoderFactory decoders, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decoders);
        if (string.IsNullOrWhiteSpace(request.ApprovedBy)) { throw new DomainValidationException("Name the approving operator."); }
        var confirmation = request.ExtraImpulses;
        if (confirmation is not null && (string.IsNullOrWhiteSpace(confirmation.Operator) || string.IsNullOrWhiteSpace(confirmation.Reason)))
        { throw new DomainValidationException("Name the operator and the reason for ignoring the extra impulses."); }
        await _captureOwnership.WaitAsync(ct);
        try
        {
        var saved = await WriteDeskAsync(async (db, series) =>
        {
            var state = await LoadReportTimingAsync(db, request.CompetitionId, request.DraftRevision, confirmation is not null, ct);
            var row = state.Row; var draft = state.Draft; var sources = state.Sources;
            var draftRevision = row.Revision;
            if (confirmation is not null && state.CaptureIssues.Count > 0
                && (sources.Count != state.RunCount || draft.SourceFingerprint != TimingReportProjection.Fingerprint(sources)))
            {
                // Capture changed after the confirmation was listed: the confirmation is void, not a new blocker.
                throw TimingReportApprovalFailure.Tag(new DomainValidationException("Timing data changed since report review. Refresh A data and review again."),
                    TimingReportApprovalFailureKind.StaleConfirmation);
            }
            if (state.CaptureIssues.Count > 0)
            {
                TimingReportReadiness.Evaluate(sources.Select(x => (x.List.Plan.RunNumber, TimingReplay.Restore(x, decoders, ActiveReportSessions()))), state.CaptureIssues).ThrowIfBlocked();
            }
            if (sources.Count != state.RunCount || draft.SourceFingerprint != TimingReportProjection.Fingerprint(sources))
            {
                var changed = new DomainValidationException("Timing data changed since report review. Refresh A data and review again.");
                throw confirmation is null ? changed : TimingReportApprovalFailure.Tag(changed, TimingReportApprovalFailureKind.StaleConfirmation);
            }
            // Readiness first, for every run: the operator learns what blocks the timing before any missing report field.
            var snapshots = RestoreReportSnapshots(sources, decoders);
            var readiness = TimingReportReadiness.Evaluate(snapshots.Select(x => (x.Source.List.Plan.RunNumber, x.Snapshot)));
            if (!readiness.IsReady)
            {
                // Only the confirmed extra Unassigned impulses can be resolved here; everything else stays blocked.
                if (confirmation is null || !readiness.CanConfirmExtraImpulses) { readiness.ThrowIfBlocked(); }
                // Missing report fields refuse the approval before anything is staged.
                TimingReportXml.Create(draft, request.SoftwareVersion);
                (draft, snapshots, draftRevision) = await ConfirmExtraImpulsesAsync(db, request, confirmation!, draft, sources, snapshots,
                    readiness.ExtraImpulseTargets, decoders, ct);
            }
            else if (confirmation is not null)
            {
                throw TimingReportApprovalFailure.Tag(new DomainValidationException("No extra impulses are waiting for confirmation any more. Review the report again."),
                    TimingReportApprovalFailureKind.StaleConfirmation);
            }
            var xml = TimingReportXml.Create(draft, request.SoftwareVersion);
            await VerifyReportEvidenceAsync(db, draft, snapshots, decoders, ct);
            // The latest revision is exactly this XML for the same timing: it is the revision to use again.
            var newest = await db.Set<ApprovedTimingReportRow>().AsNoTracking().Where(x => x.CompetitionId == request.CompetitionId)
                .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            if (newest is not null && newest.SourceFingerprint == draft.SourceFingerprint && newest.Xml.AsSpan().SequenceEqual(xml)) { return Approval(newest); }
            var approved = new ApprovedTimingReportRow { Id = Guid.NewGuid(), CompetitionId = request.CompetitionId,
                Revision = (await db.Set<ApprovedTimingReportRow>().Where(x => x.CompetitionId == request.CompetitionId).MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1,
                DraftRevision = draftRevision, SourceFingerprint = draft.SourceFingerprint, ApprovedAt = request.At,
                ApprovedBy = request.ApprovedBy.Trim(), XmlFileName = TimingReportXml.FileName(draft), Xml = xml };
            db.Add(approved); return Approval(approved);
        }, request.ExpectedSeriesRevision, ct, allowCaptureOwner: true);
        return saved.Value;
        }
        finally { _captureOwnership.Release(); }
    }

    // Inside the approval transaction: checks the confirmation against the committed state, stages one ignore batch (one BatchId,
    // the confirming operator and reason) per run, then re-reads the runs after the ignores and stages a new draft revision with the
    // refreshed source fingerprint. The caller verifies the evidence and stages the approval; any failure rolls everything back.
    private async Task<(TimingReportDraft Draft, (TimingReplayData Source, TimingSnapshot Snapshot)[] Snapshots, int DraftRevision)> ConfirmExtraImpulsesAsync(
        SeriesDbContext db, ApproveTimingReportRequest request, TimingReportExtraImpulseConfirmation confirmation, TimingReportDraft draft,
        List<TimingReplayData> sources, (TimingReplayData Source, TimingSnapshot Snapshot)[] snapshots,
        IReadOnlyList<TimingReportIgnoreTarget> current, ITimingDecoderFactory decoders, CancellationToken ct)
    {
        if (confirmation.SourceFingerprint != draft.SourceFingerprint || confirmation.Targets.Count != current.Count
            || !current.ToHashSet().SetEquals(confirmation.Targets))
        {
            throw TimingReportApprovalFailure.Tag(new DomainValidationException(
                "The extra impulses changed after they were listed. Review the updated impulses and confirm again."), TimingReportApprovalFailureKind.StaleConfirmation);
        }
        var operatorName = confirmation.Operator.Trim(); var reason = confirmation.Reason.Trim();
        var batchId = Guid.NewGuid();
        foreach (var group in current.GroupBy(x => x.ListId))
        {
            var (source, snapshot) = snapshots.Single(x => x.Source.List.Id == group.Key);
            var edits = group.Select(target =>
            {
                var after = new TimingDecision(DecisionKind.Assignment, target.ObservationKey, Ignored: true);
                TimingEngine.ValidateDecision(after, snapshot);
                return new TimingAuditChange(TimingEngine.CurrentDecision(after, source.Audit), after) { BatchId = batchId };
            }).ToArray();
            await AddTimingAuditRowsAsync(db, group.Key, snapshot.AuditVersion, edits, operatorName, reason, request.At, false, ct);
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException) { throw new SeriesFileException("The ignore audit could not be saved.", ex); }
        // The post-ignore state is what the draft evidence and the approval are verified against.
        var reread = new List<TimingReplayData>();
        foreach (var source in sources) { reread.Add(await ReadTimingAsync(db, source.List.Id, ct)); }
        var restored = RestoreReportSnapshots(reread, decoders);
        TimingReportReadiness.Evaluate(restored.Select(x => (x.Source.List.Plan.RunNumber, x.Snapshot))).ThrowIfBlocked();
        var refreshed = draft with { SourceFingerprint = TimingReportProjection.Fingerprint(reread) };
        var json = JsonSerializer.Serialize(refreshed);
        if (json.Length > 2_000_000) { throw new DomainValidationException("Timing report data is too large."); }
        var revision = (await db.Set<TimingReportRow>().Where(x => x.CompetitionId == draft.CompetitionId).MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1;
        db.Add(new TimingReportRow { CompetitionId = draft.CompetitionId, Revision = revision, ValuesJson = json, SavedAt = request.At,
            Operator = operatorName, Reason = reason });
        return (refreshed, restored, revision);
    }
    private static async Task VerifyReportEvidenceAsync(SeriesDbContext db, TimingReportDraft draft,
        IReadOnlyList<(TimingReplayData Source, TimingSnapshot Snapshot)> snapshots, ITimingDecoderFactory decoders, CancellationToken ct)
    {
        // The snapshots already passed the shared readiness check (TimingReportReadiness) in the approval transaction.
        var images = await db.Set<TimingReportImageRow>().AsNoTracking().Where(x => x.CompetitionId == draft.CompetitionId).ToArrayAsync(ct);
        foreach (var (source, snapshot) in snapshots)
        {
            var projected = TimingReportProjection.FromTiming(source, snapshot);
            var report = draft.Runs.Single(x => x.Run == projected.Run);
            static bool SameA(TimingReportBib a, TimingReportBib b) => a.Bib == b.Bib && a.AStart == b.AStart
                && a.AFinish == b.AFinish && a.NetHundredths == b.NetHundredths;
            if (!SameA(report.First, projected.First) || !SameA(report.Last, projected.Last)
                || report.BestBib != projected.BestBib || report.BestHundredths != projected.BestHundredths
                || projected.MissedA.Any(m => !report.MissedA.Any(r => r.Bib == m.Bib))
                || report.MissedA.Any(m => !snapshot.Results.Any(r => r.Bib == m.Bib)))
            { throw new DomainValidationException("Report A samples, net times or failure declarations differ from the current timing calculation. Refresh A data."); }
            var auxiliary = await ReadAuxiliaryTimingAsync(db, source.List.Id, ct);
            var observations = auxiliary.Decode(decoders);
            foreach (var association in draft.Associations.Where(x => x.Run == report.Run))
            {
                if (!snapshot.Results.Any(x => x.Bib == association.Bib)) { throw new DomainValidationException("Report evidence refers to an unknown competitor."); }
                var stamp = association.Stamp;
                if (stamp.SourceReference == "manual") { continue; }
                if (stamp.SourceReference.StartsWith("image:", StringComparison.Ordinal))
                {
                    var image = images.FirstOrDefault(x => stamp.SourceReference.StartsWith($"image:{x.Id:D}:", StringComparison.Ordinal));
                    if (image is null || image.RunNumber != association.Run || image.Role != association.Role)
                    { throw new DomainValidationException("Report image evidence does not belong to this competition, run and source role."); }
                    var parsed = image.RecognizedText.Split('\n').SelectMany((line, i) => TimingEvidenceMatching.ParseLine($"image:{image.Id:D}:{i}", line,
                        draft.Header.Date, image.Role == TimingReportImageRole.B ? null : image.Role == TimingReportImageRole.HandStart ? 0 : 1))
                        .SingleOrDefault(x => x.Key == stamp.SourceReference);
                    if (parsed is null || parsed.Precision != stamp.Precision || parsed.Channel is { } channel && channel != association.Channel
                        || Math.Abs(parsed.Ticks - stamp.Ticks) is not (0 or TimeSpan.TicksPerDay))
                    { throw new DomainValidationException("Report image timestamp differs from its saved source. Enter an audited manual correction instead."); }
                }
                else
                {
                    var observed = observations.SingleOrDefault(x => x.Observation.Key == stamp.SourceReference);
                    var competitor = snapshot.Results.Single(x => x.Bib == association.Bib);
                    var aKey = association.Channel == 0 ? competitor.StartKey : competitor.FinishKey;
                    var aObservation = snapshot.Observations.SingleOrDefault(x => x.Observation.Key == aKey)?.Observation;
                    if (observed is null || observed.Observation.Kind != ObservationKind.Impulse || (int)observed.Role != (int)association.Role || observed.Observation.Channel != association.Channel
                        || aObservation is null || observed.Observation.DeviceTicks != stamp.Ticks || observed.Observation.Precision != stamp.Precision)
                    { throw new DomainValidationException("Report device timestamp does not match a saved source in this run and role."); }
                    if (auxiliary.Sessions.Single(x => x.Capture.Id == observed.Observation.SessionId).Capture.Options.Simulation)
                    { throw new DomainValidationException("Simulated backup evidence cannot be certified in a timing report."); }
                }
            }
            foreach (var sample in new[] { report.First, report.Last })
            {
                TimingReportStamp? Find(TimingReportImageRole role, int channel) => draft.Associations.SingleOrDefault(x => x.Run == report.Run
                    && x.Bib == sample.Bib && x.Role == role && x.Channel == channel)?.Stamp;
                if (sample.BStart != Find(TimingReportImageRole.B, 0) || sample.BFinish != Find(TimingReportImageRole.B, 1)
                    || sample.HandStart != Find(TimingReportImageRole.HandStart, 0) || sample.HandFinish != Find(TimingReportImageRole.HandFinish, 1))
                { throw new DomainValidationException("Report B/hand samples differ from their reviewed associations."); }
            }
        }
    }
    private static SavedTimingReport Report(TimingReportRow row)
    {
        try { return new(row.CompetitionId, row.Revision, JsonSerializer.Deserialize<TimingReportDraft>(row.ValuesJson)
            ?? throw new SeriesFileException("Timing report is unreadable."), row.SavedAt, row.Operator, row.Reason); }
        catch (JsonException ex) { throw new SeriesFileException("Timing report is unreadable. Restore a backup.", ex); }
    }
    private static ApprovedTimingReport Approval(ApprovedTimingReportRow x) => new(x.Id, x.CompetitionId, x.Revision,
        x.DraftRevision, x.SourceFingerprint, x.ApprovedAt, x.ApprovedBy, x.XmlFileName, x.Xml);
}
