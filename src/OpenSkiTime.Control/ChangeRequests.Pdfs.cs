using System.Security.Cryptography;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

internal sealed record PreparedPrint(IPdfOutput Printer, ControlFiles Files, PdfReportSource Source,
    PdfReportDescriptor Descriptor, FilePreview File, PdfExpectation Before);

public sealed partial class ChangeRequests
{
    private sealed record PrintWork(Guid RequestId, TaskCompletionSource Done);
    private PrintWork? _printing;

    private static ControlReply PrintIncomplete(Guid id) => Error(id, ControlErrors.Incomplete,
        "Rendered the report but could not confirm the file and its record. Retry the same request ID to register matching output only. Check pdf.status before generating another file.");

    // Both temporary sheets and generated reports can take seconds to render. Reserve the
    // printer and request ID, leaving the dispatcher available for capture commands.
    private async Task WithPrinterAsync(Guid id, Func<Task> render)
    {
        var work = _printing = new(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _admission.Release();
        try { await render(); }
        finally
        {
            await _admission.WaitAsync(CancellationToken.None);
            _printing = null;
            work.Done.TrySetResult();
        }
    }

    private async Task<ControlReply> PrintAsync(PreparedChange change, PreparedPrint print, CommandContext context, CancellationToken ct)
    {
        var id = context.RequestId;
        if (_printing is not null) { return Busy(id); }
        var at = workspace.Environment.Clock.GetLocalNow();
        byte[] bytes = [];
        string version = "";
        try
        {
            await WithPrinterAsync(id, async () =>
            {
                (bytes, version) = await Task.Run(() => print.Printer.Print(print.Source, print.Descriptor, at), ct);
            });
            if (bytes.Length < 100 || !bytes.AsSpan().StartsWith("%PDF-"u8)) { throw new IOException(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return Error(id, ControlErrors.Failed, "Could not render the PDF. Check the print profile and available space."); }

        var reserved = false;
        try
        {
            var target = context.Target!;
            Check(change, target.Generation, false);
            if (_timingWork is not null || _leavingTiming is not null || context.Operator != workspace.Session.Operator ||
                target.ApprovedAt is not null && (!_pending.TryGetValue(id, out var item) || item.Card.Expires <= Now))
            { return Conflict(id); }
            var report = new GeneratedPdf(print.Descriptor.Id, print.Descriptor.RelativePath, at, version,
                Convert.ToHexString(SHA256.HashData(bytes)));
            var series = print.Source.FilePath;
            var files = print.Files;
            if (workspace.FilePath != series ||
                await files.ReportTargetAsync(series, report.FileName, true, ct) != print.File) { return Conflict(id); }

            // Same exclusive lease as the desktop generator. The file hash is checked again inside WriteAsync.
            using var lease = Lease(print.File.Path);
            var proof = new PdfWrite(target.SeriesId, target.CompetitionId, ReadQuery.Digest(series), report, print.Before,
                context.Operator, Now);
            var claim = context with { ExpectedPdf = print.Before, RenderedPdf = proof };
            await workspace.RecordRequestAsync(claim, RequestEvent.StepDone, proof.At, ct: ct);
            reserved = true;
            await files.WriteAsync(print.File, bytes, ct);
            await workspace.SaveGeneratedPdfForFileAsync(series, report, claim, CancellationToken.None);
            return await RecoverAsync(claim) ?? Unknown(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SeriesFileException or
            SeriesConflictException or ControlException or OperationCanceledException or DomainValidationException)
        {
            if (reserved) { return await RecoverAsync(context) ?? PrintIncomplete(id); }
            if (ex is ControlException refused) { return Error(id, refused.Code, refused.Message); }
            if (ex is SeriesConflictException) { return Conflict(id); }
            return Error(id, ControlErrors.Failed, "Check the event file and the report folder and close any open PDF viewer.");
        }
    }

    private static FileStream Lease(string path)
    {
        // A crash can leave an empty lock behind. Never follow a link or delete an
        // unrelated file that happens to have the lock name.
        var file = new FileInfo(path + ".generation.lock");
        if (file.LinkTarget is not null || file.Exists && (file.Length != 0 ||
            (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0))
        { throw new IOException("Unexpected report lock file."); }
        return new(file.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    // Reconstruct only the registration step from the original durable claim. Even after restart,
    // a duplicate never opens the destination for writing and cannot register a newer generation.
    private async Task<ControlReply> FinishPrintedAsync(Guid id, long generation, RequestRecord previous,
        PdfWrite proof, ControlFiles files, CancellationToken ct)
    {
        if (workspace.FilePath is not { } series || ReadQuery.Digest(series) != proof.LocationHash ||
            workspace.Session.Series?.Id != proof.Series || previous.ConnectionId is null ||
            workspace.Session.Edits.Blocking(new(EditorKind.Pdf, Competition: proof.Competition)) is not null)
        { return PrintIncomplete(id); }
        var context = new CommandContext(id, new(ChangeChannel.System, ConnectionId: previous.ConnectionId), proof.Operator, proof.At)
        {
            Command = previous.Command, ContentHash = previous.ContentHash, RenderedPdf = proof, ExpectedPdf = proof.Before,
            Target = new(generation, proof.Series, proof.Competition)
        };
        try
        {
            var output = await files.ReportTargetAsync(series, proof.Report.FileName, false, ct);
            if (output.ContentHash != proof.Report.PdfHash || !output.Exists) { return PrintIncomplete(id); }
            using var lease = Lease(output.Path);
            await using var hold = new FileStream(output.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(await SHA256.HashDataAsync(hold, ct)) != proof.Report.PdfHash) { return PrintIncomplete(id); }
            await workspace.SaveGeneratedPdfForFileAsync(series, proof.Report, context, ct);
            return await RecoverAsync(context) ?? Unknown(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SeriesFileException or
            SeriesConflictException or ControlException or OperationCanceledException or DomainValidationException)
        { return await RecoverAsync(context) ?? PrintIncomplete(id); }
    }
}
