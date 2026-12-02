using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

/// <summary>
/// Custom PDFs live in the optional PdfFactory extension table, so no schema version changes and older supported files open
/// unchanged. Per PDF: <c>custom/{id}</c> holds the metadata, <c>customdata/{id}</c> the exact bytes and <c>live/custom/{id}</c> the
/// Live selection. The rows of one PDF are always written in one transaction.
/// </summary>
internal sealed partial class SqliteSeriesFileSession
{
    private const string CustomDataPrefix = "customdata/";

    // The first five members keep the shape of a generation receipt, which older PDF Factory readers expect of every such row.
    internal sealed record StoredCustomPdf(string ReportId, string FileName, DateTimeOffset GeneratedAt, string SourceVersion, string PdfHash,
        Guid Id, string Title, string Scope, Guid? CompetitionId, long Length, DateTimeOffset AddedAt)
    {
        public static StoredCustomPdf From(CustomPdfInfo info) => new(info.ReportId, info.OriginalFileName, info.UpdatedAt, "custom", info.Sha256,
            info.Id, info.Title, info.Scope.ToString(), info.CompetitionId, info.Length, info.AddedAt);
        public CustomPdfInfo ToInfo()
        {
            if (!Enum.TryParse<CustomPdfScope>(Scope, out var scope) || !Enum.IsDefined(scope) || Id == Guid.Empty
                || ReportId != CustomPdfInfo.IdPrefix + Id.ToString("N") || string.IsNullOrEmpty(Title) || string.IsNullOrEmpty(FileName)
                || !LooksLikeHash(PdfHash) || Length < 0)
            { throw new SeriesFileException("A custom PDF record saved in this event series file is unreadable. Restore a verified backup."); }
            return new(Id, Title, scope, CompetitionId, FileName, Length, PdfHash, AddedAt, GeneratedAt);
        }
        private static bool LooksLikeHash(string hash) => hash.Length == 64 && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    }
    private sealed record StoredCustomData(string ReportId, string FileName, DateTimeOffset GeneratedAt, string SourceVersion, string PdfHash, byte[] Data);

    public async Task AddCustomPdfAsync(CustomPdfInfo info, byte[] bytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(bytes);
        CustomPdfRules.ValidatePdf(bytes);
        CustomPdfRules.ValidateScope(info.Scope, info.CompetitionId);
        if (bytes.LongLength != info.Length || CustomPdfRules.Sha256(bytes) != info.Sha256)
        { throw new DomainValidationException("The PDF changed while it was being added. Choose the file again."); }
        await InPdfTransactionAsync<bool>(async (connection, transaction) =>
        {
            if (await CountAsync(connection, transaction, "SELECT count(*) FROM PdfFactory WHERE Id LIKE 'custom/%'", ct) >= CustomPdfRules.MaxPerSeries)
            { throw new DomainValidationException($"A series holds at most {CustomPdfRules.MaxPerSeries} custom PDFs. Remove one before adding another."); }
            if (await ReadRowAsync(connection, transaction, info.ReportId, ct) is not null)
            { throw new SeriesConflictException(); }
            await UpsertAsync(connection, transaction, info.ReportId, JsonSerializer.Serialize(StoredCustomPdf.From(info)), ct);
            await UpsertAsync(connection, transaction, CustomDataPrefix + info.Id.ToString("N"), JsonSerializer.Serialize(Data(info, bytes)), ct);
            return true;
        }, ct);
    }

    public Task<CustomPdfInfo> RenameCustomPdfAsync(Guid id, string title, DateTimeOffset at, CancellationToken ct = default)
        => InPdfTransactionAsync(async (connection, transaction) =>
        {
            var info = await RequireInfoAsync(connection, transaction, id, ct);
            var updated = info with { Title = title, UpdatedAt = at };
            await UpsertAsync(connection, transaction, info.ReportId, JsonSerializer.Serialize(StoredCustomPdf.From(updated)), ct);
            return updated;
        }, ct);

    public Task<CustomPdfInfo> ReplaceCustomPdfAsync(Guid id, string originalFileName, byte[] bytes, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        CustomPdfRules.ValidatePdf(bytes);
        return InPdfTransactionAsync(async (connection, transaction) =>
        {
            var info = await RequireInfoAsync(connection, transaction, id, ct);
            var updated = info with { OriginalFileName = originalFileName, Length = bytes.LongLength, Sha256 = CustomPdfRules.Sha256(bytes), UpdatedAt = at };
            await UpsertAsync(connection, transaction, info.ReportId, JsonSerializer.Serialize(StoredCustomPdf.From(updated)), ct);
            await UpsertAsync(connection, transaction, CustomDataPrefix + id.ToString("N"), JsonSerializer.Serialize(Data(updated, bytes)), ct);
            return updated;
        }, ct);
    }

