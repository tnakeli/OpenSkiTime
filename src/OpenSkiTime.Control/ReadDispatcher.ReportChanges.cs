using System.Security.Cryptography;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private const RaceParts ReportParts = RaceParts.Reports | RaceParts.Timing | RaceParts.SupportingClocks;

    private static ReadBasis ReportBasis(ReadBasis basis, TimingReportDefaults? settings) =>
        basis with { Evidence = ReadQuery.Digest(new { basis.Evidence, settings }) };

    private static RunReportData[] ReportRuns(RaceReading reading)
    {
        var field = reading.Race.Competition.Values.Calendar?.Gender;
        var runs = reading.Runs.Where(x => field switch
        {
            "M" => x.List.Plan.Gender == Gender.Male,
            "W" or "L" => x.List.Plan.Gender == Gender.Female,
            _ => true
        }).ToArray();
        if (runs.GroupBy(x => x.List.Plan.RunNumber).Any(g => g.Count() > 1))
        { throw CommandArguments.Invalid("Choose the competition's FIS field before preparing the report."); }
        return runs;
    }

    internal async Task<PreparedChange> PrepareReportAsync(Guid instance, ControlCommand command, CommandArguments args,
        ControlSubmissions? submissions, CancellationToken ct)
    {
        var service = Reports;
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var reading = await workspace.ReadRaceViewAsync(id, ReportParts, decoders, ct);
        var race = reading.Race;
        var settings = service.Settings();
        var basis = ReportBasis(ResultsBasis(RaceBasis(new(instance, generation, null, null), reading, id, ReportParts), reading), settings);
        if (ReadQuery.Resolve(race.Series, name).Id != id || ReadQuery.Digest(basis) != args.Text("basis"))
        { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, race.Series.Id, id);
        var edit = new OpenEdit(EditorKind.TimingReport, Competition: id);
        var runs = ReportRuns(reading);
        var sources = runs.Select(x => x.Source).ToArray();
        var saved = race.TimingReport;
        var (refreshed, stale) = ReportPreparation.Refresh(race.Series, race.Competition, saved, sources, settings, decoders, runs);
        PreparedChange Save(Func<ChangeOrigin, TimingReportDraft> draft) =>
            new(target, command.Risk, command.Summary, race.Competition.Values.Name, ReadQuery.Digest(basis), edit,
                (context, token) => workspace.SaveTimingReportAsync(draft(context.Origin) with { Reviewed = false, CertifyFis = false },
                    race.Series.Revision, command.Name, context, token));
        if (command.Name == "report.refresh")
        {
            var updated = ReportEvidence.Refresh(refreshed, runs, race.SupportingClocks, decoders);
            return Save(_ => updated);
        }
        stale |= saved is not null && ReportEvidence.HasStaleCapture(saved.Values, runs, race.SupportingClocks, decoders);
        if (saved is null || stale && (!reading.IsLive || command.Name is not ("report.time" or "report.edit" or "report.replacement" or "report.apply")))
        { throw new ControlException(ControlErrors.Blocked, "Use report.refresh to update the draft and check the new times and equipment."); }
        var draft = saved.Values;
        if (command.Name == "report.apply")
        {
            var coordinator = changes?.Invoke() ?? throw ReadQuery.Conflict();
            var preview = coordinator.LookupResult<ReportMatches>(args, id);
            var proposed = await preview.SelectAsync(args, Files, basis, draft, ct);
            return Save(origin => ReportMatches.Apply(draft, proposed, origin));
        }
        if (command.Name == "report.time") { return Save(PrepareReportTime(draft, runs, args)); }
        if (command.Name is "report.edit" or "report.replacement")
        {
            var updated = EditReport(draft, runs, command.Name, args);
            return Save(_ => updated);
        }
        if (race.Competition.Values.RaceType != RaceType.Fis)
        { throw new ControlException(ControlErrors.Blocked, "Club races have a timing report PDF only."); }
        if (reading.IsLive)
        { throw new ControlException(ControlErrors.Blocked, "Stop capture before certifying or exporting the timing report."); }
        if (command.Name is "report.export" or "report.replace")
        {
            var file = race.TimingReportFiles.SingleOrDefault(x => x.File.Revision == args.Number("revision"))?.File;
            if (file is null || file.DraftRevision != saved.Revision || !draft.Reviewed || !draft.CertifyFis)
            { throw new ControlException(ControlErrors.Blocked, "Use report.create and choose the XML revision of this certified draft."); }
            var bound = new ReportReview(saved.Revision, ReportReview.Digest(draft), Convert.ToHexString(SHA256.HashData(file.Xml)));
            return await PrepareExportAsync(target, edit, command, args, file.Id, file.XmlFileName, file.Xml, bound, ct, bound.Describe(draft));
        }
        if (command.Name is not ("report.create" or "report.test" or "report.send"))
        { throw CommandArguments.Invalid("Unknown report action."); }
        if (reading.MissingRuns(draft.Header.Gender).Length != 0 || reading.Blockers(draft.Header.Gender).Any() ||
            sources.Any(TimingReplay.UsesTraining))
        { throw new ControlException(ControlErrors.Blocked, "Complete all runs using official timing. Check report.missing."); }

        var review = ReportReview.Prepare(saved, service.Version);
        var test = command.Name == "report.test";
        var live = command.Name == "report.send";
        var upload = test || live ? new PreparedUpload(submissions ??
            throw new ControlException(ControlErrors.Blocked, "FIS uploads are unavailable."),
            test ? Enum.Parse<FisUploadTestScenario>(args.Text("scenario")!) : null) : null;
        var action = live ? "send to FIS for storage and processing" : test ? $"test at FIS ({upload!.Scenario})" : "create XML";
        var title = $"Certify timing report and {action} · {TimingReportXml.FileName(draft)}";
        var detail = "By approving, I confirm all times against their sources, have reviewed this report and certify that timing and calculations followed FIS rules.\n" +
            review.Describe(draft);
        return new(target, RiskClass.ApprovalAlways, title, detail,
            ReadQuery.Digest(new { basis, command.Name, review, service.Version, upload?.Scenario }), edit,
            (context, token) => workspace.ApproveTimingReportAsync(new(id, saved.Revision, race.Series.Revision, context.Operator,
                context.Target?.ApprovedAt ?? throw new SeriesConflictException(), service.Version, review), context, token))
        { Upload = upload };
    }

    private static Func<ChangeOrigin, TimingReportDraft> PrepareReportTime(TimingReportDraft draft,
        RunReportData[] runs, CommandArguments args)
    {
        var field = args.Text("field");
        var time = args.Text("time");
        if ((time is null) != (args.Flag("clear") == true)) { throw CommandArguments.Invalid("Give a time or clear the field."); }
        var run = args.Number("run"); var bib = args.Number("bib");
        var date = draft.Header.Date;
        var sample = field is "BStart" or "BFinish" or "HandStart" or "HandFinish";
        var channel = field is "BFinish" or "HandFinish" ? 1 : 0;
        var role = field switch { "HandStart" => TimingReportImageRole.HandStart, "HandFinish" => TimingReportImageRole.HandFinish, _ => TimingReportImageRole.B };
        if (sample)
        {
            var data = runs.SingleOrDefault(x => x.List.Plan.RunNumber == run);
            var result = data?.Timing.Results.SingleOrDefault(x => x.Bib == bib)
                ?? throw CommandArguments.Invalid("Choose a run and a bib in that run.");
            var key = channel == 0 ? result.StartKey : result.FinishKey;
            if (key is not null && data!.Timing.Observations.FirstOrDefault(x => x.Observation.Key == key)?.Observation.DeviceTicks is { } ticks)
            { date = DateOnly.FromDateTime(new DateTime(ticks)); }
        }
        else if (run is not null || bib is not null) { throw CommandArguments.Invalid("Omit run and bib for synchronization."); }
        var parsed = ReportPreparation.Read(time ?? "", null, date, run ?? 0, bib ?? 0);
        return origin =>
        {
            var stamp = parsed is null ? null : ReportTimes.Agent(parsed, origin);
            if (!sample)
            {
                return field switch
                {
                    "Sync" => draft with { Sync = stamp }, "HandSync" => draft with { HandSync = stamp },
                    "SyncCheckA" => draft with { SyncCheckA = stamp }, "SyncCheckB" => draft with { SyncCheckB = stamp },
                    "SyncCheckAStart" => draft with { SyncCheckAStart = stamp }, "SyncCheckBStart" => draft with { SyncCheckBStart = stamp },
                    _ => throw CommandArguments.Invalid("Choose a synchronization field.")
                };
            }
            var times = draft.Associations.Where(x => x.Run != run || x.Bib != bib || x.Role != role || x.Channel != channel).ToList();
            if (stamp is not null) { times.Add(new(run!.Value, bib!.Value, channel, role, stamp)); }
            return ReportTimes.WithAssociations(draft, times.ToArray());
        };
    }

    private static TimingReportDraft EditReport(TimingReportDraft draft, RunReportData[] runs, string name, CommandArguments args)
    {
        var number = args.Number("run");
        var clear = args.Flag("clear") == true;
        if (args.Number("level") is { } level)
        { draft = draft with { Header = draft.Header with { TimingLevel = level, TimingLevelFromCategory = false } }; }
        if (number is null && args.Number("level") is not null && args.Text("comment") is null && !clear) { return draft; }
        var run = draft.Runs.SingleOrDefault(x => x.Run == number) ?? throw CommandArguments.Invalid("Choose a run.");
        TimingReportRun updated;
        if (name == "report.edit")
        {
            if ((args.Text("comment") is null) != clear) { throw CommandArguments.Invalid("Give a comment or clear it."); }
            updated = run with { Comment = args.Text("comment") ?? "" };
        }
        else
        {
            var bib = args.Number("bib")!.Value;
            if (!runs.Single(x => x.List.Plan.RunNumber == number).Timing.Results.Any(x => x.Bib == bib))
            { throw CommandArguments.Invalid("Choose a bib in this run."); }
            var list = run.MissedA.Where(x => x.Bib != bib).ToList();
            if (clear)
            {
                if (list.Count == run.MissedA.Length || args.Text("source") is not null || args.Text("reason") is not null)
                { throw CommandArguments.Invalid("To remove a replacement, give only its run and bib."); }
            }
            else if (args.Text("reason") is { } reason && args.Text("source") is { } source) { list.Add(new(bib, reason, source)); }
            else { throw CommandArguments.Invalid("Give the reason and the replacement source."); }
            updated = run with { MissedA = list.ToArray(), AllResultsA = list.Count == 0 };
        }
        return draft with { Runs = draft.Runs.Select(x => x.Run == number ? updated : x).ToArray() };
    }
}
