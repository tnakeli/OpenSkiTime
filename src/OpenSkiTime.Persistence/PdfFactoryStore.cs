using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IPdfFactoryStore
{
    private sealed record PdfLiveChoice(bool Enabled);

    // Reserve the ID before exposing the file. The report row itself is written only after the
    // final file has been installed. Recovery can never authorize another file move.
    private Task<bool> RecordRenderingAsync(CommandContext context, PdfWrite proof, DateTimeOffset at, CancellationToken ct)
    {
        if (context.Target is not { } target || target.SeriesId != proof.Series || target.CompetitionId != proof.Competition ||
            context.Command is not ("pdf.generate" or "pdf.regenerate") || proof.Before.Id != proof.Report.ReportId ||
            context.Origin.ConnectionId is null || context.Origin.Channel is not (ChangeChannel.Cli or ChangeChannel.Mcp) ||
            string.IsNullOrEmpty(context.ContentHash) || proof.Operator != context.Operator)
        { throw new SeriesConflictException(); }
        return WriteAsync(async db =>
        {
            if (!await db.Series.AnyAsync(s => s.Id == target.SeriesId, ct)) { throw new SeriesConflictException(); }
            var (connection, transaction) = Raw(db);
            await CheckPdfAsync(new(connection, transaction), proof.Before, true, ct);
            var prior = await FindRequestAsync(connection, transaction, context.RequestId, ct);
            if (target.ApprovedAt is { } approved)
            {
                RequireWaiting(prior, context);
                await AppendEventAsync(db, context, RequestEvent.Approved, approved, null, ct);
            }
            else
            {
                if (prior is not null) { throw new SeriesConflictException(); }
                await InsertReceiptAsync(db, context.Command, context, target.CompetitionId, null, ct);
            }
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ChangeLog (RequestId, Event, At, Operator, Step, Details, Result)
                VALUES ({Key(context.RequestId)}, 'StepDone', {at}, {context.Operator}, 'rendered', json_object(), {JsonSerializer.Serialize(proof)})
                """, ct);
            return true;
        }, ct, scope: SessionScope.Audit);
    }

    private static async Task CheckPdfAsync(PdfRows pdf, PdfExpectation before, bool checkRevision, CancellationToken ct)
    {
        if (checkRevision && await CountAsync(pdf, "SELECT Revision FROM Series", ct) != before.Revision)
        { throw new SeriesConflictException(); }
        if (await TableMissingAsync(pdf, ct))
        {
            if (before.Custom is not null || before.Generated is not null || before.Live ||
                before.ProfileHash is { } hash && hash != PdfExpectation.ProfileVersion(new())) { throw new SeriesConflictException(); }
            return;
        }
        if (before.ProfileHash is { } profile)
        {
            var current = StoredJson.ReadOptional<EventPrintProfile>(await ReadRowAsync(pdf, "profile", ct), "print profile") ?? new();
            if (PdfExpectation.ProfileVersion(current) != profile) { throw new SeriesConflictException(); }
            return;
        }
        var live = StoredJson.ReadOptional<PdfLiveChoice>(await ReadRowAsync(pdf, "live/" + before.Id, ct), "Live selection")?.Enabled == true;
        if (live != before.Live) { throw new SeriesConflictException(); }
        if (CustomPdfInfo.TryParseReportId(before.Id, out _))
        {
            var current = StoredJson.ReadOptional<StoredCustomPdf>(await ReadRowAsync(pdf, before.Id, ct), "custom PDF");
            if (current?.ToInfo() != (before.Custom is null ? null : before.Custom with { Live = false })) { throw new SeriesConflictException(); }
        }
        else if (StoredJson.ReadOptional<GeneratedPdf>(await ReadRowAsync(pdf, "report/" + before.Id, ct), "generated PDF") != before.Generated)
        { throw new SeriesConflictException(); }
    }

    // Optional extension table, created on the first PDF settings save; a file is valid with or without it.
    internal const string PdfFactorySchema = "CREATE TABLE IF NOT EXISTS PdfFactory (Id TEXT PRIMARY KEY NOT NULL, Json TEXT NOT NULL)";
    // Optional extension, read without DDL. Older supported files are unchanged on open.
    public async Task<PdfFactorySettings> ReadPdfFactoryAsync(CancellationToken ct = default)
    {
        CheckOpen();
        // Idle trigger for bytes of PDFs removed during capture; never fails the read.
        await TryReclaimOrphanedCustomDataAsync(ct);
        await using var connection = await OpenPdfConnectionAsync(SqliteOpenMode.ReadOnly, ct);
        return await ReadPdfSettingsAsync(connection, null, ct);
    }

    private static async Task<PdfFactorySettings> ReadPdfSettingsAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='PdfFactory'";
        if ((long)(await command.ExecuteScalarAsync(ct))! == 0) { return new(new(), []); }
        command.CommandText = "SELECT Id, Json FROM PdfFactory WHERE Id NOT LIKE 'customdata/%' ORDER BY Id";
        await using var reader = await command.ExecuteReaderAsync(ct);
        EventPrintProfile profile = new();
        var reports = new List<GeneratedPdf>();
        var live = new List<string>();
        var custom = new List<CustomPdfInfo>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetString(0) == "profile") { profile = StoredJson.Read<EventPrintProfile>(reader.GetString(1), "PDF print profile"); }
            else if (reader.GetString(0).StartsWith("live/", StringComparison.Ordinal))
            {
                if (StoredJson.Read<PdfLiveChoice>(reader.GetString(1), "PDF live selection").Enabled)
                { live.Add(reader.GetString(0)[5..]); }
            }
            else if (reader.GetString(0).StartsWith(CustomPdfInfo.IdPrefix, StringComparison.Ordinal))
            { custom.Add(StoredJson.Read<StoredCustomPdf>(reader.GetString(1), "custom PDF metadata").ToInfo()); }
            else { reports.Add(StoredJson.Read<GeneratedPdf>(reader.GetString(1), "PDF generation metadata")); }
        }
        // A Live row of a custom PDF that no longer exists is ignored, so a removed PDF can never be offered.
        var liveCustom = new HashSet<string>(live.Where(x => x.StartsWith(CustomPdfInfo.IdPrefix, StringComparison.Ordinal)), StringComparer.Ordinal);
        var customPdfs = custom.OrderBy(x => x.AddedAt).ThenBy(x => x.Id)
            .Select(x => liveCustom.Contains(x.ReportId) ? x with { Live = true } : x).ToArray();
        var known = customPdfs.Select(x => x.ReportId).ToHashSet(StringComparer.Ordinal);
        live.RemoveAll(x => x.StartsWith(CustomPdfInfo.IdPrefix, StringComparison.Ordinal) && !known.Contains(x));
        return new(profile, reports.ToArray()) { LiveReports = live.ToArray(), CustomPdfs = customPdfs };
    }
    public Task SavePrintProfileAsync(EventPrintProfile profile, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        return SavePdfSettingAsync("profile", JsonSerializer.Serialize(profile), context, ct);
    }
    public Task SaveGeneratedPdfAsync(GeneratedPdf report, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (context.RenderedPdf is { } proof && (proof.Report != report || proof.Before != context.ExpectedPdf))
        { throw new SeriesConflictException(); }
        return SavePdfSettingAsync("report/" + report.ReportId, JsonSerializer.Serialize(report), context, ct);
    }
    public Task SetPdfLiveAsync(string reportId, bool enabled, string? expectedSha256, CommandContext context, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        // Older PDF Factory readers expect every non-profile value to deserialize as a receipt.
        var key = "live/" + reportId;
        var value = new { ReportId = key, FileName = "", GeneratedAt = default(DateTimeOffset), SourceVersion = "", PdfHash = "", Enabled = enabled };
        return SavePdfSettingAsync(key, JsonSerializer.Serialize(value), context, ct,
            CustomPdfInfo.TryParseReportId(reportId, out _) ? reportId : null, enabled ? expectedSha256 : null);
    }

    private async Task SavePdfSettingAsync(string id, string json, CommandContext context, CancellationToken ct, string? requiredKey = null, string? expectedSha256 = null)
    {
        // The template of a print profile can be a large PDF: what the history tells of it is ready before timing has to wait.
        var history = ForHistory(id, json);
        await ChangePdfAsync(RaceChange.PdfSettings, context, async pdf =>
        {
            if (requiredKey is not null)
            {
                // A Live choice for a custom PDF that was removed or replaced in the meantime must fail, not leave an orphan row or
                // select bytes the operator never saw.
                var storedJson = await ReadRowAsync(pdf, requiredKey, ct)
                    ?? throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list.");
                if (expectedSha256 is not null
                    && !string.Equals(StoredJson.Read<StoredCustomPdf>(storedJson, "custom PDF metadata").PdfHash, expectedSha256, StringComparison.Ordinal))
                { throw new DomainValidationException("This custom PDF was replaced in the meantime. Review the current PDF in PDF Factory, then tick Live again."); }
            }
            await UpsertAsync(pdf, id, json, ct, history);
            return true;
        }, ct);
    }
}
