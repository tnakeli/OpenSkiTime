using System.Text.Json;
using System.Text.Json.Nodes;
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

    public async Task AddCustomPdfAsync(CustomPdfInfo info, byte[] bytes, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(bytes);
        CustomPdfRules.ValidatePdf(bytes);
        CustomPdfRules.ValidateScope(info.Scope, info.CompetitionId);
        if (bytes.LongLength != info.Length || CustomPdfRules.Sha256(bytes) != info.Sha256)
        { throw new DomainValidationException("The PDF changed while it was being added. Choose the file again."); }
        // Serialize (base64 of up to 10 MiB) before the write transaction opens, so timing capture never waits for it.
        var metaJson = JsonSerializer.Serialize(StoredCustomPdf.From(info));
        var dataJson = JsonSerializer.Serialize(Data(info, bytes));
        await ChangePdfContentAsync(context, async pdf =>
        {
            // The owner is checked in the transaction that inserts the PDF, so a concurrent competition removal cannot orphan it.
            if (info.Scope == CustomPdfScope.Competition && await CountAsync(pdf,
                "SELECT count(*) FROM Competitions WHERE Id=$id COLLATE NOCASE", ct, ("$id", info.CompetitionId!.Value.ToString())) == 0)
            { throw new DomainValidationException("The competition no longer exists in this event series."); }
            if (await CountAsync(pdf, "SELECT count(*) FROM PdfFactory WHERE Id LIKE 'custom/%'", ct) >= CustomPdfRules.MaxPerSeries)
            { throw new DomainValidationException($"A series holds at most {CustomPdfRules.MaxPerSeries} custom PDFs. Remove one before adding another."); }
            if (await ReadRowAsync(pdf, info.ReportId, ct) is not null)
            { throw new SeriesConflictException(); }
            await UpsertAsync(pdf, info.ReportId, metaJson, ct);
            await UpsertAsync(pdf, CustomDataPrefix + info.Id.ToString("N"), dataJson, ct);
            return true;
        }, ct);
    }

    public Task<CustomPdfInfo> RenameCustomPdfAsync(Guid id, string title, DateTimeOffset at, CommandContext context, CancellationToken ct = default)
        => ChangePdfAsync(RaceChange.PdfSettings, context, async pdf =>
        {
            var info = await RequireInfoAsync(pdf, id, ct);
            var updated = info with { Title = title, UpdatedAt = at };
            await UpsertAsync(pdf, info.ReportId, JsonSerializer.Serialize(StoredCustomPdf.From(updated)), ct);
            return updated;
        }, ct);

    /// <summary>
    /// Replaces the bytes and original file name. The Live selection is cleared in the same transaction: new content is never
    /// published without a fresh Live choice, and the next synchronization retracts the old version.
    /// </summary>
    public Task<CustomPdfInfo> ReplaceCustomPdfAsync(Guid id, string originalFileName, byte[] bytes, DateTimeOffset at, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        CustomPdfRules.ValidatePdf(bytes);
        // Hash and serialize before the write transaction opens, so timing capture never waits for this work.
        var hash = CustomPdfRules.Sha256(bytes);
        var dataJson = JsonSerializer.Serialize(new StoredCustomData(CustomPdfInfo.IdPrefix + id.ToString("N"), originalFileName, at, "custom", hash, bytes));
        return ChangePdfContentAsync(context, async pdf =>
        {
            var info = await RequireInfoAsync(pdf, id, ct);
            var updated = info with { OriginalFileName = originalFileName, Length = bytes.LongLength, Sha256 = hash, UpdatedAt = at };
            await UpsertAsync(pdf, info.ReportId, JsonSerializer.Serialize(StoredCustomPdf.From(updated)), ct);
            await UpsertAsync(pdf, CustomDataPrefix + id.ToString("N"), dataJson, ct);
            await DeleteRowAsync(pdf, "live/" + info.ReportId, ct);
            return updated;
        }, ct);
    }

    /// <summary>
    /// Hides the PDF and clears its Live selection in one small transaction, which is safe during timing capture. The large
    /// embedded row is reclaimed afterwards, only while no process captures timing; otherwise it stays hidden (unreadable,
    /// uncounted, unpublished) until the next idle add, replace or remove reclaims it.
    /// </summary>
    public async Task RemoveCustomPdfAsync(Guid id, CommandContext context, CancellationToken ct = default)
    {
        await ChangePdfAsync(RaceChange.PdfSettings, context, async pdf =>
        {
            var info = await RequireInfoAsync(pdf, id, ct);
            await DeleteRowAsync(pdf, info.ReportId, ct);
            await DeleteRowAsync(pdf, "live/" + info.ReportId, ct);
            return true;
        }, ct);
        // The removal is committed and final: the physical cleanup is best-effort and never turns it into a failure, because the
        // caller must still invalidate the live selection. Leftovers stay hidden and are reclaimed by the next idle read or write.
        await TryReclaimOrphanedCustomDataAsync(ct);
    }

    /// <summary>
    /// Reclaims hidden embedded rows when no process captures timing. Never throws (other than cancellation): a busy file, a full
    /// disk or a running capture leave the rows hidden, and a later idle call retries.
    /// </summary>
    internal async Task TryReclaimOrphanedCustomDataAsync(CancellationToken ct)
    {
        try
        {
            if (!await HasOrphanedCustomDataAsync(ct)) { return; }
            FileStream? lease;
            try { lease = EnterChange(RaceChange.CustomPdfContent); }
            catch (SeriesFileException) { return; }
            using (lease)
            {
                // Not a change of the race: the removal of the PDF was saved, with its record, before.
                await WriteAsync(async db =>
                {
                    await ReclaimOrphanedCustomDataAsync(new(db), ct);
                    return true;
                }, ct, scope: SessionScope.Reports);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and (SeriesFileException or DomainValidationException or IOException or UnauthorizedAccessException or SqliteException)) { }
    }

    private async Task<bool> HasOrphanedCustomDataAsync(CancellationToken ct)
    {
        await using var connection = await OpenPdfConnectionAsync(SqliteOpenMode.ReadOnly, ct);
        await using var transaction = connection.BeginTransaction();
        var pdf = new PdfRows(connection, transaction);
        return !await TableMissingAsync(pdf, ct) && await CountAsync(pdf, OrphanSelect, ct) > 0;
    }

    // 'customdata/' is 11 characters, so the id suffix starts at 12.
    private const string OrphanCondition = "Id LIKE 'customdata/%' AND NOT EXISTS (SELECT 1 FROM PdfFactory m WHERE m.Id = 'custom/' || substr(PdfFactory.Id, 12))";
    private const string OrphanSelect = "SELECT count(*) FROM PdfFactory WHERE " + OrphanCondition;

    /// <summary>
    /// Removes hidden embedded rows from a transfer or backup copy and rebuilds it, so removed PDFs never travel with a copy.
    /// The source file is not touched.
    /// </summary>
    internal static async Task ScrubOrphanedCustomDataAsync(string copyPath, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(copyPath, SqliteOpenMode.ReadWrite));
        await connection.OpenAsync(ct);
        await using (var untrusted = connection.CreateCommand())
        {
            untrusted.CommandText = "PRAGMA trusted_schema=OFF";
            await untrusted.ExecuteNonQueryAsync(ct);
        }
        int removed;
        await using (var transaction = connection.BeginTransaction())
        {
            if (await TableMissingAsync(new(connection, transaction), ct)) { return; }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM PdfFactory WHERE " + OrphanCondition;
            removed = await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        if (removed == 0) { return; }
        // Deleted pages still hold the bytes until the file is rebuilt.
        await using var vacuum = connection.CreateCommand();
        vacuum.CommandText = "VACUUM";
        await vacuum.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReclaimOrphanedCustomDataAsync(PdfRows pdf, CancellationToken ct)
    {
        await using var command = pdf.NewCommand();
        command.CommandText = "DELETE FROM PdfFactory WHERE " + OrphanCondition;
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<CustomPdfContent> ReadCustomPdfAsync(Guid id, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var connection = await OpenPdfConnectionAsync(SqliteOpenMode.ReadOnly, ct);
            await using var transaction = connection.BeginTransaction();
            var pdf = new PdfRows(connection, transaction);
            if (await TableMissingAsync(pdf, ct)) { throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list."); }
            var info = await RequireInfoAsync(pdf, id, ct);
            var json = await ReadRowAsync(pdf, CustomDataPrefix + id.ToString("N"), ct)
                ?? throw new SeriesFileException("The embedded PDF \"" + info.Title + "\" is missing from this series file. Replace it with the original PDF.");
            var data = StoredJson.Read<StoredCustomData>(json, "embedded custom PDF");
            CustomPdfRules.VerifyStored(info, data.Data ?? []);
            return new(info, data.Data!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }

    /// <summary>Opens a PDF Factory connection that does not trust schema-defined functions of the file.</summary>
    private async Task<SqliteConnection> OpenPdfConnectionAsync(SqliteOpenMode mode, CancellationToken ct)
    {
        var connection = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, mode));
        try
        {
            await connection.OpenAsync(ct);
            await using var untrusted = connection.CreateCommand();
            untrusted.CommandText = "PRAGMA trusted_schema=OFF";
            await untrusted.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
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
            var pdf = new PdfRows(db);
            foreach (var id in new[] { "custom/" + n, CustomDataPrefix + n, "live/custom/" + n }) { await DeleteRowAsync(pdf, id, ct); }
        }
    }

    private static StoredCustomData Data(CustomPdfInfo info, byte[] bytes) => new(info.ReportId, info.OriginalFileName, info.UpdatedAt, "custom", info.Sha256, bytes);

    /// <summary>
    /// Adding or replacing a PDF writes up to 10 MiB (about 13 MiB of JSON) and commits it durably. That must never queue a raw
    /// timing packet behind it, so these writes need the same idle ownership as the other bulk edits: they are refused, with an
    /// actionable message, while this or another process captures timing in the file. The lease is held until the commit.
    /// </summary>
    private async Task<T> ChangePdfContentAsync<T>(CommandContext context, Func<PdfRows, Task<T>> change, CancellationToken ct)
    {
        FileStream? lease;
        try { lease = EnterChange(RaceChange.CustomPdfContent); }
        catch (SeriesFileException ex)
        { throw new SeriesFileException("Timing is being captured in this event file. Add or replace the custom PDF after leaving the Timing view; renaming, removing and the Live selection stay available.", ex); }
        using (lease)
        {
            return await ChangePdfAsync(RaceChange.CustomPdfContent, context, async pdf =>
            {
                await ReclaimOrphanedCustomDataAsync(pdf, ct);
                return await change(pdf);
            }, ct);
        }
    }

    // The table is an optional extension: the first change that needs it creates it, and nothing of the race schema changes.
    private Task<T> ChangePdfAsync<T>(RaceChange kind, CommandContext context, Func<PdfRows, Task<T>> change, CancellationToken ct)
        => ChangeAsync(kind, context, async db =>
        {
            var pdf = new PdfRows(db);
            await using (var schema = pdf.NewCommand())
            {
                schema.CommandText = PdfFactorySchema;
                await schema.ExecuteNonQueryAsync(ct);
            }
            if (context.ExpectedPdf is { } before) { await CheckPdfAsync(pdf, before, context.RenderedPdf is null, ct); }
            return await change(pdf);
        }, ct);

    /// <summary>The PDF table in one transaction, with the record of the change when the transaction is one.</summary>
    private sealed record PdfRows(SqliteConnection Connection, SqliteTransaction Transaction, ChangeRows? Log = null)
    {
        public PdfRows(SeriesDbContext db) : this(Raw(db).Connection, Raw(db).Transaction, db.Log) { }

        public SqliteCommand NewCommand()
        {
            var command = Connection.CreateCommand();
            command.Transaction = Transaction;
            return command;
        }
    }

    private static async Task<bool> TableMissingAsync(PdfRows pdf, CancellationToken ct)
        => await CountAsync(pdf, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='PdfFactory'", ct) == 0;

    private static async Task<long> CountAsync(PdfRows pdf, string sql, CancellationToken ct, (string Name, object Value)? parameter = null)
    {
        await using var command = pdf.NewCommand();
        command.CommandText = sql;
        if (parameter is { } p) { command.Parameters.AddWithValue(p.Name, p.Value); }
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<string?> ReadRowAsync(PdfRows pdf, string id, CancellationToken ct)
    {
        await using var command = pdf.NewCommand();
        command.CommandText = "SELECT Json FROM PdfFactory WHERE Id=$id";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<CustomPdfInfo> RequireInfoAsync(PdfRows pdf, Guid id, CancellationToken ct)
    {
        var json = await ReadRowAsync(pdf, CustomPdfInfo.IdPrefix + id.ToString("N"), ct)
            ?? throw new DomainValidationException("This custom PDF no longer exists. Reopen PDF Factory to see the current list.");
        return StoredJson.Read<StoredCustomPdf>(json, "custom PDF metadata").ToInfo();
    }

    private static async Task UpsertAsync(PdfRows pdf, string id, string json, CancellationToken ct, string? history = null)
    {
        await LogAsync(pdf, id, json, ct, history);
        await using var command = pdf.NewCommand();
        command.CommandText = "INSERT INTO PdfFactory (Id, Json) VALUES ($id, $json) ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", json);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteRowAsync(PdfRows pdf, string id, CancellationToken ct)
    {
        await LogAsync(pdf, id, null, ct);
        await using var command = pdf.NewCommand();
        command.CommandText = "DELETE FROM PdfFactory WHERE Id=$id";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    // Called before the row is written: the value it has now is the old one. The history never holds the bytes, the title or
    // the file name of a custom PDF: once it is removed, no copy of the event file may tell them. The hash says which it was.
    private static async Task LogAsync(PdfRows pdf, string id, string? next, CancellationToken ct, string? history = null)
    {
        if (pdf.Log is not { } log) { return; }
        if (id.StartsWith(CustomDataPrefix, StringComparison.Ordinal)) { log.HasWritten = true; return; }
        var old = await ReadRowAsync(pdf, id, ct);
        if (old == next) { return; } // The same choice saved again changes nothing.
        var (before, after) = (ForHistory(id, old), history ?? ForHistory(id, next));
        if (before == after) { log.Add("PdfFactory", id, ChangeRows.Changed); } // What changed is not told, but who did it is.
        else { log.AddJson("PdfFactory", id, before, after); }
    }

    private static string? ForHistory(string id, string? json)
    {
        if (json is null || id.StartsWith("report/", StringComparison.Ordinal)) { return json; }
        try
        {
            if (id.StartsWith("live/", StringComparison.Ordinal)) { return JsonSerializer.Serialize(StoredJson.Read<PdfLiveChoice>(json, "PDF live selection")); }
            JsonObject row;
            if (id == "profile")
            {
                var profile = StoredJson.Read<EventPrintProfile>(json, "PDF print profile");
                row = JsonSerializer.SerializeToNode(profile with { TemplatePdf = null })!.AsObject();
                if (profile.TemplatePdf is { } template) { row[nameof(EventPrintProfile.TemplatePdf)] = "SHA-256 " + CustomPdfRules.Sha256(template); }
            }
            else
            {
                row = JsonSerializer.SerializeToNode(StoredJson.Read<StoredCustomPdf>(json, "custom PDF metadata"))!.AsObject();
                row.Remove(nameof(StoredCustomPdf.Title));
                row.Remove(nameof(StoredCustomPdf.FileName));
            }
            return row.ToJsonString();
        }
        catch (SeriesFileException) { return "unreadable"; } // Must not keep the operator from replacing it.
    }
}
