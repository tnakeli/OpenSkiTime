using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IFisSendStore
{
    // This follows the XML commit event in the same transaction. The last event of the request is therefore
    // SendStarted even if the process dies immediately after committing, before it can read a response.
    private static async Task StartFisSendAsync(SeriesDbContext db, CommandContext context, FisDelivery send,
        DateTimeOffset at, CancellationToken ct)
    {
        var details = JsonSerializer.Serialize(send);
        try
        {
            var count = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ChangeLog (RequestId, Event, At, Operator, Revision, Details, SendKey)
                SELECT {Key(context.RequestId)}, 'SendStarted', {at}, {context.Operator}, Revision, {details}, {send.Key}
                FROM Series
                """, ct);
            if (count != 1) { throw new SeriesConflictException(); }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && ex.Message.Contains("This content is already being sent", StringComparison.Ordinal))
        { throw new FisSendBlockedException(); }
    }

    public Task FinishFisSendAsync(Guid requestId, string key, RequestEvent transition, DateTimeOffset at, string actor,
        FisDeliveryResult? result, string? reason, CancellationToken ct)
    {
        if (transition is not (RequestEvent.ResponseReceived or RequestEvent.OutcomeUnknown or RequestEvent.Reconciled)
            || (transition == RequestEvent.ResponseReceived) != (result is not null)
            || (transition == RequestEvent.Reconciled) != !string.IsNullOrWhiteSpace(reason))
        { throw new ArgumentException("Expected a FIS response, a lost outcome or a reason for reconciliation."); }
        return WriteAsync(async db =>
        {
            var answer = result is null ? null : JsonSerializer.Serialize(result);
            var count = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO ChangeLog (RequestId, Event, At, Operator, Revision, Details, Result, Reason, SendKey)
                SELECT RequestId, {transition.ToString()}, {at}, {actor}, Revision, Details, {answer}, {reason}, SendKey
                FROM ChangeLog WHERE RequestId = {Key(requestId)} AND SendKey = {key}
                    AND (Event = 'SendStarted' OR ({transition == RequestEvent.Reconciled} AND Event = 'OutcomeUnknown'))
                    AND Id = (SELECT MAX(Id) FROM ChangeLog WHERE RequestId = {Key(requestId)})
                """, ct);
            if (count != 1) { throw new SeriesConflictException(); }
            return true;
        }, ct, scope: SessionScope.Reports | SessionScope.Audit);
    }

    public async Task<IReadOnlyList<FisSendRecord>> ReadFisSendsAsync(Guid competitionId, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var connection = await SeriesBackupService.OpenReadOnlyAsync(FilePath, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.RequestId, s.At, s.Details, s.SendKey, e.Event, e.Result
                FROM CommandReceipts q JOIN ChangeLog s ON s.RequestId = q.RequestId
                JOIN ChangeLog e ON e.Id = (SELECT MAX(Id) FROM ChangeLog WHERE RequestId = s.RequestId)
                WHERE q.CompetitionId = $competition AND s.Event = 'SendStarted' ORDER BY s.Id DESC
                """;
            command.Parameters.AddWithValue("$competition", Key(competitionId));
            await using var reader = await command.ExecuteReaderAsync(ct);
            List<FisSendRecord> entries = [];
            while (await reader.ReadAsync(ct))
            {
                var send = StoredJson.Read<FisDelivery>(reader.GetString(2), "FIS delivery");
                if (!Guid.TryParse(reader.GetString(0), out var requestId) || !DateTimeOffset.TryParse(reader.GetString(1),
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var started)
                    || send.Key != reader.GetString(3) || !Enum.TryParse<RequestEvent>(reader.GetString(4), out var last))
                { throw new SeriesFileException("Cannot read the FIS delivery history."); }
                entries.Add(new(requestId, competitionId, started, send, last,
                    reader.IsDBNull(5) ? null : StoredJson.Read<FisDeliveryResult>(reader.GetString(5), "FIS delivery result")));
            }
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }
}
