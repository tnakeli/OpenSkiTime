using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IPdfFactoryStore
{
    private sealed record PdfLiveChoice(bool Enabled);

    // Optional extension table, created on the first PDF settings save; a file is valid with or without it.
    internal const string PdfFactorySchema = "CREATE TABLE IF NOT EXISTS PdfFactory (Id TEXT PRIMARY KEY NOT NULL, Json TEXT NOT NULL)";
    // Optional extension, read without DDL. Older supported files are unchanged on open.
    public async Task<PdfFactorySettings> ReadPdfFactoryAsync(CancellationToken ct = default)
    {
        CheckOpen();
        // Idle trigger for bytes of PDFs removed during capture; never fails the read.
        await TryReclaimOrphanedCustomDataAsync(ct);
        await using var connection = await OpenPdfConnectionAsync(SqliteOpenMode.ReadOnly, ct);
        await using var command = connection.CreateCommand();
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
    public Task SavePrintProfileAsync(EventPrintProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        return SavePdfSettingAsync("profile", JsonSerializer.Serialize(profile), ct);
    }
    public Task SaveGeneratedPdfAsync(GeneratedPdf report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return SavePdfSettingAsync("report/" + report.ReportId, JsonSerializer.Serialize(report), ct);
    }
    public Task SetPdfLiveAsync(string reportId, bool enabled, string? expectedSha256 = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        // Older PDF Factory readers expect every non-profile value to deserialize as a receipt.
        var key = "live/" + reportId;
        var value = new { ReportId = key, FileName = "", GeneratedAt = default(DateTimeOffset), SourceVersion = "", PdfHash = "", Enabled = enabled };
        return SavePdfSettingAsync(key, JsonSerializer.Serialize(value), ct, CustomPdfInfo.TryParseReportId(reportId, out _) ? reportId : null, enabled ? expectedSha256 : null);
    }
    private async Task SavePdfSettingAsync(string id, string json, CancellationToken ct, string? requiredKey = null, string? expectedSha256 = null)
    {
        CheckOpen();
        using var lease = EnterChange(RaceChange.PdfSettings);
        try
        {
            await using var connection = await OpenPdfConnectionAsync(SqliteOpenMode.ReadWrite, ct);
            await SavePdfSettingCoreAsync(connection, id, json, requiredKey, expectedSha256, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }
    private static async Task SavePdfSettingCoreAsync(SqliteConnection connection, string id, string json, string? requiredKey, string? expectedSha256, CancellationToken ct)
    {
        await using (var durability = connection.CreateCommand())
        {
            durability.CommandText = "PRAGMA synchronous=FULL";
            await durability.ExecuteNonQueryAsync(ct);
        }
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Explicit profile/report save opts into the optional extension; never upgrades race schema.
        command.CommandText = PdfFactorySchema;
        await command.ExecuteNonQueryAsync(ct);
        if (requiredKey is not null)
        {
            // A Live choice for a custom PDF that was removed or replaced in the meantime must fail, not leave an orphan row or
            // select bytes the operator never saw.
            command.CommandText = "SELECT Json FROM PdfFactory WHERE Id=$required";
            command.Parameters.AddWithValue("$required", requiredKey);
            var storedJson = await command.ExecuteScalarAsync(ct) as string;
            if (storedJson is null)
            { throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list."); }
            if (expectedSha256 is not null
                && !string.Equals(StoredJson.Read<StoredCustomPdf>(storedJson, "custom PDF metadata").PdfHash, expectedSha256, StringComparison.Ordinal))
            { throw new DomainValidationException("This custom PDF was replaced in the meantime. Review the current PDF in PDF Factory, then tick Live again."); }
            command.Parameters.Clear();
        }
        command.CommandText = "INSERT INTO PdfFactory (Id, Json) VALUES ($id, $json) ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", json);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
