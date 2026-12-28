using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

// Every write to the open file passes through WriteAsync here. A change of the race also passes through ChangeAsync, which
// saves who asked for it and what it changed in the same transaction. Input received from timing devices is not a change
// that somebody asked for: the raw journal and the timing audit are its record.
internal sealed partial class SqliteSeriesFileSession
{
    // Shared by new files and the v5 migration so their sqlite_schema entries match exactly. Identifiers of race data are
    // values without foreign keys: the history outlives what it tells about.
    internal const string ChangeLogSchema = """
        CREATE TABLE CommandReceipts (
            RequestId TEXT NOT NULL PRIMARY KEY,
            Command TEXT NOT NULL CHECK (length(Command) > 0),
            ContentHash TEXT CHECK (ContentHash IS NOT NULL OR Channel IN ('Desktop', 'System')),
            CompetitionId TEXT,
            Run INTEGER,
            Channel TEXT NOT NULL CHECK (Channel IN ('Desktop', 'Cli', 'Mcp', 'System')),
            Client TEXT,
            ClientVersion TEXT,
            ConnectionId TEXT,
            Operator TEXT NOT NULL,
            At TEXT NOT NULL
        );
        CREATE TABLE ChangeLog (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            RequestId TEXT NOT NULL REFERENCES CommandReceipts(RequestId),
            Event TEXT NOT NULL CHECK (Event IN ('ApprovalAsked', 'Approved', 'Rejected', 'Expired', 'Lapsed', 'Committed',
                'StepDone', 'Failed', 'SendStarted', 'ResponseReceived', 'OutcomeUnknown', 'Reconciled')),
            At TEXT NOT NULL,
            Operator TEXT NOT NULL,
            Revision INTEGER,
            Reason TEXT,
            Step TEXT,
            Details TEXT NOT NULL CHECK (json_valid(Details)),
            Result TEXT CHECK (Result IS NULL OR json_valid(Result)),
            SendKey TEXT CHECK ((SendKey IS NOT NULL) = (Event IN ('SendStarted', 'ResponseReceived', 'OutcomeUnknown', 'Reconciled')))
        );
        CREATE INDEX IX_ChangeLog_RequestId ON ChangeLog(RequestId, Id);
        CREATE UNIQUE INDEX IX_ChangeLog_OneCommit ON ChangeLog(RequestId) WHERE Event = 'Committed';
        CREATE INDEX IX_ChangeLog_SendKey ON ChangeLog(SendKey, Id) WHERE SendKey IS NOT NULL;
        CREATE TRIGGER CommandReceipts_NoUpdate BEFORE UPDATE ON CommandReceipts
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER CommandReceipts_NoDelete BEFORE DELETE ON CommandReceipts
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER CommandReceipts_NoReplace BEFORE INSERT ON CommandReceipts
        WHEN EXISTS (SELECT 1 FROM CommandReceipts WHERE RequestId = NEW.RequestId)
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER ChangeLog_NoUpdate BEFORE UPDATE ON ChangeLog
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER ChangeLog_NoDelete BEFORE DELETE ON ChangeLog
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER ChangeLog_NoReplace BEFORE INSERT ON ChangeLog
        WHEN EXISTS (SELECT 1 FROM ChangeLog WHERE Id = NEW.Id OR (NEW.Event = 'Committed' AND Event = 'Committed' AND RequestId = NEW.RequestId))
        BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
        CREATE TRIGGER ChangeLog_OneOpenSend BEFORE INSERT ON ChangeLog
        WHEN NEW.Event = 'SendStarted' AND EXISTS (SELECT 1 FROM ChangeLog s WHERE s.SendKey = NEW.SendKey AND s.Event = 'SendStarted'
            AND NOT EXISTS (SELECT 1 FROM ChangeLog c WHERE c.SendKey = s.SendKey AND c.RequestId = s.RequestId AND c.Id > s.Id
                AND c.Event IN ('ResponseReceived', 'Reconciled')))
        BEGIN SELECT RAISE(ABORT, 'This content is already being sent'); END;
        """;

