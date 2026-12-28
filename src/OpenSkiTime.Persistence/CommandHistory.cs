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
            SELECT q.Command, q.ContentHash, q.ConnectionId, e.Event, e.Revision
            FROM CommandReceipts q LEFT JOIN ChangeLog e ON e.RequestId = q.RequestId
            WHERE q.RequestId = $request ORDER BY e.Id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$request", Key(requestId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) { return null; }
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            !reader.IsDBNull(2) && Guid.TryParse(reader.GetString(2), out var connectionId) ? connectionId : null,
            !reader.IsDBNull(3) && Enum.TryParse<RequestEvent>(reader.GetString(3), out var transition) ? transition : RequestEvent.OutcomeUnknown,
            reader.IsDBNull(4) ? null : reader.GetInt64(4));
    }

    public Task RecordRequestAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, string? reason, CancellationToken ct)
    {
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
