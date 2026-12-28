using System.Globalization;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private IPdfOutput Printer => pdf ?? throw new ControlException(ControlErrors.Blocked, "PDF rendering is unavailable.");

    private PdfReportSource ReportSource(RaceReading reading)
    {
        var race = reading.Race;
        return reading.IsLive ? new(race.FilePath, race.Series, race.Competition, race.Desk, race.PdfSettings,
            reading.Runs, [], race.Information, race.TimingReport) : new PdfReportSourceBuilder(decoders).Build(race);
    }

    private async Task<(PdfReportSource Source, ReadBasis Basis)> PdfDataAsync(Guid instance, CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        PdfReportSource source;
        ReadBasis basis;
        if (args.Text("competition") is { } name)
        {
            var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
            const RaceParts parts = RaceParts.Timing | RaceParts.Reports;
            var reading = await workspace.ReadRaceViewAsync(id, parts, decoders, ct);
            if (ReadQuery.Resolve(reading.Race.Series, name).Id != id) { throw ReadQuery.Conflict(); }
            basis = RaceBasis(new(instance, generation, null, null), reading, id, parts);
            source = ReportSource(reading);
        }
        else
        {
            var view = await workspace.ReadOverviewAsync(includePdfSettings: true, ct: ct);
            basis = new(instance, generation, view.Series.Id, view.Series.Revision);
            source = new(workspace.FilePath!, view.Series, null, view.Desk, view.PdfSettings!, [], [], null, null);
        }
        basis = PdfBasis(basis, source);
        if (ReadQuery.Digest(basis) != args.Text("basis") || workspace.Session.Generation != generation)
        { throw ReadQuery.Conflict(); }
        return (source, basis);
    }

    internal async Task<PreparedChange> PreparePdfAsync(Guid instance, ControlCommand command, CommandArguments args, CancellationToken ct)
    {
        try
        {
            if (command.Name is "pdf.eet" or "pdf.eet-draft") { return await PrepareEetSheetAsync(instance, command, args, ct); }
            var (source, basis) = await PdfDataAsync(instance, args, ct);
            var target = new CommandTarget(basis.Generation, source.Series.Id, basis.Competition);
            var edit = new OpenEdit(EditorKind.Pdf, Competition: basis.Competition);
            var settings = source.Settings;
            var file = source.FilePath;
            var label = source.Competition?.Values.ShortLabel ?? source.Series.Values.Name;
            var id = args.Text("report");
            var document = settings.CustomPdfs.SingleOrDefault(x => x.ReportId == id &&
                (x.CompetitionId is null || x.CompetitionId == basis.Competition));
            var descriptor = ReportCatalog.GetAvailableReports(source).SingleOrDefault(x => x.Id == id);
            var live = id is not null && settings.LiveReports.Contains(id);
            var before = new PdfExpectation(source.Series.Revision, id ?? "profile", live, document,
                settings.Reports.SingleOrDefault(x => x.ReportId == id),
                id is null ? PdfExpectation.ProfileVersion(settings.Profile) : null);
            FilePreview? input = null;
            PreparedChange Plan(string title, string preview, Func<CommandContext, CancellationToken, Task> save) =>
                new(target, command.Risk, title, preview, ReadQuery.Digest(new { basis, command.Name, input }), edit,
                    async (context, token) =>
                    {
                        if (input is not null) { await Files.RecheckAsync(input, token); }
                        await save(context with { ExpectedPdf = before }, token);
                    });

            if (command.Name is "pdf.profile" or "pdf.preview")
            {
                var profile = settings.Profile;
                if (args.Text("background") is { } background)
                {
                    if (background == "remove") { profile = profile with { TemplateName = null, TemplatePdf = null }; }
                    else
                    {
                        input = await Files.PreviewAsync(background, ControlFileKind.Pdf, source: true, ct);
                        var bytes = await Files.ReadAsync(input, 20_000_000, ct);
                        try { Printer.CheckTemplate(bytes); }
                        catch (Exception ex) when (ex is not (OutOfMemoryException or ControlException))
                        { throw CommandArguments.Invalid("Choose an unencrypted A4 PDF background up to 20 MB."); }
                        profile = profile with { TemplateName = Path.GetFileName(input.Path), TemplatePdf = bytes };
                    }
                }
                decimal Margin(string name, decimal current) => args.Text(name) is not { } text ? current :
                    decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                        ? value : throw CommandArguments.Invalid("Give margins in millimetres using a decimal point.");
                profile = profile with
                {
                    TopMm = Margin("top", profile.TopMm), BottomMm = Margin("bottom", profile.BottomMm),
                    LeftMm = Margin("left", profile.LeftMm), RightMm = Margin("right", profile.RightMm),
                    ShowCodesInNonFisReports = args.Flag("show_codes") ?? profile.ShowCodesInNonFisReports
                };
                profile.Validate();
                if (command.Name == "pdf.preview")
                { return await NewSheetAsync(target, args, () => Printer.Preview(profile), ct); }
                return Plan("Save print profile", label, (context, token) => workspace.SavePrintProfileAsync(profile, context, token));
            }
            if (command.Name == "pdf.forerunners")
            {
                var sheet = ForerunnerTimesSheet.FromRuns(source.Series, source.Competition!, source.Information, source.Runs,
                    workspace.Environment.Clock.GetLocalNow());
                if (!sheet.HasTimes) { throw new ControlException(ControlErrors.Blocked, "Record a forerunner time first."); }
                return await NewSheetAsync(target, args, () => Printer.Print(sheet), ct);
            }
            if (command.Name == "pdf.add" || command.Name == "pdf.replace" && document is not null)
            {
                input = await Files.PreviewAsync(args.Text("path")!, ControlFileKind.Pdf, source: true, ct);
                var bytes = await Files.ReadAsync(input, CustomPdfRules.MaxDocumentBytes, ct);
                CustomPdfRules.ValidatePdf(bytes);
                var name = CustomPdfRules.OriginalFileName(input.Path);
                if (document is null)
                {
                    var title = CustomPdfRules.NormalizeTitle(args.Text("title"));
                    var scope = basis.Competition.HasValue ? CustomPdfScope.Competition : CustomPdfScope.Series;
                    before = before with { Id = CustomPdfInfo.IdPrefix + args.RequestId.ToString("N"), ProfileHash = null };
                    return Plan("Add document", title, (context, token) =>
                        workspace.AddCustomPdfForFileAsync(file, context.RequestId, title, scope, basis.Competition, name, bytes,
                            context.At, context, token));
                }
                return Plan("Replace document and clear Live selection",
                    $"{document.Title} · {document.Scope} · {label} · SHA-256 {document.Sha256}\n{input.Path} · SHA-256 {input.ContentHash}",
                    (context, token) => workspace.ReplaceCustomPdfForFileAsync(file, document.Id, name, bytes, context.At, context, token));
            }
            if (command.Name is "live.publish" or "live.withdraw" && (document is not null || descriptor is not null))
            {
                var enable = command.Name == "live.publish";
                var scope = (document?.CompetitionId ?? descriptor?.CompetitionId) is null ? "whole series" : label;
                var detail = document is null ? $"{descriptor!.DisplayName} · includes future generations" :
                    $"{document.Title} · {document.OriginalFileName} · SHA-256 {document.Sha256}";
                return Plan(enable ? "Publish document on Local and Cloud" : "Withdraw document",
                    $"{source.Series.Values.Name} · {scope}\n{detail}",
                    (context, token) => workspace.SetPdfLiveForFileAsync(file, id!, enable, document?.Sha256, context, token));
            }
            if (document is not null)
            {
                var details = $"{document.Title} · {document.Scope} · {label} · SHA-256 {document.Sha256}";
                if (command.Name == "pdf.remove")
                { return Plan("Remove document and withdraw from Live", details, (context, token) =>
                    workspace.RemoveCustomPdfForFileAsync(file, document.Id, context, token)); }
                if (command.Name == "pdf.rename")
                {
                    var title = CustomPdfRules.NormalizeTitle(args.Text("title"));
                    var change = Plan("Rename document", $"{details}\nNew title · {title}", (context, token) =>
                        workspace.RenameCustomPdfForFileAsync(file, document.Id, title, context.At, context, token));
                    return live ? change with { Risk = RiskClass.Approval, Title = "Rename public document" } : change;
                }
            }
            if (descriptor is not null && command.Name is "pdf.generate" or "pdf.regenerate")
            {
                if (!descriptor.CanGenerate)
                { throw new ControlException(ControlErrors.Blocked, descriptor.UnavailableReason ?? "Report unavailable."); }
                var output = await Files.ReportTargetAsync(file, descriptor.RelativePath, false, ct);
                if (output.Exists != (command.Name == "pdf.regenerate"))
                { throw new ControlException(ControlErrors.Blocked, output.Exists ?
                    "Use pdf.regenerate to review the existing file." : "Use pdf.generate for a new file."); }
                var summary = $"{descriptor.DisplayName} · {label}\n{output.Path}" +
                    (output.Exists ? $" · replacing SHA-256 {output.ContentHash}" : "") +
                    (live ? "\nSelected for automatic Local and Cloud publication." : "");
                var fingerprint = ReadQuery.Digest(new { basis, output, descriptor.Id });
                return new(target, command.Risk, output.Exists ? "Replace report" : "Generate report", summary,
                    fingerprint, edit, (_, _) => throw new InvalidOperationException())
                { Print = new(Printer, Files, source, descriptor, output, before) };
            }
            throw CommandArguments.Invalid("Choose a report or custom document of the required kind from pdf.status.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Check access to the selected PDF and its folder."); }
    }

    private async Task<PreparedChange> NewSheetAsync(CommandTarget target, CommandArguments args, Func<byte[]> generate, CancellationToken ct)
    {
        var file = await Files.PreviewAsync(args.Text("path")!, ControlFileKind.Pdf, source: false, ct);
        if (file.Exists) { throw new ControlException(ControlErrors.Blocked, "Choose a new file for this sheet."); }
        return new(target, RiskClass.Change, "Print PDF", file.Path, ReadQuery.Digest(file), new(EditorKind.Pdf),
            async (_, token) =>
            {
                byte[] bytes;
                try { bytes = await Task.Run(generate, token); }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                { throw new ControlException(ControlErrors.Failed, "Could not render the PDF. Check the print settings."); }
                if (workspace.Session.Generation != target.Generation) { throw new SeriesConflictException(); }
                await Files.WriteAsync(file, bytes, token);
            });
    }
}
