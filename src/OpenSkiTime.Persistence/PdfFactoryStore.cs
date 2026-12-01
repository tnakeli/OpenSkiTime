using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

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
        await using var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadOnly));
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='PdfFactory'";
        if ((long)(await command.ExecuteScalarAsync(ct))! == 0) { return new(new(), []); }
        command.CommandText = "SELECT Id, Json FROM PdfFactory ORDER BY Id";
        await using var reader = await command.ExecuteReaderAsync(ct);
        EventPrintProfile profile = new();
        var reports = new List<GeneratedPdf>();
        var live = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetString(0) == "profile") { profile = StoredJson.Read<EventPrintProfile>(reader.GetString(1), "PDF print profile"); }
            else if (reader.GetString(0).StartsWith("live/", StringComparison.Ordinal))
            {
                if (StoredJson.Read<PdfLiveChoice>(reader.GetString(1), "PDF live selection").Enabled)
                { live.Add(reader.GetString(0)[5..]); }
            }
            else { reports.Add(StoredJson.Read<GeneratedPdf>(reader.GetString(1), "PDF generation metadata")); }
        }
        return new(profile, reports.ToArray()) { LiveReports = live.ToArray() };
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
    public Task SetPdfLiveAsync(string reportId, bool enabled, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        // Older PDF Factory readers expect every non-profile value to deserialize as a receipt.
        var key = "live/" + reportId;
        var value = new { ReportId = key, FileName = "", GeneratedAt = default(DateTimeOffset), SourceVersion = "", PdfHash = "", Enabled = enabled };
        return SavePdfSettingAsync(key, JsonSerializer.Serialize(value), ct);
    }
    private async Task SavePdfSettingAsync(string id, string json, CancellationToken ct)
    {
        CheckOpen();
        await using var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadWrite));
        await connection.OpenAsync(ct);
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
        command.CommandText = "INSERT INTO PdfFactory (Id, Json) VALUES ($id, $json) ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", json);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
