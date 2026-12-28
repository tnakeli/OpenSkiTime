using System.Security.Cryptography;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    // Include the complete committed timing behind a review, even for changes that did not alter a bib or rank.
    // Never hash the raw journal on the live read path or accept a provisional basis for an official result.
    private static ReadBasis ResultsBasis(ReadBasis basis, RaceReading reading) => reading.IsLive ? basis :
        basis with { Evidence = ReadQuery.Digest(new { basis.Evidence, timing = TimingReportProjection.Fingerprint(reading.Race.Timing) }) };

    internal async Task<PreparedChange> PrepareResultsAsync(Guid instance, ControlCommand command, CommandArguments args,
        FisPointsList? loaded, ControlSubmissions? submissions, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        const RaceParts parts = RaceParts.Timing | RaceParts.Reports;
        var reading = await workspace.ReadRaceViewAsync(id, parts, decoders, ct);
        var race = reading.Race;
        var basis = ResultsBasis(RaceBasis(new(instance, generation, null, null), reading, id, parts), reading);
        if (ReadQuery.Resolve(race.Series, name).Id != id || ReadQuery.Digest(basis) != args.Text("basis"))
        { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, race.Series.Id, id);
        var edit = new OpenEdit(EditorKind.RaceInformation, Competition: id);
        if (command.Name is "results.export" or "results.replace")
        {
            var revision = args.Number("revision")!.Value;
            var saved = race.ResultFiles.SingleOrDefault(x => x.Revision == revision)
                ?? throw CommandArguments.Invalid("Choose a saved XML revision from results.files.");
            return await PrepareExportAsync(target, edit, command, args, saved.Id, saved.XmlFileName, saved.Xml, null, ct);
        }

        var live = command.Name == "results.send";
        var test = command.Name == "results.test";
        var request = ResultPreparation.Prepare(reading, loaded, workspace.Session.Operator, live);
        var upload = test || live ? new PreparedUpload(submissions ??
            throw new ControlException(ControlErrors.Blocked, "FIS uploads are unavailable."),
            test ? Enum.Parse<FisUploadTestScenario>(args.Text("scenario")!) : null) : null;
        var digest = Convert.ToHexString(SHA256.HashData(request.Xml));
        var title = live ? $"Send results to FIS, {race.Competition.Values.ShortLabel}" : test ? "Test results at FIS" : "Create results XML";
        var detail = $"{race.Competition.Values.Name} · {request.XmlFileName} · codex {race.Competition.Values.FisCode} · " +
            $"penalty {request.AppliedPenalty:0.00} · SHA-256 {digest}";
        return new(target, command.Risk, title, detail,
            ReadQuery.Digest(new { basis, command.Name, request, upload?.Scenario }), edit,
            (context, token) => workspace.ApproveResultAsync(request, context, token)) { Upload = upload };
    }

    private async Task<PreparedChange> PrepareExportAsync(CommandTarget target, OpenEdit edit, ControlCommand command,
        CommandArguments args, Guid approval, string name, byte[] xml, ReportReview? review, CancellationToken ct, string? description = null)
    {
        FilePreview file;
        try { file = await Files.PreviewAsync(args.Text("path")!, ControlFileKind.Results, source: false, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Check access to the selected XML file."); }
        if (file.Exists != command.Name.EndsWith(".replace", StringComparison.Ordinal))
        { throw new ControlException(ControlErrors.Blocked, file.Exists ? $"Use {command.Area}.replace to review the existing file." : $"Use {command.Area}.export for a new file."); }
        var digest = Convert.ToHexString(SHA256.HashData(xml));
        var title = $"{(file.Exists ? "Replace" : "Export")} {(review is null ? "results" : "timing report")} XML";
        var summary = $"{file.Path} · {name} · revision {args.Number("revision")} · SHA-256 {digest}" +
            (file.Exists ? $" · replacing SHA-256 {file.ContentHash}" : "") + (description is null ? "" : "\n" + description);
        return new(target, command.Risk, title, summary, ReadQuery.Digest(new { target, approval, file, digest, review }), edit,
            async (_, token) =>
            {
                if (workspace.Session.Generation != target.Generation) { throw new SeriesConflictException(); }
                await Files.WriteAsync(file, xml, token);
            });
    }
}
