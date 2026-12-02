using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Confirming extra Unassigned impulses while approving the timing report: eligibility (readiness), the atomic commit, rollback,
// stale confirmations, replay/backup and the policies that keep Review, ambiguous and incomplete timing blocked.
public sealed class TimingReportExtraImpulseTests
{
    private static readonly long Noon = TimeSpan.FromHours(12).Ticks;
    private static readonly DateOnly Date = new(2026, 10, 3);
    private const long ExtraStart = 2 * TimeSpan.TicksPerMinute + 7_654_321;
    private const long ExtraFinish = 3 * TimeSpan.TicksPerMinute + 1_234_567;

    // ---- Eligibility: structural, from the snapshot only -------------------------------------------------------------

    private static TimingResult Result(int bib, TimingStatus status, string? start = null, string? finish = null)
        => new(new StartListEntry(bib, bib, new DrawEntrant(Guid.NewGuid(), new CompetitorValues("SECRETSURNAME", "Hidden", 2000, null, "FIN", null, Gender.Male), null), ""),
            status, null, null, start, finish, "");

    private static ObservationReview Review(string key, string state, int? channel, long? ticks = null, int precision = 7,
        ObservationKind kind = ObservationKind.Impulse, bool manual = false)
        => new(new TimingObservation(key, Guid.Empty, 1, "device", key, kind, channel, ticks ?? Noon + 2 * TimeSpan.TicksPerMinute, precision, null, false, "clock", "RAW-PAYLOAD operator=Jane Doe")
            { ManualEntry = manual }, null, false, null, state);

    private static TimingSnapshot Snapshot(IReadOnlyList<TimingResult> results, IReadOnlyList<ObservationReview> observations, params TimingAudit[] audit)
        => new(Guid.NewGuid(), audit.Length == 0 ? 0 : audit[^1].Id, results, observations, audit);

    private static TimingResult Finished(int bib = 1) => Result(bib, TimingStatus.Finished, "s" + bib, "f" + bib);

