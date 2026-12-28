using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : ILiveLedgerStore
{
    internal const string LiveLedgerSchema = """
        CREATE TABLE LivePublicationLedger (
            SessionId TEXT NOT NULL PRIMARY KEY,
            CompetitionId TEXT NOT NULL REFERENCES Competitions(Id) ON DELETE CASCADE,
            WriteSequence INTEGER NOT NULL CHECK (WriteSequence >= 0),
            FirstRunPublished INTEGER NOT NULL CHECK (FirstRunPublished IN (0, 1)),
            PendingTransition TEXT CHECK (PendingTransition IS NULL OR (FirstRunPublished = 1 AND WriteSequence > 0))
        );
        CREATE INDEX IX_LivePublicationLedger_CompetitionId ON LivePublicationLedger(CompetitionId);
        """;

    public async Task<LiveLedgerState> UpdateLiveLedgerAsync(LiveLedgerRequest request, CommandContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SessionId == Guid.Empty || request.CompetitionId == Guid.Empty || !Enum.IsDefined(request.Action))
        { throw new SeriesFileException("Invalid live publishing ledger request."); }

        return await ChangeAsync(RaceChange.LiveLedger, context, async db =>
        {
            db.About(request.CompetitionId);
            // Credentials issued before v3 live outside SQLite. On first contact a resumed ID with no row is conservatively
            // classified as published. Only a newly issued ID can create an unpublished row.
            var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO LivePublicationLedger (SessionId, CompetitionId, WriteSequence, FirstRunPublished)
                VALUES ({request.SessionId}, {request.CompetitionId}, 0, {!request.NewSession})
                ON CONFLICT(SessionId) DO NOTHING
                """, ct);

            LiveLedgerState state;
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = """
                    SELECT WriteSequence, FirstRunPublished, PendingTransition
                    FROM LivePublicationLedger WHERE SessionId = $session AND CompetitionId = $competition
                    """;
                var session = command.CreateParameter();
                session.ParameterName = "$session";
                session.Value = request.SessionId;
                command.Parameters.Add(session);
                var competition = command.CreateParameter();
                competition.ParameterName = "$competition";
                competition.Value = request.CompetitionId;
                command.Parameters.Add(competition);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) { throw new SeriesFileException("Live session belongs to another competition."); }
                state = new(reader.GetInt64(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            }

            var next = request.Action switch
            {
                LiveLedgerAction.ReservePreDraw when !state.FirstRunPublished => state with { Sequence = checked(state.Sequence + 1) },
                LiveLedgerAction.PrepareLive when !state.FirstRunPublished => state with
                {
                    FirstRunPublished = true,
                    PendingTransition = state.Sequence == 0 ? null : request.QualifyingSnapshot
                        ?? throw new SeriesFileException("A qualifying start list is needed to transition live timing.")
                },
                LiveLedgerAction.ConfirmLive => state with { FirstRunPublished = true, PendingTransition = null },
                _ => state
            };
            if (next != state)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE LivePublicationLedger
                    SET WriteSequence = {next.Sequence}, FirstRunPublished = {next.FirstRunPublished}, PendingTransition = {next.PendingTransition}
                    WHERE SessionId = {request.SessionId}
                    """, ct);
            }
            if (added > 0) { db.Log?.Add("LivePublicationLedger", Key(request.SessionId)!, ChangeRows.Added, next: LedgerValues(next)); }
            else if (next != state)
            { db.Log?.Add("LivePublicationLedger", Key(request.SessionId)!, ChangeRows.Changed, LedgerValues(state), LedgerValues(next)); }
            return next;
        }, ct);
    }

    // Without the waiting start list, which is as large as the race and is sent again as it is.
    private static JsonObject LedgerValues(LiveLedgerState state) => new()
    {
        ["WriteSequence"] = state.Sequence, ["FirstRunPublished"] = state.FirstRunPublished,
        ["PendingTransition"] = state.PendingTransition is not null
    };

    private sealed record LedgerRow(string SessionId, long WriteSequence, bool FirstRunPublished, string? PendingTransition);

    /// <summary>Records the sessions of a competition that the database removes with it.</summary>
    private static async Task LogLiveLedgerRemovalAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        foreach (var row in await db.Database.SqlQuery<LedgerRow>(
            $"SELECT SessionId, WriteSequence, FirstRunPublished, PendingTransition FROM LivePublicationLedger WHERE CompetitionId = {competitionId}").ToArrayAsync(ct))
        { db.Log?.Add("LivePublicationLedger", row.SessionId, ChangeRows.Removed, LedgerValues(new(row.WriteSequence, row.FirstRunPublished, row.PendingTransition))); }
    }
}
