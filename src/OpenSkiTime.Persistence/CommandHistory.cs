using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : ICommandHistory
{
    public async Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var connection = await SeriesBackupService.OpenReadOnlyAsync(FilePath, ct);
            return await FindRequestAsync(connection, null, requestId, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }

    private static async Task<RequestRecord?> FindRequestAsync(SqliteConnection connection, SqliteTransaction? transaction,
        Guid requestId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT q.Command, q.ContentHash, q.ConnectionId, e.Event, e.Revision, e.Result, e.Reason
            FROM CommandReceipts q LEFT JOIN ChangeLog e ON e.RequestId = q.RequestId
            WHERE q.RequestId = $request ORDER BY e.Id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$request", Key(requestId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) { return null; }
        var last = !reader.IsDBNull(3) && Enum.TryParse<RequestEvent>(reader.GetString(3), out var transition)
            ? transition : RequestEvent.OutcomeUnknown;
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            !reader.IsDBNull(2) && Guid.TryParse(reader.GetString(2), out var connectionId) ? connectionId : null,
            last,
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            last == RequestEvent.ResponseReceived && !reader.IsDBNull(5)
                ? StoredJson.ReadOptional<FisDeliveryResult>(reader.GetString(5), "FIS delivery result") : null,
            last == RequestEvent.Failed && !reader.IsDBNull(6) ? reader.GetString(6) : null,
            last == RequestEvent.StepDone && !reader.IsDBNull(5) && reader.GetString(0) is "pdf.generate" or "pdf.regenerate"
                ? StoredJson.Read<PdfWrite>(reader.GetString(5), "PDF output receipt") : null);
    }

    // A device operation cannot share a transaction with the journal. Claim a client ID before dispatch, then
    // append the outcome. A claim alone, including after a crash, never authorizes a second execution.
    public Task RecordTimingOperationAsync(CommandContext context, TimingOperation operation, RequestEvent transition,
        DateTimeOffset at, CancellationToken ct)
    {
        var client = context.Target is not null;
        if (client ? context.Target!.ApprovedAt is not null || context.Origin.ConnectionId is null ||
            context.Origin.Channel is not (ChangeChannel.Cli or ChangeChannel.Mcp) || string.IsNullOrEmpty(context.ContentHash) ||
            string.IsNullOrEmpty(context.Command) || transition is not (RequestEvent.StepDone or RequestEvent.Committed or RequestEvent.Failed)
            : context.Origin.Channel != ChangeChannel.Desktop || transition != RequestEvent.Committed)
        { throw new ArgumentException("Expected a timing operation and a matching origin."); }

        return WriteAsync(async db =>
        {
            var target = await (from list in db.StartLists join run in db.Runs on list.RunId equals run.Id
                                where list.Id == operation.ListId select new { run.CompetitionId, run.Number }).SingleOrDefaultAsync(ct)
                ?? throw new SeriesConflictException();
            if (context.Target is { } requested && (requested.CompetitionId != target.CompetitionId || requested.Run != target.Number ||
                !await db.Series.AnyAsync(s => s.Id == requested.SeriesId, ct))) { throw new SeriesConflictException(); }
            var (connection, transaction) = Raw(db);
            var prior = await FindRequestAsync(connection, transaction, context.RequestId, ct);
            var name = context.Command ?? "timing." + operation.Action.ToString().ToLowerInvariant();
            if (!client || transition == RequestEvent.StepDone)
            {
                if (prior is not null) { throw new SeriesConflictException(); }
                await InsertReceiptAsync(db, name, context, target.CompetitionId, target.Number, ct);
            }
            else if (prior is not { Last: RequestEvent.StepDone } || prior.Command != name ||
                prior.ConnectionId != context.Origin.ConnectionId || prior.ContentHash != context.ContentHash)
            { throw new SeriesConflictException(); }

            var details = System.Text.Json.JsonSerializer.Serialize(new
            {
                change = name, list = operation.ListId, action = operation.Action.ToString(), role = operation.Role.ToString(),
                operation.Position, operation.Bib, operation.Enabled, operation.TimeTicks
            });
            var committed = transition == RequestEvent.Committed;
            var saved = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ChangeLog (RequestId, Event, At, Operator, Revision, Details, Result)
                SELECT {Key(context.RequestId)}, {transition.ToString()}, {at}, {context.Operator}, Revision, {details},
                    CASE WHEN {committed && client} THEN json_object('revision', CAST(Revision AS TEXT)) END FROM Series
                WHERE NOT EXISTS (SELECT 1 FROM ChangeLog WHERE RequestId = {Key(context.RequestId)} AND Details <> {details})
                """, ct);
            if (saved != 1) { throw new SeriesConflictException(); }
            return true;
        }, ct, scope: SessionScope.Audit);
    }

    public Task RecordRequestAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, string? reason, CancellationToken ct)
    {
        if (transition == RequestEvent.StepDone && context.RenderedPdf is { } proof)
        { return RecordRenderingAsync(context, proof, at, ct); }
        if (context.Target is not { ApprovedAt: null } target || context.Origin.ConnectionId is null ||
            context.Origin.Channel is not (ChangeChannel.Cli or ChangeChannel.Mcp) || string.IsNullOrEmpty(context.Command) ||
            string.IsNullOrEmpty(context.ContentHash) || transition is not (RequestEvent.ApprovalAsked or RequestEvent.Rejected
                or RequestEvent.Expired or RequestEvent.Lapsed or RequestEvent.Failed))
        { throw new ArgumentException("Expected a client request and an approval or failure event.", nameof(context)); }

        return WriteAsync(async db =>
        {
            if (!await db.Series.AnyAsync(s => s.Id == target.SeriesId, ct)) { throw new SeriesConflictException(); }
            var (connection, transaction) = Raw(db);
            var prior = await FindRequestAsync(connection, transaction, context.RequestId, ct);
            if (prior is null && transition is RequestEvent.ApprovalAsked or RequestEvent.Failed)
            { await InsertReceiptAsync(db, context.Command, context, target.CompetitionId, target.Run, ct); }
            else
            {
                if (transition == RequestEvent.ApprovalAsked) { throw new SeriesConflictException(); }
                RequireWaiting(prior, context);
            }
            await AppendEventAsync(db, context, transition, at, reason, ct);
            return true;
        }, ct, scope: SessionScope.Audit);
    }

    // Only the owner of the in-memory preview can complete this exact request. This check and the event
    // are in one write transaction, including when a second process works on the same series.
    private static void RequireWaiting(RequestRecord? prior, CommandContext context)
    {
        if (prior is not { Last: RequestEvent.ApprovalAsked, ConnectionId: not null } ||
            prior.Command != context.Command || prior.ConnectionId != context.Origin.ConnectionId ||
            prior.ContentHash != context.ContentHash) { throw new SeriesConflictException(); }
    }

    private static Task<int> AppendEventAsync(SeriesDbContext db, CommandContext context, RequestEvent transition,
        DateTimeOffset at, string? reason, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO ChangeLog (RequestId, Event, At, Operator, Reason, Details)
            VALUES ({Key(context.RequestId)}, {transition.ToString()}, {at}, {context.Operator}, {reason}, json_object())
            """, ct);

    private static Task<int> InsertReceiptAsync(SeriesDbContext db, string change, CommandContext context, Guid? competition, int? run,
        CancellationToken ct)
    {
        var origin = context.Origin;
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO CommandReceipts (RequestId, Command, ContentHash, CompetitionId, Run, Channel, Client, ClientVersion, ConnectionId, Operator, At)
            VALUES ({Key(context.RequestId)}, {context.Command ?? change}, {context.ContentHash}, {Key(competition)}, {run},
                {origin.Channel.ToString()}, {origin.Client}, {origin.ClientVersion}, {Key(origin.ConnectionId)}, {context.Operator}, {context.At})
            """, ct);
    }
}
