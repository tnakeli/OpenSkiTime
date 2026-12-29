using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private ControlReply PdfStatus(ReadQuery query, PdfReportSource source)
    {
        var settings = source.Settings;
        var reports = ReportCatalog.GetAvailableReports(source).Select(d => new
        {
            d.Id, d.DisplayName, d.RelativePath, d.CanGenerate, d.UnavailableReason, d.GenerateAllSkipReason, status = pdfStatus(source, d),
            live = settings.LiveReports.Contains(d.Id)
        }).ToArray();
        var custom = settings.CustomPdfs.Where(x => x.CompetitionId is null || x.CompetitionId == source.Competition?.Id)
            .Select(x => new { x.ReportId, x.Title, x.OriginalFileName, x.Scope, x.CompetitionId, x.Length, x.Sha256, x.Live }).ToArray();
        var profile = settings.Profile with { TemplatePdf = null };
        query.Basis = PdfBasis(query.Basis, source);
        return query.Answer(new { reports, custom, profile, hasBackground = settings.Profile.TemplatePdf is { Length: > 0 } });
    }

    private static ReadBasis PdfBasis(ReadBasis basis, PdfReportSource source) =>
        basis with { Evidence = ReadQuery.Digest(new
        {
            basis.Evidence, profile = PdfExpectation.ProfileVersion(source.Settings.Profile), source.Settings.Reports,
            source.Settings.CustomPdfs, source.Settings.LiveReports,
            runs = source.Runs.Select(r => new { r.List.Id, r.Timing.Forerunners, r.Timing.Complete }),
            approvals = source.Finals.Select(x => x.Approval?.Id)
        }) };

    private async Task<ControlReply> ResultsAsync(ReadQuery query, RaceReading reading)
    {
        var race = reading.Race;
        var c = race.Competition;
        // A running projection is never used to build a final result, calculate a penalty or confirm an approval.
        var source = ReportSource(reading);
        switch (query.Name)
        {
            case "pdf.status": return PdfStatus(query, source);
            case "results.files":
                var sends = await workspace.ReadFisSendsAsync(c.Id);
                return query.Answer(race.ResultFiles.Select(x => new
                {
                    x.Id, x.Revision, x.XmlFileName, x.ApprovedBy, x.ApprovedAt, x.CalculatedPenalty, x.AppliedPenalty,
                    uploads = sends.Where(s => s.Delivery.ApprovalId == x.Id).Take(10).Select(Submission),
                    current = source.Finals.Any(f => f.Approval?.Id == x.Id)
                }));
            case "results.penalty":
                if (source.Finals.Count == 0) { throw new ControlException(ControlErrors.Blocked, "Complete and stop the FIS race to calculate its penalty."); }
                return query.Answer(source.Finals.Select(x => new
                {
                    x.Race.FirstList.Plan.Gender, x.PenaltyUnavailableReason,
                    penalty = x.Penalty is { } p ? new
                    {
                        p.FValue, p.MaximumPoints, p.Rules, classified = p.BestClassified.Select(Selection),
                        started = p.BestStarted.Select(Selection), p.SumA, p.SumB, p.SumC, p.Calculated, p.Applied, p.DoubleMinimum
                    } : null
                }));
        }
        var missing = reading.MissingRuns();
        if (reading.IsLive)
        {
            var active = reading.Runs.Single(x => x.List.Id == reading.ActiveList);
            var places = await reading.RankingAsync(active, decoders);
            return query.Page(places.Select(Placing),
                new { competition = c.Id, active.List.Plan.RunNumber, provisional = true, missing });
        }
        if (c.Values.RaceType == RaceType.Club)
        {
            return query.Page(ClassResultsBuilder.Build(source).SelectMany(group => group.Rows.Select(x => new
            {
                group.Class, x.Rank, x.Bib, x.CompetitorId, x.Athlete.Surname, x.Athlete.FirstName, x.RunTimes, x.TotalHundredths,
                time = TimingTime.Format(x.TotalHundredths), x.Difference, x.Status, x.Outcome, x.OutcomeRun
            })), new
            {
                competition = c.Id, provisional = !ClassResultsBuilder.IsComplete(source) || reading.Runs.Any(x => x.List.SourceNeedsRebuild),
                missing, rebuild = reading.Runs.Where(x => x.List.SourceNeedsRebuild).Select(x => x.List.Id)
            });
        }
        return query.Page(source.Finals.SelectMany(final => final.Race.Rows.Select(x => new
        {
            final.Race.FirstList.Plan.Gender, x.Rank, x.Entry.Bib, x.Entry.Entrant.CompetitorId, x.Entry.Entrant.Athlete.Surname, x.Entry.Entrant.Athlete.FirstName,
            x.Status, x.StatusRun, x.Run1Hundredths, x.Run2Hundredths, x.TotalHundredths, time = TimingTime.Format(x.TotalHundredths),
            racePoints = final.Penalty is { } p && p.RacePoints.TryGetValue(x.Entry.Bib, out var points) ? (decimal?)points : null
        })), new
        {
            competition = c.Id, provisional = source.Finals.Count == 0 || source.Finals.Any(f => !f.Approved),
            missing, blockers = Blockers(reading), training = reading.Runs.Any(x => TimingReplay.UsesTraining(x.Source))
        });
    }

    private static object Submission(FisSendRecord send) => new
    {
        send.RequestId, send.Started, send.Delivery.Test, send.Delivery.Scenario, send.Delivery.Digest,
        state = send.Last is RequestEvent.SendStarted or RequestEvent.OutcomeUnknown ? "unresolved" :
            send.Last == RequestEvent.Reconciled ? "reconciled" : send.Result?.Failure is null ? "received" : "refused",
        submission = send.Result?.SubmissionId, summary = send.Result?.Summary, failure = send.Result?.Failure
    };

    private static object Selection(PenaltySelection x) =>
        new { x.Competitor.Bib, x.Competitor.ListedPoints, x.UsedPoints, x.RacePoints, x.SubstitutedMaximum };

    private static IEnumerable<object> Blockers(RaceReading reading, string? field = null) =>
        reading.Blockers(field).Select(x => new
        {
            list = x.List.Id, x.List.Plan.Gender, x.Blocker.Run, isBlocked = true, x.Blocker.HasNoStarters,
            x.Blocker.IncompleteBibs, x.Blocker.Observations, x.Blocker.CaptureIssue
        });

    private async Task<ControlReply> ReportAsync(ReadQuery query, RaceReading reading, CancellationToken ct)
    {
        var race = reading.Race;
        var saved = race.TimingReport;
        if (query.Name == "report.files")
        {
            var sends = await workspace.ReadFisSendsAsync(race.Competition.Id, ct);
            return query.Answer(race.TimingReportFiles.Select(x => new
            {
                x.File.Id, x.File.Revision, x.File.DraftRevision, x.File.XmlFileName, x.File.ApprovedAt, x.File.ApprovedBy,
                uploads = sends.Where(s => s.Delivery.ApprovalId == x.File.Id).Take(10).Select(Submission),
                submission = x.Submission is { } s ? new { s.Status, s.At } : null
            }));
        }
        if (query.Name == "report.missing")
        {
            var field = saved?.Values.Header.Gender;
            var settings = reports?.Settings();
            query.Basis = ReportBasis(query.Basis, settings);
            var reportRuns = reading.Runs.Where(x => field switch
            {
                "M" => x.List.Plan.Gender == Gender.Male,
                "W" or "L" => x.List.Plan.Gender == Gender.Female,
                _ => true
            }).ToArray();
            var sources = reportRuns.Select(x => x.Source).ToArray();
            return query.Answer(new
            {
                reading.IsLive, missingRuns = reading.MissingRuns(field), blockers = Blockers(reading, field),
                fis = race.Competition.Values.RaceType == RaceType.Fis,
                training = sources.Any(TimingReplay.UsesTraining),
                refresh = saved is null || ReportPreparation.RefreshMetadata(race.Series, race.Competition, saved.Values,
                    settings ?? saved.Values.Defaults, reading.IsLive ? saved.Values.SourceFingerprint : TimingReportProjection.Fingerprint(sources)).Stale
                    || ReportEvidence.HasStaleCapture(saved.Values, reportRuns, race.SupportingClocks, decoders),
                fields = saved is null ? ["Save the timing report draft first."] : TimingReportXml.Validate(saved.Values)
            });
        }
        if (saved is null) { return query.Answer(new { saved = false }); }
        var draft = saved.Values;
        var devices = draft.Defaults;
        return query.Answer(new
        {
            saved = true, saved.Revision, saved.SavedAt, saved.Operator, draft.Header,
            technicalDelegate = Official(draft.TechnicalDelegate), chiefOfTiming = Official(devices.ChiefOfTiming),
            timekeeper = Official(devices.Timekeeper), devices.TimerA, devices.TimerB, devices.TimerStartA, devices.TimerStartB,
            devices.StartDevice, devices.StartClock, devices.FinishCellsA, devices.FinishCellsB, devices.ConnectionA, devices.ConnectionB,
            devices.Voice, draft.Sync, draft.HandSync, draft.SyncCheckA, draft.SyncCheckB, draft.SyncCheckAStart, draft.SyncCheckBStart,
            draft.Runs, draft.Associations, draft.Reviewed, draft.CertifyFis
        });
    }

    private static object Official(TimingReportPerson person) => new { surname = person.LastName, person.FirstName, person.Nation, person.Number };
}
