using System.Net;

namespace OpenSkiTime.LiveTiming.Publishing;

public sealed record LivePdfSyncResult(LivePdfStatus[] Reports, string? Error = null, bool Retry = false);

public static class LivePdfSynchronization
{
    public static async Task<LivePdfSyncResult> SyncAsync(LiveDocumentPublisher publisher, LivePdfSelection selection, CancellationToken ct,
        bool removalsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(selection);
        var reports = selection.Reports;
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        var keep = reports.Select(x => x.FileName).ToArray();
        if (reports.Length > LiveDocuments.MaxDocuments)
        {
            return await LimitAsync("Select at most 20 live PDFs for this competition.");
        }

        var documents = new List<LiveDocument>();
        var firstByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var report in removalsOnly ? [] : reports)
        {
            ct.ThrowIfCancellationRequested();
            if (report.Path is null || report.ReceiptHash is null)
            {
                statuses[report.FileName] = report.Embedded ? "Could not prepare this PDF. Replace it or reopen the series." : "Generate this report to share it.";
                continue;
            }
            if (report.Path.Length is 0 or > LiveDocuments.MaxLocalPath || !LiveDocuments.IsId(report.ReceiptHash))
            {
                statuses[report.FileName] = report.Embedded ? "Invalid PDF path or hash. Replace the custom PDF." : "Invalid PDF receipt or path. Regenerate the report.";
                continue;
            }
            try
            {
                await using var file = new FileStream(report.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 4096, useAsync: true);
                var length = file.Length;
                if (length is < 5 or > LiveDocuments.MaxDocumentBytes)
                {
                    statuses[report.FileName] = "PDF size is invalid or exceeds 10 MiB.";
                    continue;
                }
                var content = new byte[(int)length];
                await file.ReadExactlyAsync(content, ct);
                if (file.Length != content.Length)
                {
                    statuses[report.FileName] = report.Embedded ? "PDF changed while being read. Retrying." : "PDF changed while being read. Regenerate the report.";
                    continue;
                }
                if (!LiveDocuments.HasPdfPrefix(content))
                {
                    statuses[report.FileName] = report.Embedded ? "The embedded file is not a PDF. Replace the custom PDF." : "The generated file is not a PDF. Regenerate the report.";
                    continue;
                }
                if (LiveDocuments.Id(content) != report.ReceiptHash)
                {
                    statuses[report.FileName] = report.Embedded ? "The prepared PDF differs from the embedded copy. Replace the custom PDF." : "PDF differs from its generation receipt. Regenerate the report.";
                    continue;
                }
                if (!report.Current)
                {
                    statuses[report.FileName] = "Outdated. Regenerate to update the live copy.";
                    continue;
                }
                // The manifest identifies documents by content hash, so two selected copies cannot both be offered. The first one
                // in selection order is published; the other is named in its status and does not block unrelated PDFs.
                if (firstByHash.TryGetValue(report.ReceiptHash, out var original))
                {
                    statuses[report.FileName] = $"Same content as \"{original}\", which is published instead. Uncheck one of the two copies.";
                    keep = [.. keep.Where(x => x != report.FileName)];
                    continue;
                }
                firstByHash[report.ReceiptHash] = report.Title;
                bytes += content.Length;
                if (bytes > LiveDocuments.MaxSessionBytes) { return await LimitAsync("Selected PDFs exceed the 50 MiB competition limit."); }
                documents.Add(new(report.Title, report.FileName, content, report.UpdatedAt));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { statuses[report.FileName] = report.Embedded ? "The prepared PDF is missing. Reopen PDF Factory to prepare it again." : "Generated PDF is missing. Regenerate the report."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { statuses[report.FileName] = "Could not read the generated PDF. Check the file and permissions."; }
        }

        string[] deferred;
        try
        {
            var result = await publisher.SyncAsync(documents, keep, ct);
            deferred = result.Deferred ?? [];
            foreach (var document in documents)
            {
                statuses[document.FileName] = deferred.Length > 0 && deferred.Contains(document.Id, StringComparer.Ordinal)
                    ? "Waiting for live results to publish first." : "Published";
            }
        }
        catch (LiveDocumentsUnsupportedException)
        { return StatusForAll("Update this live server to publish PDFs."); }
        catch (LiveValidationException ex)
        { return await LimitAsync(ex.Message); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        { return StatusForAll("The live server rejected the PDF upload size. Check its limits."); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            ct.ThrowIfCancellationRequested();
            return StatusForAll("Live server PDF capacity reached. Retrying.", retry: true);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return StatusForAll("PDF publishing failed. Check the live server and connection. Retrying.", retry: true);
        }
        return new([.. statuses.Select(x => new LivePdfStatus(x.Key, x.Value))], Retry: deferred.Length > 0);

        // Apply unchecks even if other selected replacements exceed a limit.
        async Task<LivePdfSyncResult> LimitAsync(string message)
        {
            try { await publisher.SyncAsync([], keep, ct); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                return StatusForAll(message + " Could not synchronize removals. Retrying.", retry: true);
            }
            catch (LiveDocumentsUnsupportedException)
            { return StatusForAll("Update this live server to publish PDFs."); }
            catch (LiveValidationException)
            { return StatusForAll(message + " Could not synchronize removals."); }
            return StatusForAll(message);
        }

        LivePdfSyncResult StatusForAll(string message, bool retry = false) => new([.. reports.Select(x =>
            new LivePdfStatus(x.FileName, statuses.GetValueOrDefault(x.FileName, message)))], message, retry);
    }
}
