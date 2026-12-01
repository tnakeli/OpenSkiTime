using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Tests;

// Shared synthetic fixtures of the backup service tests.
internal sealed class BackupFolder : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "openskitime-backup-tests", Guid.NewGuid().ToString("N"));
    public BackupFolder() => Directory.CreateDirectory(Root);
    public string PathFor(string name) => Path.Combine(Root, name);
    public string Backups => PathFor("backups");

    public void Dispose()
    {
        if (!Path.GetFullPath(Root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-backup-tests") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("Unexpected test folder."); }
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Set(DateTimeOffset value) => _now = value;
    public void Advance(TimeSpan by) => _now += by;
}

internal static class BackupFixture
{
    public static readonly DateTimeOffset T0 = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
    public static TimeSpan Limit => TimeSpan.FromSeconds(60);
    public static CaptureOptions CaptureOpts() => new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true);

    /// <summary>Creates a closed series file with one start list and returns the list.</summary>
    public static async Task<StartListRevision> SeedAsync(string path, int competitors = 2)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        return await TimingStorageTests.SeedAsync(workspace, path, competitors);
    }

    public static async Task<(ISeriesFileSession Session, ITimingStore Store, CaptureSession Capture)> BeginCaptureAsync(string path, Guid listId)
    {
        var session = await new SqliteSeriesFileStore().OpenAsync(path);
        var store = (ITimingStore)session;
        return (session, store, await store.BeginCaptureAsync(listId, CaptureOpts(), "Synthetic operator", TimingRulesTests.At));
    }

    public static async Task<T> Within<T>(Task<T> task) => await task.WaitAsync(Limit);
    public static async Task Within(Task task) => await task.WaitAsync(Limit);

    public static string[] Backups(string folder) => Directory.Exists(folder)
        ? Directory.EnumerateFiles(folder, "*.ost", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal).ToArray() : [];

    public static async Task<string> ScalarAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    public static async Task ExecuteAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}

// Ends a capture even when a test fails, so closing the session reports the test's own failure.
internal sealed class EndCaptureOnDispose(ITimingStore store, CaptureSession capture) : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await store.EndCaptureAsync(capture.Id, TimingRulesTests.At);
}