    public Task RemoveCustomPdfAsync(Guid id, CancellationToken ct = default)
        => InPdfTransactionAsync<bool>(async (connection, transaction) =>
        {
            var info = await RequireInfoAsync(connection, transaction, id, ct);
            await DeleteCustomRowsAsync(connection, transaction, id, ct);
            return true;
        }, ct);

    public async Task<CustomPdfContent> ReadCustomPdfAsync(Guid id, CancellationToken ct = default)
    {
        CheckOpen();
        await using var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadOnly));
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();
        if (await TableMissingAsync(connection, transaction, ct)) { throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list."); }
        var info = await RequireInfoAsync(connection, transaction, id, ct);
        var json = await ReadRowAsync(connection, transaction, CustomDataPrefix + id.ToString("N"), ct)
            ?? throw new SeriesFileException("The embedded PDF \"" + info.Title + "\" is missing from this series file. Replace it with the original PDF.");
        var data = StoredJson.Read<StoredCustomData>(json, "embedded custom PDF");
        CustomPdfRules.VerifyStored(info, data.Data ?? []);
        return new(info, data.Data!);
    }

    /// <summary>Removes the custom PDFs of a competition that is being deleted, inside the caller's transaction.</summary>
    internal static async Task RemoveCompetitionCustomPdfsAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        var table = await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM sqlite_master WHERE type='table' AND name='PdfFactory'").SingleAsync(ct);
        if (table == 0) { return; }
        var rows = await db.Database.SqlQueryRaw<string>("SELECT Json AS Value FROM PdfFactory WHERE Id LIKE 'custom/%'").ToListAsync(ct);
        foreach (var json in rows)
        {
            var stored = StoredJson.Read<StoredCustomPdf>(json, "custom PDF metadata");
            if (stored.CompetitionId != competitionId) { continue; }
            var n = stored.Id.ToString("N");
            await db.Database.ExecuteSqlRawAsync("DELETE FROM PdfFactory WHERE Id IN ({0}, {1}, {2})", ["custom/" + n, CustomDataPrefix + n, "live/custom/" + n], ct);
        }
    }

    private static StoredCustomData Data(CustomPdfInfo info, byte[] bytes) => new(info.ReportId, info.OriginalFileName, info.UpdatedAt, "custom", info.Sha256, bytes);

    private async Task<T> InPdfTransactionAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(ct);
            await using (var durability = connection.CreateCommand())
            {
                durability.CommandText = "PRAGMA synchronous=FULL";
                await durability.ExecuteNonQueryAsync(ct);
            }
            await using var transaction = connection.BeginTransaction();
            await using (var schema = connection.CreateCommand())
            {
                schema.Transaction = transaction;
                schema.CommandText = PdfFactorySchema;
                await schema.ExecuteNonQueryAsync(ct);
            }
            var result = await action(connection, transaction);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }

    private static async Task<bool> TableMissingAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
        => await CountAsync(connection, transaction, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='PdfFactory'", ct) == 0;

    private static async Task<long> CountAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<string?> ReadRowAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Json FROM PdfFactory WHERE Id=$id";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<CustomPdfInfo> RequireInfoAsync(SqliteConnection connection, SqliteTransaction transaction, Guid id, CancellationToken ct)
    {
        var json = await ReadRowAsync(connection, transaction, CustomPdfInfo.IdPrefix + id.ToString("N"), ct)
            ?? throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list.");
        return StoredJson.Read<StoredCustomPdf>(json, "custom PDF metadata").ToInfo();
    }

    private static async Task UpsertAsync(SqliteConnection connection, SqliteTransaction transaction, string id, string json, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO PdfFactory (Id, Json) VALUES ($id, $json) ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", json);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteCustomRowsAsync(SqliteConnection connection, SqliteTransaction transaction, Guid id, CancellationToken ct)
    {
        var n = id.ToString("N");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM PdfFactory WHERE Id IN ($meta, $data, $live)";
        command.Parameters.AddWithValue("$meta", CustomPdfInfo.IdPrefix + n);
        command.Parameters.AddWithValue("$data", CustomDataPrefix + n);
        command.Parameters.AddWithValue("$live", "live/" + CustomPdfInfo.IdPrefix + n);
        await command.ExecuteNonQueryAsync(ct);
    }
}