    [Fact]
    public void ExtraUnassignedImpulsesOfACompleteRunAreConfirmableWithoutNamesOrRawMessages()
    {
        var audit = new TimingAudit(7, Guid.Empty, DateTimeOffset.UnixEpoch, "op", "r", new(DecisionKind.Assignment, "x"), new(DecisionKind.Assignment, "x", Bib: 1));
        var snapshot = Snapshot([Finished()], [Review("s1", "Assigned", 0), Review("f1", "Assigned", 1),
            Review("xs", "Unassigned", 0, Noon + ExtraStart, 7), Review("xf", "Unassigned", 1, Noon + ExtraFinish, 4)], audit);
        var readiness = TimingReportReadiness.Evaluate([(2, snapshot)]);
        Assert.True(readiness.CanConfirmExtraImpulses);
        Assert.Equal(["Run 2 · Start · 12:02:00.7654321", "Run 2 · Finish · 12:03:00.1234"], readiness.ExtraImpulseTargets.Select(x => x.Describe()));
        Assert.All(readiness.ExtraImpulseTargets, x => { Assert.Equal(snapshot.ListId, x.ListId); Assert.Equal(7, x.ListAuditVersion); Assert.Null(x.ObservationAuditId); });
        Assert.Equal(Noon + ExtraStart, readiness.ExtraImpulseTargets[0].DeviceTicks);
        var text = string.Join("\n", readiness.ExtraImpulseTargets.Select(x => x.Describe()));
        Assert.DoesNotContain("RAW-PAYLOAD", text, StringComparison.Ordinal); Assert.DoesNotContain("Jane", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETSURNAME", text, StringComparison.Ordinal);
        // The blockers keep their wording; confirmation is an extra capability, not a different message.
        Assert.StartsWith(TimingReportReadiness.Headline, readiness.Describe(), StringComparison.Ordinal);
        Assert.Throws<DomainValidationException>(readiness.ThrowIfBlocked);
    }

    [Fact]
    public void AnImpulseWhoseOwnerCouldStillBeMissingIsAmbiguousAndStaysBlocked()
    {
        // A DNS starter has no start: an unassigned start impulse could be theirs. No elapsed-time guess decides this.
        var dns = Snapshot([Finished(), Result(2, TimingStatus.DNS)], [Review("xs", "Unassigned", 0)]);
        Assert.False(TimingReportReadiness.Evaluate([(1, dns)]).CanConfirmExtraImpulses);
        Assert.Empty(TimingReportReadiness.Evaluate([(1, dns)]).ExtraImpulseTargets);
        // A DNF starter has a start but no finish: an unassigned finish stays blocked, an unassigned start is still extra.
        var dnf = Snapshot([Finished(), Result(2, TimingStatus.DNF, "s2")], [Review("xf", "Unassigned", 1)]);
        Assert.False(TimingReportReadiness.Evaluate([(1, dnf)]).CanConfirmExtraImpulses);
        Assert.True(TimingReportReadiness.Evaluate([(1, Snapshot([Finished(), Result(2, TimingStatus.DNF, "s2")], [Review("xs", "Unassigned", 0)]))]).CanConfirmExtraImpulses);
        // An intermediate that any participant still misses is open; one everybody has is extra.
        var withSplit = Finished() with { Splits = [new TimingSplit(1, "i1", 500, "")] };
        var missingSplit = Result(2, TimingStatus.Finished, "s2", "f2") with { Splits = [new TimingSplit(1, null, null, "Awaiting intermediate")] };
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([withSplit, missingSplit], [Review("xi", "Unassigned", 2)]))]).CanConfirmExtraImpulses);
        Assert.True(TimingReportReadiness.Evaluate([(1, Snapshot([withSplit], [Review("xi", "Unassigned", 2)]))]).CanConfirmExtraImpulses);
    }

    [Fact]
    public void ReviewManualIncompleteCaptureAndUnreadableObservationsKeepTheRunBlocked()
    {
        var extra = Review("xs", "Unassigned", 0);
        // One Review observation next to an extra impulse blocks the whole confirmation.
        var review = Snapshot([Finished()], [extra, Review("rv", "Review", 1, kind: ObservationKind.DeviceCorrection)]);
        var readiness = TimingReportReadiness.Evaluate([(1, review)]);
        Assert.False(readiness.CanConfirmExtraImpulses); Assert.Empty(readiness.ExtraImpulseTargets);
        Assert.Contains(readiness.Runs.Single().Observations, x => x.Kind == TimingReportBlockerKind.Review && x.IgnoreTarget is null);
        // An unmapped channel or an invalid intermediate split is Review too; an operator's manual timestamp is never "extra".
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [extra, Review("bad", "Review", null)]))]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [Review("m", "Unassigned", 0, manual: true)]))]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [Review("far", "Unassigned", 30)]))]).CanConfirmExtraImpulses);
        // Incomplete starters and runs without usable capture or starters.
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished(), Result(2, TimingStatus.OnCourse, "s2")], [extra]))]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([], [extra]))]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [extra]))], [(2, TimingReportCaptureIssue.Interrupted, 3)]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [extra]))], [(2, TimingReportCaptureIssue.NotStarted, 3)]).CanConfirmExtraImpulses);
        // Every blocked run must qualify: a second run with an incomplete bib blocks the first run's confirmation too.
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [extra])), (2, Snapshot([Result(1, TimingStatus.Ready)], []))]).CanConfirmExtraImpulses);
        Assert.True(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [extra])), (2, Snapshot([Finished()], [Review("y", "Unassigned", 1)]))]).CanConfirmExtraImpulses);
        Assert.True(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], [])), (2, Snapshot([Finished()], [Review("y", "Unassigned", 1)]))]).CanConfirmExtraImpulses);
        Assert.False(TimingReportReadiness.Evaluate([(1, Snapshot([Finished()], []))]).CanConfirmExtraImpulses);
    }

    // ---- Event file: atomic commit, rollback, stale confirmation, replay ----------------------------------------------

    private sealed record Race(SeriesWorkspace Workspace, string Folder, Guid CompetitionId, StartListRevision List, int FirstBib);

    private sealed record Setup(bool Simulation = false, bool SecondStarter = false, bool ReviewObservation = false, bool NoExtras = false);

    private static async Task<Race> BuildAsync(Setup setup)
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-extra-impulses", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await workspace.CreateAsync(Path.Combine(folder, "race.ost"), new("Test", "Ruka", "Club", Date, Date, "FIN", "2026-27"),
            [new("Downhill", "DH", Date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991")]);
        var competition = series.Competitions[0];
        var athlete = new CompetitorValues("SYNTHETIC", "Racer", 2000, "900001", "FIN", "Club", Gender.Male);
        var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, series.Revision);
        var entrants = new List<DrawEntrant> { new(saved.Value.Id, athlete, 10) };
        if (setup.SecondStarter)
        {
            var second = new CompetitorValues("SYNTHETIC", "Other", 2001, "900002", "FIN", "Club", Gender.Male);
            saved = await workspace.SaveDeskRowAsync(null, second, competition.Id, true, null, saved.Revision);
            entrants.Add(new(saved.Value.Id, second, 20));
        }
        var plan = FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Male, entrants, new("1327", Date, Date), new(), "test");
        var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, saved.Revision, "op", "test", DateTimeOffset.UtcNow))).Revisions);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Synthetic fixture", "Test", Date, Simulation: setup.Simulation), "op");
        var bib = list.Plan.Entries[0].Bib;
        await timing.ArmAsync(bib, null);
        await source.PulseAsync(0, Noon);
        await Until(() => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.OnCourse);
        await timing.ArmAsync(null, bib);
        await source.PulseAsync(1, Noon + TimeSpan.TicksPerMinute);
        await Until(() => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.Finished);
        if (!setup.NoExtras) { await PulseExtrasAsync(source, timing, setup.ReviewObservation); }
        await timing.StopAsync();
        return new(workspace, folder, competition.Id, list, bib);
    }

    private static async Task PulseExtrasAsync(SimulatorTimingSource source, TimingWorkspace timing, bool review = false)
    {
        var before = timing.Snapshot!.Unresolved;
        await source.PulseAsync(0, Noon + ExtraStart);
        await source.PulseAsync(1, Noon + ExtraFinish);
        var expected = before + 2;
        if (review) { await source.PulseAsync(0, Noon + ExtraStart); expected++; }
        await Until(() => timing.Snapshot!.Unresolved == expected);
    }

    private static async Task StartMoreImpulsesAsync(Race race)
    {
        var source = new SimulatorTimingSource();
        await race.Workspace.Timing!.StartAsync(source, new("Synthetic fixture", "Test", Date), "op");
        await source.PulseAsync(0, Noon + 5 * TimeSpan.TicksPerMinute);
        await Until(() => race.Workspace.Timing.Snapshot!.Unresolved >= 1);
        await race.Workspace.Timing.StopAsync();
    }

    // The report of the current timing, saved as the next draft revision; returns that revision and the series revision.
    private static async Task<(int Draft, long Series)> SaveDraftAsync(Race race, Func<TimingReportDraft, TimingReportDraft>? change = null, string reason = "Reviewed source")
    {
        var workspace = race.Workspace;
        var data = await workspace.ReadTimingAsync(race.List.Id);
        var projected = TimingReportProjection.FromTiming(data, TimingReplay.Restore(data, new AlgeDecoderFactory()));
        var device = new TimingReportDevice("Synthetic", "Test", "SYNTH-1", "TEST.001");
        TimingReportStamp Manual(long ticks, int precision) => new(Noon + ticks, precision, "manual");
        TimingReportBib Sample(TimingReportBib value) => value with
        {
            BStart = Manual(1_234_567, 7), BFinish = Manual(TimeSpan.TicksPerMinute + 1_234_567, 7),
            HandStart = Manual(1_200_000, 2), HandFinish = Manual(TimeSpan.TicksPerMinute + 1_200_000, 2)
        };
        projected = projected with { First = Sample(projected.First), Last = Sample(projected.Last) };
        var bib = projected.First.Bib!.Value;
        var draft = new TimingReportDraft
        {
            CompetitionId = race.CompetitionId, SourceFingerprint = TimingReportProjection.Fingerprint([data]),
            Header = new(2027, "9991", "FIN", "DH", "FIS", "M", "Synthetic", "Ruka", Date) { TimingLevel = 3 },
            TechnicalDelegate = new("Test", "Delegate", "FIN", Number: "123"),
            Defaults = new() { TimerA = device, TimerB = device, StartDevice = device, FinishCellsA = device, FinishCellsB = device,
                Timekeeper = new("Test", "Keeper", "FIN", "keeper@example.com", "000") },
            Sync = new(TimeSpan.FromHours(11).Ticks, 4), HandSync = new(TimeSpan.FromHours(11).Ticks, 2),
            SyncCheckA = new(TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute, 4),
            SyncCheckB = new(TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute, 4),
            Runs = [projected], Reviewed = true, CertifyFis = true,
            Associations = [new(1, bib, 0, TimingReportImageRole.B, projected.First.BStart!), new(1, bib, 1, TimingReportImageRole.B, projected.First.BFinish!),
                new(1, bib, 0, TimingReportImageRole.HandStart, projected.First.HandStart!), new(1, bib, 1, TimingReportImageRole.HandFinish, projected.First.HandFinish!)]
        };
        if (change is not null) { draft = change(draft); }
        var series = await workspace.SaveTimingReportAsync(draft, (await workspace.ReadAsync()).Revision, "op", reason, DateTimeOffset.UtcNow);
        return ((await workspace.ReadTimingReportAsync(race.CompetitionId))!.Revision, series);
    }

    private static ApproveTimingReportRequest Request(Race race, int draft, long series)
        => new(race.CompetitionId, draft, series, "op", DateTimeOffset.UtcNow, "test");

    private static TimingReportExtraImpulseConfirmation Confirm(TimingReportExtraImpulsePreparation preparation, string operatorName = "Synthetic operator",
        string reason = "Verified false impulses after the run")
        => new(operatorName, reason, preparation.SourceFingerprint, preparation.Targets);

    private sealed record State(int Audit, int Drafts, int Approvals, long Series, string Fingerprint, string Raw);

    // Everything an approval could change, to prove that a refused one changed none of it.
    private static async Task<State> StateOf(Race race)
    {
        var data = await race.Workspace.ReadTimingAsync(race.List.Id);
        return new(data.Audit.Count, (await race.Workspace.ReadTimingReportHistoryAsync(race.CompetitionId)).Count,
            (await race.Workspace.ReadApprovedTimingReportsAsync(race.CompetitionId)).Count, (await race.Workspace.ReadAsync()).Revision,
            TimingReportProjection.Fingerprint([data]), RawOf(data));
    }

    private static string RawOf(TimingReplayData data)
        => string.Join("|", data.Packets.OrderBy(x => x.SessionId).ThenBy(x => x.Sequence).Select(x => $"{x.SessionId:N}:{x.Sequence}:{x.ReceivedAt.UtcTicks}:{Convert.ToHexString(x.Bytes)}"));

    private static TimingReportApprovalFailureKind Kind(Exception ex) => TimingReportApprovalFailure.KindOf(ex);

    [Fact]
    public async Task ConfirmedExtraImpulsesCommitIgnoreBatchDraftRevisionAndApprovalAtomicallyAndSurviveReplay()
    {
        // A first approval exists before the extra impulses arrive: it must stay exactly as it was.
        var race = await BuildAsync(new(NoExtras: true));
        try
        {
            var workspace = race.Workspace;
            var (firstDraft, firstSeries) = await SaveDraftAsync(race);
            var first = await workspace.ApproveTimingReportAsync(Request(race, firstDraft, firstSeries));
            await StartMoreImpulsesAsync(race);
            var (draftRevision, seriesRevision) = await SaveDraftAsync(race, reason: "Review again");
            var before = await StateOf(race);

            // Without confirmation nothing changes: the blockers are listed as before.
            var refused = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ApproveTimingReportAsync(Request(race, draftRevision, seriesRevision)));
            Assert.Equal(TimingReportApprovalFailureKind.Blockers, Kind(refused));
            Assert.Equal(before, await StateOf(race));

            var preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            Assert.Equal(draftRevision, preparation.DraftRevision);
            var target = Assert.Single(preparation.Targets);
            Assert.Equal("Run 1 · Start · 12:05:00.0000000", target.Describe());
            Assert.Equal(race.List.Id, target.ListId);

            var approved = await workspace.ApproveTimingReportAsync(Request(race, draftRevision, seriesRevision) with { ExtraImpulses = Confirm(preparation) });

            // One ignore audit row with batch id, operator, reason and before/after decisions.
            var data = await workspace.ReadTimingAsync(race.List.Id);
            var row = Assert.Single(data.Audit.Skip(before.Audit));
            Assert.NotNull(row.BatchId); Assert.Equal("Synthetic operator", row.Operator); Assert.Equal("Verified false impulses after the run", row.Reason);
            Assert.True(row.After.Ignored); Assert.Equal(DecisionKind.Assignment, row.After.Kind); Assert.Equal(target.ObservationKey, row.After.ObservationKey);
            Assert.False(row.Before.Ignored); Assert.Null(row.Before.Bib); Assert.Null(row.ReversesId);
            // A new draft revision with the refreshed fingerprint, and an approval verified against it.
            var history = await workspace.ReadTimingReportHistoryAsync(race.CompetitionId);
            Assert.Equal(before.Drafts + 1, history.Count);
            Assert.Equal(TimingReportProjection.Fingerprint([data]), history[^1].Values.SourceFingerprint);
            Assert.NotEqual(history[^2].Values.SourceFingerprint, history[^1].Values.SourceFingerprint);
            Assert.Equal("Synthetic operator", history[^1].Operator); Assert.Equal(history[^1].Revision, approved.DraftRevision);
            Assert.Equal(history[^1].Values.SourceFingerprint, approved.SourceFingerprint);
            Assert.Equal(JsonSerializer.Serialize(history[^2].Values with { SourceFingerprint = "" }), JsonSerializer.Serialize(history[^1].Values with { SourceFingerprint = "" }));
            Assert.Equal(TimingReportXml.Create(history[^1].Values, "test"), approved.Xml);
            // The raw timing stays byte for byte; the previous approved revision is untouched.
            Assert.Equal(before.Raw, RawOf(data));
            var approvals = await workspace.ReadApprovedTimingReportsAsync(race.CompetitionId);
            Assert.Equal(2, approvals.Count); Assert.Equal((first.Id, first.Revision, first.DraftRevision, first.SourceFingerprint, first.ApprovedBy), (approvals[0].Id, approvals[0].Revision, approvals[0].DraftRevision, approvals[0].SourceFingerprint, approvals[0].ApprovedBy));
            Assert.Equal(first.Xml, approvals[0].Xml); Assert.Equal(approved.Id, approvals[1].Id);
            // The loaded run is consistent with the committed audit: no unresolved impulse, and the next correction is not a conflict.
            Assert.Equal(0, workspace.Timing!.Snapshot!.Unresolved);
            Assert.Equal(row.Id, workspace.Timing.Snapshot.AuditVersion);

            // The batch can be inspected and undone from the audit history; undo adds history and leaves the approval alone.
            await workspace.Timing.UndoAsync(row.Id, "Synthetic operator", "Undo test");
            Assert.Equal(1, workspace.Timing.Snapshot.Unresolved);
            Assert.Equal(before.Audit + 2, (await workspace.ReadTimingAsync(race.List.Id)).Audit.Count);
            Assert.Equal(2, (await workspace.ReadApprovedTimingReportsAsync(race.CompetitionId)).Count);

            // Reopen after a backup and restore: audit batch, approvals and the draft history are all still there.
            var backup = Path.Combine(race.Folder, "backup.ost");
            await workspace.BackupAsync(backup);
            await workspace.CloseAsync(); await workspace.OpenAsync(backup);
            var restored = await workspace.ReadTimingAsync(race.List.Id);
            Assert.Equal([row.Id, row.Id + 1], restored.Audit.Skip(before.Audit).Select(x => x.Id));
            Assert.Equal(row.BatchId, restored.Audit[before.Audit].BatchId); Assert.NotNull(restored.Audit[before.Audit + 1].BatchId); Assert.NotEqual(row.BatchId, restored.Audit[before.Audit + 1].BatchId);
            Assert.Equal(before.Raw, RawOf(restored));
            Assert.Equal(approvals.Select(x => x.Xml), (await workspace.ReadApprovedTimingReportsAsync(race.CompetitionId)).Select(x => x.Xml));
            Assert.Equal(history.Count, (await workspace.ReadTimingReportHistoryAsync(race.CompetitionId)).Count);
            await using var sql = new SqliteConnection($"Data Source={backup};Pooling=False"); await sql.OpenAsync();
            await using var command = sql.CreateCommand(); command.CommandText = "DELETE FROM TimingAudit";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
        finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
    }

    [Fact]
    public async Task ReplayOfTheCommittedIgnoreReproducesTheIgnoredStateAndRawPacketsStayIdentical()
    {
        var race = await BuildAsync(new());
        try
        {
            var workspace = race.Workspace;
            var (draftRevision, seriesRevision) = await SaveDraftAsync(race);
            var dataBefore = await workspace.ReadTimingAsync(race.List.Id); var rawBefore = RawOf(dataBefore); var auditBefore = dataBefore.Audit.Count;
            var preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            Assert.Equal(["Run 1 · Start · 12:02:00.7654321", "Run 1 · Finish · 12:03:00.1234567"], preparation.Targets.Select(x => x.Describe()));
            await workspace.ApproveTimingReportAsync(Request(race, draftRevision, seriesRevision) with { ExtraImpulses = Confirm(preparation) });
            var data = await workspace.ReadTimingAsync(race.List.Id);
            Assert.Equal(auditBefore + 2, data.Audit.Count);
            Assert.Single(data.Audit.Skip(auditBefore).Select(x => x.BatchId).Distinct());
            var snapshot = TimingReplay.Restore(data, new AlgeDecoderFactory());
            Assert.Equal(0, snapshot.Unresolved); Assert.True(snapshot.Complete);
            Assert.Equal(2, snapshot.Observations.Count(x => x.State == "Ignored"));
            Assert.Equal(6000, snapshot.Results.Single().Hundredths);
            Assert.Equal(rawBefore, RawOf(data));
            await workspace.CloseAsync(); await workspace.OpenAsync(Path.Combine(race.Folder, "race.ost"));
            Assert.Equal(rawBefore, RawOf(await workspace.ReadTimingAsync(race.List.Id)));
            Assert.Equal(2, TimingReplay.Restore(await workspace.ReadTimingAsync(race.List.Id), new AlgeDecoderFactory()).Observations.Count(x => x.State == "Ignored"));
        }
        finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
    }

    [Fact]
    public async Task FailureAfterTheIgnoreWasStagedRollsBackEverything()
    {
        var race = await BuildAsync(new());
        try
        {
            var workspace = race.Workspace;
            // The draft claims a net time that differs from the calculation: the evidence check fails after the ignores were staged.
            var (draftRevision, seriesRevision) = await SaveDraftAsync(race, d => d with
            { Runs = [d.Runs[0] with { First = d.Runs[0].First with { NetHundredths = 5999 } }] }, "Forged net time");
            var preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            var before = await StateOf(race);
            var failure = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ApproveTimingReportAsync(
                Request(race, draftRevision, seriesRevision) with { ExtraImpulses = Confirm(preparation) }));
            Assert.Contains("differ from the current timing calculation", failure.Message, StringComparison.Ordinal);
            Assert.Equal(before, await StateOf(race));
            Assert.Equal(2, workspace.Timing!.Snapshot!.Unresolved);

            // Missing report fields refuse before anything is staged.
            (draftRevision, seriesRevision) = await SaveDraftAsync(race, d => d with { Reviewed = false }, "Not reviewed");
            preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            before = await StateOf(race);
            var fields = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ApproveTimingReportAsync(
                Request(race, draftRevision, seriesRevision) with { ExtraImpulses = Confirm(preparation) }));
            Assert.Equal(TimingReportApprovalFailureKind.Fields, Kind(fields));
            Assert.Equal(before, await StateOf(race));

            // Invalid operator or reason.
            (draftRevision, seriesRevision) = await SaveDraftAsync(race, reason: "Good draft");
            preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            before = await StateOf(race);
            foreach (var invalid in new[] { Confirm(preparation, " "), Confirm(preparation, reason: ""), Confirm(preparation, reason: "   ") })
            {
                await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ApproveTimingReportAsync(
                    Request(race, draftRevision, seriesRevision) with { ExtraImpulses = invalid }));
                Assert.Equal(before, await StateOf(race));
            }
            // Cancelling is not calling the event file at all; the committed state is exactly what it was.
            Assert.Equal(before, await StateOf(race));
        }
        finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
    }

    [Fact]
    public async Task SimulationCaptureCannotBeConfirmedOrApproved()
    {
        var race = await BuildAsync(new(Simulation: true));
        try
        {
            var (draftRevision, seriesRevision) = await SaveDraftAsync(race);
            var before = await StateOf(race);
            var failure = await Assert.ThrowsAsync<DomainValidationException>(() => race.Workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision));
            Assert.Contains("Simulation", failure.Message, StringComparison.Ordinal);
            var forged = new TimingReportExtraImpulseConfirmation("op", "reason", before.Fingerprint, []);
            failure = await Assert.ThrowsAsync<DomainValidationException>(() => race.Workspace.ApproveTimingReportAsync(
                Request(race, draftRevision, seriesRevision) with { ExtraImpulses = forged }));
            Assert.Contains("Simulation", failure.Message, StringComparison.Ordinal);
            Assert.Equal(before, await StateOf(race));
        }
        finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
    }

    [Fact]
    public async Task ReviewObservationsAndIncompleteStartersStayBlockedEvenWithAConfirmation()
    {
        foreach (var setup in new[] { new Setup(ReviewObservation: true), new Setup(SecondStarter: true) })
        {
            var race = await BuildAsync(setup);
            try
            {
                var (draftRevision, seriesRevision) = await SaveDraftAsync(race);
                var before = await StateOf(race);
                Assert.Null(await race.Workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision));
                var confirmation = new TimingReportExtraImpulseConfirmation("op", "reason", before.Fingerprint, []);
                var failure = await Assert.ThrowsAsync<DomainValidationException>(() => race.Workspace.ApproveTimingReportAsync(
                    Request(race, draftRevision, seriesRevision) with { ExtraImpulses = confirmation }));
                Assert.Equal(TimingReportApprovalFailureKind.Blockers, Kind(failure));
                Assert.Equal(before, await StateOf(race));
            }
            finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
        }
    }

    [Fact]
    public async Task ChangesAfterTheConfirmationWasPreparedInvalidateItAndCommitNothing()
    {
        var race = await BuildAsync(new());
        try
        {
            var workspace = race.Workspace;
            var (draftRevision, seriesRevision) = await SaveDraftAsync(race);
            var preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            var before = await StateOf(race);
            async Task Stale(TimingReportExtraImpulseConfirmation confirmation, int revision, long series)
            {
                var failure = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ApproveTimingReportAsync(
                    Request(race, revision, series) with { ExtraImpulses = confirmation }));
                Assert.Equal(TimingReportApprovalFailureKind.StaleConfirmation, Kind(failure));
            }

            // The confirmation must list exactly the current impulses with their tokens.
            await Stale(Confirm(preparation) with { Targets = [preparation.Targets[0]] }, draftRevision, seriesRevision);
            await Stale(Confirm(preparation) with { Targets = [.. preparation.Targets, preparation.Targets[0]] }, draftRevision, seriesRevision);
            await Stale(Confirm(preparation) with { Targets = [preparation.Targets[0] with { ListAuditVersion = 99 }, preparation.Targets[1]] }, draftRevision, seriesRevision);
            await Stale(Confirm(preparation) with { Targets = [preparation.Targets[0] with { ObservationAuditId = 5 }, preparation.Targets[1]] }, draftRevision, seriesRevision);
            await Stale(Confirm(preparation) with { Targets = [preparation.Targets[0] with { DeviceTicks = preparation.Targets[0].DeviceTicks + 1 }, preparation.Targets[1]] }, draftRevision, seriesRevision);
            await Stale(Confirm(preparation) with { SourceFingerprint = new string('0', 64) }, draftRevision, seriesRevision);
            Assert.Equal(before, await StateOf(race));

            // A series revision conflict commits nothing.
            await workspace.SaveDeskRowAsync(null, new("SYNTHETIC", "Late", 2002, "900003", "FIN", "Club", Gender.Male), race.CompetitionId, true, null, seriesRevision);
            await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.ApproveTimingReportAsync(
                Request(race, draftRevision, seriesRevision) with { ExtraImpulses = Confirm(preparation) }));
            before = await StateOf(race);
            seriesRevision = before.Series;

            // A newer draft revision.
            var (newer, newerSeries) = await SaveDraftAsync(race, reason: "Edited meanwhile");
            before = await StateOf(race);
            await Stale(Confirm(preparation), draftRevision, newerSeries);
            Assert.Equal(before, await StateOf(race));
            preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, newer))!;
            draftRevision = newer; seriesRevision = newerSeries;

            // An audit change (assignment or ignore) of one of the listed impulses.
            await workspace.Timing!.CorrectAsync(new(DecisionKind.Assignment, preparation.Targets[0].ObservationKey, Ignored: true), "op", "Ignored by hand");
            before = await StateOf(race);
            await Stale(Confirm(preparation), draftRevision, seriesRevision);
            Assert.Equal(before, await StateOf(race));
            // Re-review: the updated state is a draft with another fingerprint that has to be reviewed again before approval.
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision));
            (draftRevision, seriesRevision) = await SaveDraftAsync(race, reason: "Review the updated impulses");
            preparation = (await workspace.PrepareTimingReportExtraImpulsesAsync(race.CompetitionId, draftRevision))!;
            Assert.Single(preparation.Targets);

            // New timing input: a new impulse and packet.
            await StartMoreImpulsesAsync(race);
            before = await StateOf(race);
            await Stale(Confirm(preparation), draftRevision, seriesRevision);
            Assert.Equal(before, await StateOf(race));
            Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(race.CompetitionId));
        }
        finally { await race.Workspace.DisposeAsync(); Directory.Delete(race.Folder, true); }
    }

    private static async Task Until(Func<bool> condition) => await TimingStorageTests.UntilAsync(condition);
}
