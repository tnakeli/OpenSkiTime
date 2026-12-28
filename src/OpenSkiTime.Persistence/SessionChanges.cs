using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : ISessionChangeSource
{
    private SessionChanges? _changes;
    private SqliteConnection? _observer;
    private long? _observedVersion;

    public void Attach(SessionChanges changes) => _changes = changes;

    // Called under the series gate, never while waiting for a view to refresh. Use one connection throughout
    // this opening. Query-only prevents writes, while opening read-write lets SQLite clean up the WAL on close.
    public async Task CheckDataVersionAsync(CancellationToken ct)
    {
        CheckOpen();
        try
        {
            if (_observer is null)
            {
                _observer = new(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadWrite));
                await _observer.OpenAsync(ct);
                await using var setup = _observer.CreateCommand();
                setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON";
                await setup.ExecuteNonQueryAsync(ct);
            }
            await using var command = _observer.CreateCommand();
            command.CommandText = "PRAGMA data_version";
            var version = (long?)await command.ExecuteScalarAsync(ct);
            // Also refresh on the first observation: another window may already have written since open.
            // Writes through our other connections can invalidate the view twice. Never infer a conflict
            // from this signal. The save checks the actual data it depends on.
            if (version != _observedVersion) { _changes?.Publish(SessionScope.All); }
            _observedVersion = version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or OperationCanceledException)
        {
            _observer?.Dispose();
            _observer = null;
            _observedVersion = null;
            if (ex is OperationCanceledException) { throw; }
            throw SqliteSeriesFileStore.FileError(ex);
        }
    }
}