    /// <summary>
    /// One change of the race that somebody asked for. The change and its record are saved together or not at all.
    /// <paramref name="refused"/> gives the message for a value that a rule of the database refuses.
    /// </summary>
    private async Task<T> ChangeAsync<T>(RaceChange kind, CommandContext context, Func<SeriesDbContext, Task<T>> change,
        CancellationToken ct, Func<SqliteException, Exception>? refused = null, Action? committing = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckOpen();
        using var idleLease = EnterChange(kind);
        return await WriteAsync(async db =>
        {
            if (context.Target is { } target)
            {
                if (!await db.Series.AnyAsync(s => s.Id == target.SeriesId, ct)) { throw new SeriesConflictException(); }
                var (connection, transaction) = Raw(db);
                var prior = await FindRequestAsync(connection, transaction, context.RequestId, ct);
                if (kind == RaceChange.PdfSettings && context.RenderedPdf is { } proof)
                {
                    if (prior?.RenderedPdf != proof || prior.ConnectionId != context.Origin.ConnectionId ||
                        prior.ContentHash != context.ContentHash || prior.Command != context.Command ||
                        target.SeriesId != proof.Series || target.CompetitionId != proof.Competition)
                    { throw new SeriesConflictException(); }
                }
                else if (target.ApprovedAt is { } at)
                {
                    RequireWaiting(prior, context);
                    await AppendEventAsync(db, context, RequestEvent.Approved, at, null, ct);
                }
                else if (prior is not null) { throw new SeriesConflictException(); }
            }
            var log = db.StartLog();
            var result = await change(db);
            await db.SaveChangesAsync(ct);
            await RecordAsync(db, kind.ToString(), context, log, ct);
            if (context.Dispatch is { BlockedBySimulation: false } send)
            {
                var delivery = send.Delivery ?? throw new SeriesConflictException();
                await StartFisSendAsync(db, context, delivery, _environment.Clock.GetUtcNow(), ct);
            }
            return result;
        }, ct, refused, committing, SessionChanges.Affected(kind));
    }

    /// <summary>
    /// One write transaction: nobody else writes between its first read and its commit. After
    /// <paramref name="committing"/> the change may be saved even when an error is reported.
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<SeriesDbContext, Task<T>> change, CancellationToken ct,
        Func<SqliteException, Exception>? refused = null, Action? committing = null,
        SessionScope scope = SessionScope.Timing | SessionScope.Reports | SessionScope.Live | SessionScope.Audit)
    {
        CheckOpen();
        await _write.WaitAsync(ct);
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var (connection, sqlite) = Raw(db);
            // Another window may run a newer version of the application, which has upgraded the file under this one.
            if (await SqliteSeriesFileStore.VersionAsync(connection, sqlite, ct) != SeriesMigrations.Current)
            { throw new SeriesFileException("Another version of OpenSkiTime has upgraded this event series file. Close it in this window and update OpenSkiTime to open it."); }
            var result = await change(db);
            await db.SaveChangesAsync(ct);
            committing?.Invoke();
            await transaction.CommitAsync(ct);
            _changes?.Publish(scope);
            return result;
        }
        catch (DbUpdateConcurrencyException) { throw new SeriesConflictException(); }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sql)
        { throw refused is not null && sql.SqliteErrorCode == 19 ? refused(sql) : SqliteSeriesFileStore.FileError(sql); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
        finally { _write.Release(); }
    }

    private static (SqliteConnection Connection, SqliteTransaction Transaction) Raw(SeriesDbContext db)
        => ((SqliteConnection)db.Database.GetDbConnection(), (SqliteTransaction)db.Database.CurrentTransaction!.GetDbTransaction());

    /// <summary>Saves who asked for a change and what it wrote, in the transaction of the change.</summary>
    internal static async Task RecordAsync(SeriesDbContext db, string change, CommandContext context, ChangeRows log, CancellationToken ct)
    {
        // A no-op in a view leaves no trace. A client still needs its durable answer on retry.
        if (!log.HasWritten && context.Target is null) { return; }
        if (context.Target?.ApprovedAt is null && context.RenderedPdf is null)
        {
            await InsertReceiptAsync(db, change, context, log.Target?.CompetitionId ?? context.Target?.CompetitionId,
                log.Target?.Run ?? context.Target?.Run, ct);
        }
        var details = new JsonObject { ["change"] = change, ["rows"] = log.Json }.ToJsonString();
        var client = context.Target is not null;
        var saved = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ChangeLog (RequestId, Event, At, Operator, Revision, Details, Result)
            SELECT {Key(context.RequestId)}, 'Committed', {context.Target?.ApprovedAt ?? context.At}, {context.Operator},
                Revision, {details}, CASE WHEN {client} THEN json_object('revision', CAST(Revision AS TEXT)) END FROM Series
            """, ct);
        if (saved != 1) { throw new SeriesConflictException(); }
    }

    // The spelling of an identifier in every table of the file.
    internal static string? Key(Guid? id) => id?.ToString().ToUpperInvariant();
}
