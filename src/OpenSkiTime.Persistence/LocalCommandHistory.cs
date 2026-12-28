using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

/// <summary>
/// Local actions like opening a file cannot commit in the destination event. A client must claim its
/// request ID before the action. An interrupted Started entry stays unknown and cannot run a second time.
/// </summary>
public sealed class LocalCommandHistory(string directory) : ILocalCommandHistory
{
    private readonly string _file = Path.Combine(directory, "local-history.sqlite3");

    private SqliteConnection Connection(bool readOnly) => new(new SqliteConnectionStringBuilder
    {
        DataSource = _file, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false, DefaultTimeout = 2
    }.ToString());

    public async Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct = default)
    {
        try
        {
            // A lookup, including one made before the first local change, never creates a file.
            try { File.GetAttributes(_file); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            await using var db = Connection(readOnly: true);
            await db.OpenAsync(ct);
            return await FindAsync(db, null, requestId, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw new SeriesFileException("Cannot check local request history.", ex); }
    }

    private static async Task<RequestRecord?> FindAsync(SqliteConnection db, SqliteTransaction? transaction,
        Guid requestId, CancellationToken ct)
    {
        await using var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT Command, ContentHash, ConnectionId, Event, Revision
            FROM LocalHistory WHERE RequestId = $id ORDER BY Id DESC LIMIT 1
            """;
        query.Parameters.AddWithValue("$id", requestId);
        await using var row = await query.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) { return null; }
        return new(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1),
            !row.IsDBNull(2) && Guid.TryParse(row.GetString(2), out var connection) ? connection : null,
            Enum.TryParse<RequestEvent>(row.GetString(3), out var last) ? last : RequestEvent.OutcomeUnknown,
            row.IsDBNull(4) ? null : row.GetInt64(4));
    }

    public async Task AppendAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, Guid? seriesId = null,
        long? revision = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var client = context.Origin.Channel is ChangeChannel.Cli or ChangeChannel.Mcp;
        if (context.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(context.Command) ||
            client && (context.Origin.ConnectionId is null || string.IsNullOrEmpty(context.ContentHash)) ||
            transition == RequestEvent.Committed && client && revision is null)
        { throw new ArgumentException("Expected a complete local request.", nameof(context)); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await using var db = Connection(readOnly: false);
            await db.OpenAsync(ct);
            // An immediate transaction serializes the check and append across application instances.
            using var transaction = db.BeginTransaction(deferred: false);
            await using var insert = db.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                CREATE TABLE IF NOT EXISTS LocalHistory (
                    Id INTEGER PRIMARY KEY, RequestId TEXT NOT NULL, Command TEXT NOT NULL,
                    ContentHash TEXT, Channel TEXT NOT NULL, Client TEXT, ClientVersion TEXT, ConnectionId TEXT,
                    Operator TEXT NOT NULL, At TEXT NOT NULL, Event TEXT NOT NULL, SeriesId TEXT, Revision INTEGER,
                    UNIQUE (RequestId, Event)
                );
                CREATE INDEX IF NOT EXISTS LocalByRequest ON LocalHistory(RequestId, Id);
                """;
            await insert.ExecuteNonQueryAsync(ct);
            var prior = await FindAsync(db, transaction, context.RequestId, ct);
            if (prior is not null && (prior.ContentHash != context.ContentHash || prior.Command != context.Command ||
                prior.ConnectionId != context.Origin.ConnectionId)) { throw new SeriesConflictException(); }
            var valid = prior?.Last switch
            {
                null => client ? transition is RequestEvent.ApprovalAsked or RequestEvent.Started or RequestEvent.Failed
                    : transition == RequestEvent.Committed,
                RequestEvent.ApprovalAsked => transition is RequestEvent.Approved or RequestEvent.Rejected or RequestEvent.Lapsed
                    or RequestEvent.Expired or RequestEvent.Failed,
                RequestEvent.Approved => transition is RequestEvent.Started or RequestEvent.Lapsed or RequestEvent.Failed,
                RequestEvent.Started => transition is RequestEvent.Committed or RequestEvent.Failed or RequestEvent.OutcomeUnknown,
                _ => false
            };
            if (!valid) { throw new SeriesConflictException(); }
            insert.CommandText = """
                INSERT INTO LocalHistory (RequestId, Command, ContentHash, Channel, Client, ClientVersion, ConnectionId,
                    Operator, At, Event, SeriesId, Revision)
                VALUES ($id, $command, $hash, $channel, $client, $version, $connection, $operator, $at, $event, $series, $revision)
                """;
            void Add(string name, object? value) => insert.Parameters.AddWithValue(name, value ?? DBNull.Value);
            Add("$id", context.RequestId);
            Add("$command", context.Command);
            Add("$hash", context.ContentHash);
            Add("$channel", context.Origin.Channel.ToString());
            Add("$client", context.Origin.Client);
            Add("$version", context.Origin.ClientVersion);
            Add("$connection", context.Origin.ConnectionId);
            Add("$operator", context.Operator);
            Add("$at", at);
            Add("$event", transition.ToString());
            Add("$series", seriesId);
            Add("$revision", revision);
            await insert.ExecuteNonQueryAsync(ct);
            transaction.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw new SeriesFileException("Cannot record this action in the local history.", ex); }
    }
}
