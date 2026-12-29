using Microsoft.Data.Sqlite;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

// The decoders tell device heartbeats from impulses when deciding whether a run has timing input. Without them every
// device message counts as input.
public sealed class SqliteSeriesFileStore(ITimingDecoderFactory? decoders = null, RaceEnvironment? environment = null) : ISeriesFileStore, ISeriesCopySourceReader
{
    private readonly RaceEnvironment _environment = environment ?? RaceEnvironment.System;

    public async Task<ISeriesFileSession> CreateAsync(string filePath, SeriesValues values,
        IReadOnlyList<CompetitionValues>? competitions, IReadOnlyList<CategoryRuleValues>? categories, CommandContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(context);
        var fullPath = FullPath(filePath);
        var validated = values.Validated();
        var initialCompetitions = (competitions ?? []).Select(x => x.Validated()).ToArray();
        if (initialCompetitions.Select(x => x.ShortLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count() != initialCompetitions.Length)
        { throw new DomainValidationException("Calendar competition short labels must be unique."); }
        var parent = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(parent))
        {
            throw new SeriesFileException("Choose an existing folder for the event series.");
        }

        if (File.Exists(fullPath))
        {
            throw new SeriesFileException("That file already exists. Choose another name or open it.");
        }

        var temporary = Path.Combine(parent, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var db = await NewContextAsync(temporary, SqliteOpenMode.ReadWriteCreate, ct))
            {
                await CreateSchemaAsync(db, ct);
                var log = db.StartLog();
                // The categories count as a change of their own, as they did when they were saved after the creation.
                var row = new SeriesRow { Id = _environment.NewId(), Revision = categories is null ? 1 : 2 };
                Assign(row, validated);
                db.Series.Add(row);
                foreach (var competition in initialCompetitions)
                {
                    var race = new CompetitionRow { Id = _environment.NewId(), SeriesId = row.Id };
                    SqliteSeriesFileSession.Assign(race, competition);
                    db.Competitions.Add(race);
                }
                db.CategoryRules.AddRange(SqliteSeriesFileSession.CategoryRows(row, categories ?? [], _environment.NewId));
                await db.SaveChangesAsync(ct);
                await SqliteSeriesFileSession.RecordAsync(db, "SeriesCreated", context, log, ct);
            }

            File.Move(temporary, fullPath);
            return await OpenAsync(fullPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw FileError(ex);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    // The complete schema of a series file: the EF model, the history triggers and the FIS points tables.
    private static async Task CreateSchemaAsync(SeriesDbContext db, CancellationToken ct)
    {
        await db.Database.EnsureCreatedAsync(ct);
        await db.Database.ExecuteSqlRawAsync(HistoryTriggers, ct);
        await db.Database.ExecuteSqlRawAsync(FisPointsStore.Schema, ct);
        await db.Database.ExecuteSqlRawAsync(SqliteSeriesFileSession.AnnouncementSchema, ct);
        await db.Database.ExecuteSqlRawAsync(SqliteSeriesFileSession.LiveLedgerSchema, ct);
        await db.Database.ExecuteSqlRawAsync(SqliteSeriesFileSession.ChangeLogSchema, ct);
        var version = "PRAGMA user_version = " + SeriesMigrations.Current.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await db.Database.ExecuteSqlRawAsync(version, ct);
    }

    private const string HistoryTriggers = """
                    CREATE TRIGGER RawTimingPackets_NoUpdate BEFORE UPDATE ON RawTimingPackets BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER RawTimingPackets_NoDelete BEFORE DELETE ON RawTimingPackets BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER AuxiliaryRawPackets_NoUpdate BEFORE UPDATE ON AuxiliaryRawPackets BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER AuxiliaryRawPackets_NoDelete BEFORE DELETE ON AuxiliaryRawPackets BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingAudit_NoUpdate BEFORE UPDATE ON TimingAudit BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingAudit_NoDelete BEFORE DELETE ON TimingAudit BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER ApprovedResults_NoUpdate BEFORE UPDATE ON ApprovedResults BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER ApprovedResults_NoDelete BEFORE DELETE ON ApprovedResults BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER RaceInformation_NoUpdate BEFORE UPDATE ON RaceInformation BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER RaceInformation_NoDelete BEFORE DELETE ON RaceInformation BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReports_NoUpdate BEFORE UPDATE ON TimingReports BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReports_NoDelete BEFORE DELETE ON TimingReports BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReportImages_NoUpdate BEFORE UPDATE ON TimingReportImages BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReportImages_NoDelete BEFORE DELETE ON TimingReportImages BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER ApprovedTimingReports_NoUpdate BEFORE UPDATE ON ApprovedTimingReports BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER ApprovedTimingReports_NoDelete BEFORE DELETE ON ApprovedTimingReports BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReportSubmissions_NoUpdate BEFORE UPDATE ON TimingReportSubmissions BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    CREATE TRIGGER TimingReportSubmissions_NoDelete BEFORE DELETE ON TimingReportSubmissions BEGIN SELECT RAISE(ABORT, 'History is immutable'); END;
                    """;

    // The schemas a file of the current format may have exactly, built once from the same code that creates files: the
    // complete schema, and the same with the optional PDF factory table that the first PDF settings save adds.
    private static readonly Lazy<Task<string[][]>> s_expectedSchemas = new(async () =>
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var db = new SeriesDbContext(new DbContextOptionsBuilder<SeriesDbContext>().UseSqlite(connection).Options))
        { await CreateSchemaAsync(db, CancellationToken.None); }
        var complete = await SchemaAsync(connection, CancellationToken.None);
        await using (var extension = connection.CreateCommand())
        {
            extension.CommandText = SqliteSeriesFileSession.PdfFactorySchema;
            await extension.ExecuteNonQueryAsync();
        }
        return [complete, await SchemaAsync(connection, CancellationToken.None)];
    });

    // Every schema object except SQLite's internal ones, with its SQL text (whitespace normalized), in a stable order.
    internal static Task<string[]> SchemaAsync(SqliteConnection connection, CancellationToken ct) => SchemaAsync(connection, null, ct);

    internal static async Task<string[]> SchemaAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Only SQLite's planner statistics are skipped. Internal tables and automatic indexes are compared too (a fresh file has
        // the same ones), so an object hidden under the reserved "sqlite_" prefix, such as a trigger written with
        // writable_schema, cannot escape the check.
        command.CommandText = @"SELECT type, name, tbl_name, sql FROM sqlite_master
            WHERE NOT (type = 'table' AND name IN ('sqlite_stat1', 'sqlite_stat2', 'sqlite_stat3', 'sqlite_stat4')) ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var objects = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            var sql = reader.IsDBNull(3) ? "" : string.Join(" ", (IEnumerable<string>)reader.GetString(3).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            objects.Add($"{reader.GetString(0)}\u001f{reader.GetString(1)}\u001f{reader.GetString(2)}\u001f{sql}");
        }
        return objects.ToArray();
    }

    public async Task<bool> RequiresUpgradeAsync(string filePath, CancellationToken ct = default)
    {
        try { return await VerifyFormatAsync(ExistingPath(filePath), ct) < SeriesMigrations.Current; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) { throw FileError(ex); }
    }

    public Task<ISeriesFileSession> OpenAsync(string filePath, CancellationToken ct = default)
        => OpenAsync(filePath, temporary: false, ct);

    internal async Task<ISeriesFileSession> OpenAsync(string filePath, bool temporary, CancellationToken ct)
    {
        var fullPath = ExistingPath(filePath);
        try
        {
            if (await RequiresUpgradeAsync(fullPath, ct)) { throw new SeriesUpgradeRequiredException(); }
            var session = new SqliteSeriesFileSession(fullPath, decoders, _environment);
            if (temporary) { await session.ReadAsync(ct); }
            else { await session.InitializeAsync(ct); }
            return session;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw FileError(ex);
        }
    }

    /// <summary>
    /// Upgrades a file of an older supported version to the present one, with a copy of it saved first (see
    /// <see cref="MigrateAsync"/>). A file that is of the present version already is left as it is.
    /// </summary>
    public async Task UpgradeAsync(string filePath, CancellationToken ct = default)
    {
        var fullPath = ExistingPath(filePath);
        try
        {
            var version = await VerifyFormatAsync(fullPath, ct);
            if (version == SeriesMigrations.Current) { return; }
            await MigrateAsync(fullPath, version, SeriesMigrations.All, SeriesMigrations.Current, await s_expectedSchemas.Value, ct);
            await VerifyFormatAsync(fullPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) { throw FileError(ex); }
    }

    /// <summary>
    /// Reads the races, race information and category rules of another event series file to copy from. The file is
    /// checked read-only (unsupported, newer or tampered files are rejected) and read from a temporary copy, which an
    /// older format upgrades; the file itself is never changed. The copy is deleted afterwards.
    /// </summary>
    public async Task<SeriesCopySource> ReadCopySourceAsync(string filePath, CancellationToken ct = default)
    {
        var fullPath = ExistingPath(filePath);
        var folder = Path.Combine(Path.GetTempPath(), "OpenSkiTime", "copy-source-" + Guid.NewGuid().ToString("N"));
        try
        {
            await VerifyFormatAsync(fullPath, ct);
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, "source.ost");
            await CopyDatabaseAsync(fullPath, copy, ct);
            await UpgradeAsync(copy, ct);
            await using var session = await OpenAsync(copy, temporary: true, ct);
            var series = await session.ReadAsync(ct);
            var races = new List<CopySourceRace>();
            foreach (var competition in series.Competitions)
            {
                var saved = await ((IRaceInformationStore)session).ReadRaceInformationAsync(competition.Id, ct);
                var information = saved?.Values ?? RaceInformation.Empty(competition.Values);
                // The source file is outside this series: a revision missing its lists is rejected, not copied.
                if (information.Jury is null || information.Runs is null || information.Jury.Any(x => x?.Person is null)
                    || information.Runs.Any(x => x?.CourseSetter is null || x.Forerunners?.Any(f => f?.Person is null) == true))
                {
                    throw new SeriesFileException($"Race information of {competition.Values.Name} in the selected file is unreadable.");
                }
                races.Add(new(competition, information.WithCompetitionCourse(competition.Values)));
            }
            var desk = await session.ReadCompetitorDeskAsync(ct);
            return new(fullPath, series.Values.Name, races, desk.Categories.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) { throw FileError(ex); }
        finally
        {
            try { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string ExistingPath(string path)
        => FullPath(path) is var full && File.Exists(full) ? full : throw new SeriesFileException("The selected event series file does not exist.");

    private static string FullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new SeriesFileException("Choose an event series file.");
        }

        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new SeriesFileException("The selected file path is invalid.", ex);
        }
    }

    /// <summary>
    /// Checks a file read-only and returns its schema version. A file of the current version must have exactly the current
    /// schema; an older supported version is returned for upgrade. Unsupported files are rejected without being changed.
    /// </summary>
    internal static async Task<int> VerifyFormatAsync(string path, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadOnly));
        await connection.OpenAsync(ct);
        return await VerifyFormatAsync(connection, ct);
    }

    internal static async Task<int> VerifyFormatAsync(SqliteConnection connection, CancellationToken ct)
    {
        var version = await VerifySchemaAsync(connection, ct);
        await using var integrity = connection.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        if (!string.Equals((string?)await integrity.ExecuteScalarAsync(ct), "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new SeriesFileException("The event series database failed its integrity check. Restore a verified backup.");
        }
        return version;
    }

    internal static async Task<int> VerifySchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using (var untrusted = connection.CreateCommand())
        {
            untrusted.CommandText = "PRAGMA trusted_schema=OFF";
            await untrusted.ExecuteNonQueryAsync(ct);
        }
        await using var tableCheck = connection.CreateCommand();
        tableCheck.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Series'";
        if ((long)(await tableCheck.ExecuteScalarAsync(ct))! != 1)
        {
            throw new SeriesFileException("This is not a supported OpenSkiTime event series file. Choose a file created by the current version.");
        }

        await using var marker = connection.CreateCommand();
        marker.CommandText = "SELECT count(*), min(FormatId), max(FormatId) FROM Series";
        await using var reader = await marker.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (reader.GetInt64(0) != 1 || reader.IsDBNull(1) || reader.IsDBNull(2)
            || reader.GetString(1) != SeriesDbContext.Format || reader.GetString(2) != SeriesDbContext.Format)
        {
            throw new SeriesFileException("This development file uses an incompatible format. Create a new event series file; files from before the first supported release are not upgraded.");
        }

        var version = await VersionAsync(connection, null, ct);
        if (version > SeriesMigrations.Current)
        {
            throw new SeriesFileException("This event series file was saved by a newer version of OpenSkiTime. Update OpenSkiTime to open it; the file was not changed.");
        }

        // A file can come from another machine. Its tables, indexes and history triggers must be exactly those this version
        // creates: a removed immutability trigger or an added trigger would silently rewrite raw timing input or audit history.
        // An older version is checked the same way after its upgrade, inside the upgrade transaction (MigrateAsync).
        if (version == SeriesMigrations.Current && !Matches(await SchemaAsync(connection, ct), await s_expectedSchemas.Value))
        {
            throw UnexpectedSchema();
        }
        return version;
    }

    private static bool Matches(string[] actual, IReadOnlyList<string[]> expected)
        => expected.Any(schema => schema.AsEnumerable().SequenceEqual(actual));

    private static SeriesFileException UnexpectedSchema() => new(
        "This event series file has an unexpected database structure; it may have been changed outside OpenSkiTime. Open the original file or a verified backup.");

    // user_version 0 marks a file written before schema versions were recorded: the release baseline.
    internal static async Task<int> VersionAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var stored = (long)(await command.ExecuteScalarAsync(ct))!;
        return stored == 0 ? SeriesMigrations.Baseline : checked((int)stored);
    }

    /// <summary>
    /// Upgrades a file from <paramref name="from"/> to <paramref name="target"/>. A copy of the file is saved first as
    /// "name.v{from}-backup-{time}.ost" next to it. All steps run in one transaction that commits only when foreign keys hold
    /// and the schema is exactly one of <paramref name="expectedSchemas"/>; otherwise nothing changes and the copy is removed.
    /// Nobody can receive times or save a change in the file from the copy to the commit.
    /// </summary>
    internal static async Task<string> MigrateAsync(string path, int from, IReadOnlyList<SeriesMigration> migrations, int target,
        IReadOnlyList<string[]> expectedSchemas, CancellationToken ct)
    {
        var steps = migrations.Where(x => x.From >= from && x.From < target).OrderBy(x => x.From).ToArray();
        if (steps.Length != target - from || steps.Where((x, i) => x.From != from + i).Any())
        {
            throw new SeriesFileException($"This event series file (version {from}) cannot be upgraded by this version of OpenSkiTime. The file was not changed.");
        }

        using var lease = AcquireUpgradeLease(path);
        var backup = MigrationBackupPath(path, from);
        await CopyDatabaseAsync(path, backup, ct);
        var committed = false;
        try
        {
            await using var connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(ct);
            await ExecuteAsync(connection, null, "PRAGMA foreign_keys=OFF", ct); // Table rebuilds need it; set outside the transaction.
            await ExecuteAsync(connection, null, "PRAGMA trusted_schema=OFF", ct);
            await using var transaction = connection.BeginTransaction();
            if (await VersionAsync(connection, transaction, ct) != from)
            {
                throw new SeriesFileException("The event series file changed while it was being opened. Try again.");
            }
            foreach (var step in steps) { await ExecuteAsync(connection, transaction, step.Sql, ct); }
            await ExecuteAsync(connection, transaction, $"PRAGMA user_version = {target}", ct);
            await using (var keys = connection.CreateCommand())
            {
                keys.Transaction = transaction;
                keys.CommandText = "PRAGMA foreign_key_check";
                await using var violations = await keys.ExecuteReaderAsync(ct);
                if (await violations.ReadAsync(ct))
                {
                    throw new SeriesFileException("The event series file could not be upgraded because its data violates a data rule. The file was not changed.");
                }
            }
            if (!Matches(await SchemaAsync(connection, transaction, ct), expectedSchemas)) { throw UnexpectedSchema(); }
            await transaction.CommitAsync(ct);
            committed = true;
            return backup;
        }
        finally
        {
            if (!committed && File.Exists(backup)) { File.Delete(backup); }
        }
    }

    // The lock that a capture holds for its whole time and every other change while it is saved.
    private static FileStream AcquireUpgradeLease(string path)
    {
        try { return new(path + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        { throw new SeriesFileException("This event series file is in use in another OpenSkiTime window. Close it there before it is upgraded. The file was not changed.", ex); }
    }

    private static string MigrationBackupPath(string path, int from) => SiblingBackupPath(path, $"v{from}-backup", DateTime.Now);

    // A free file name next to the series file: "name.label-yyyyMMdd-HHmmss.ost".
    internal static string SiblingBackupPath(string path, string label, DateTime at)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var name = $"{Path.GetFileNameWithoutExtension(path)}.{label}-{at:yyyyMMdd-HHmmss}";
        var candidate = Path.Combine(folder, name + ".ost");
        for (var i = 2; File.Exists(candidate); i++) { candidate = Path.Combine(folder, $"{name}-{i}.ost"); }
        return candidate;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<SeriesDbContext> NewContextAsync(string path, SqliteOpenMode mode, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<SeriesDbContext>()
            .UseSqlite(ConnectionString(path, mode))
            .Options;
        var db = new SeriesDbContext(options);
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            if (mode != SqliteOpenMode.ReadOnly)
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL", ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=FULL", ct);
            }
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON", ct);
            // Schema objects may not call functions with side effects (defense in depth behind the schema check on open).
            await db.Database.ExecuteSqlRawAsync("PRAGMA trusted_schema=OFF", ct);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal static string ConnectionString(string path, SqliteOpenMode mode)
        => new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, ForeignKeys = true,
            Pooling = false, DefaultTimeout = 5,
        }.ToString();

    internal static async Task BackupFileAsync(string source, string destination, CancellationToken ct)
    {
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            throw new SeriesFileException("Choose a different file for the backup.");
        }

        if (File.Exists(destination))
        {
            throw new SeriesFileException("The backup destination already exists.");
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        if (!Directory.Exists(parent))
        {
            throw new SeriesFileException("Choose an existing folder for the backup.");
        }

        await CopyDatabaseAsync(source, destination, ct, verify: true, scrubRemovedPdfs: true);
    }

    // A consistent single-file copy through SQLite's backup API, written to a temporary file and moved into place.
    // verifyCopy runs on the finished temporary copy before it is moved; when it throws, nothing is published. The move
    // never replaces an existing file.
    internal static async Task CopyDatabaseAsync(string source, string destination, CancellationToken ct, bool verify = false,
        Func<string, CancellationToken, Task>? verifyCopy = null, bool scrubRemovedPdfs = false)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var temporary = Path.Combine(parent, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var from = new SqliteConnection(ConnectionString(source, SqliteOpenMode.ReadOnly)))
            await using (var to = new SqliteConnection(ConnectionString(temporary, SqliteOpenMode.ReadWriteCreate)))
            {
                await from.OpenAsync(ct);
                await to.OpenAsync(ct);
                await ExecuteAsync(from, null, "PRAGMA trusted_schema=OFF", ct);
                await ExecuteAsync(to, null, "PRAGMA trusted_schema=OFF", ct);
                // BackupDatabase takes its first read lock without the command busy wait.
                // Acquire a read snapshot through a regular command first, so brief WAL
                // recovery waits on this backup worker, never on the capture writer.
                await using var snapshot = from.BeginTransaction(deferred: true);
                await ExecuteAsync(from, snapshot, "SELECT 1 FROM sqlite_schema LIMIT 1", ct);
                ct.ThrowIfCancellationRequested();
                from.BackupDatabase(to);
                await snapshot.CommitAsync(ct);
            }

            if (scrubRemovedPdfs) { await SqliteSeriesFileSession.ScrubOrphanedCustomDataAsync(temporary, ct); }
            await CompactAsync(temporary, ct);
            if (verify) { await VerifyFormatAsync(temporary, ct); }
            if (verifyCopy is not null) { await verifyCopy(temporary, ct); }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    // Leaves a single self-contained file: no write-ahead log. The result of the pragma is checked, not assumed.
    internal static async Task CompactAsync(string path, CancellationToken ct)
    {
        await using var compact = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWrite));
        await compact.OpenAsync(ct);
        await ExecuteAsync(compact, null, "PRAGMA trusted_schema=OFF", ct);
        await using var command = compact.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE";
        if (!string.Equals(await command.ExecuteScalarAsync(ct) as string, "delete", StringComparison.OrdinalIgnoreCase))
        {
            throw new SeriesFileException("The backup copy could not be made a single self-contained file.");
        }
    }

    internal static SeriesFileException FileError(Exception ex) => ex switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => new SeriesFileException("The database is busy or locked. Close the other writer and retry.", ex),
        SqliteException { SqliteErrorCode: 11 or 26 } => new SeriesFileException("The database is damaged or is not a SQLite file. Restore a verified backup.", ex),
        SqliteException { SqliteErrorCode: 8 or 10 or 13 } => new SeriesFileException("The database could not be written. Check permissions and free disk space.", ex),
        UnauthorizedAccessException => new SeriesFileException("Access to the selected file was denied.", ex),
        _ => new SeriesFileException("The event series file could not be read or saved.", ex),
    };

    internal static void Assign(SeriesRow row, SeriesValues values)
    {
        row.Name = values.Name;
        row.Location = values.Location;
        row.Organizer = values.Organizer;
        row.StartDate = values.StartDate;
        row.EndDate = values.EndDate;
        row.Nation = values.Nation;
        row.Season = values.Season;
    }

    internal static SeriesValues Values(SeriesRow row) => new(
        row.Name, row.Location, row.Organizer, row.StartDate, row.EndDate, row.Nation, row.Season);
}

internal sealed partial class SqliteSeriesFileSession(string filePath, ITimingDecoderFactory? inputDecoders = null, RaceEnvironment? environment = null)
    : ISeriesFileSession, IInputDecoderConsumer
{
    private readonly RaceEnvironment _environment = environment ?? RaceEnvironment.System;

    // A store built without decoders is equipped by the workspace that owns the session, before any operation runs.
    public void UseInputDecoders(ITimingDecoderFactory decoders) => inputDecoders ??= decoders;

    private readonly OrderedGate _write = new(GateLevel.StoreWrite);
    private bool _disposed;
    private Guid? _openedSeries;
    private string? _openedFile;
    public async Task InitializeAsync(CancellationToken ct)
    {
        using var file = OwnedFileHandle.Pin(FilePath);
        _openedSeries = (await ReadAsync(ct)).Id;
        _openedFile = file?.Identity;
    }

    public string FilePath { get; } = filePath;

    // Normal open establishes WAL and lets SQLite clean up the sidecars after closing the last writer.
    // A control query only inspects an event the application has already opened.
    public Task<SeriesDetails> ReadAsync(CancellationToken ct = default) => ReadIndexAsync(SqliteOpenMode.ReadWrite, ct);
    public Task<SeriesDetails> ReadRaceIndexAsync(CancellationToken ct) => ReadIndexAsync(SqliteOpenMode.ReadOnly, ct);

    private async Task<SeriesDetails> ReadIndexAsync(SqliteOpenMode mode, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, mode, ct);
            return await ReadSeriesAsync(db, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw SqliteSeriesFileStore.FileError(ex);
        }
    }

    private static async Task<SeriesDetails> ReadSeriesAsync(SeriesDbContext db, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().SingleAsync(ct);
        var competitions = await db.Competitions.AsNoTracking()
            .OrderBy(x => x.Date).ThenBy(x => x.ShortLabel)
            .ToListAsync(ct);
        return new SeriesDetails(series.Id, SqliteSeriesFileStore.Values(series), series.Revision,
            competitions.Select(x => new CompetitionDetails(x.Id, Values(x))).ToArray());
    }

    public Task<SeriesDetails> SaveSeriesAsync(SeriesValues values, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeSeriesAsync(RaceChange.SeriesDetails, context, async db =>
        {
            var row = await LoadForWriteAsync(db, expectedRevision, ct);
            SqliteSeriesFileStore.Assign(row, values.Validated());
            row.Revision++;
        }, ct);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => SaveCompetitionAsync(id, values, expectedRevision, false, context, ct);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, CommandContext context, CancellationToken ct = default)
        => SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, false, context, ct);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CommandContext context, CancellationToken ct = default)
        => ChangeSeriesAsync(RaceChange.CompetitionSettings, context, async db =>
        {
            var validated = values.Validated();
            var series = await LoadForWriteAsync(db, expectedRevision, ct);
            CompetitionRow row;
            if (id is { } existingId)
            {
                row = await db.Competitions.SingleOrDefaultAsync(x => x.Id == existingId && x.SeriesId == series.Id, ct)
                    ?? throw new SeriesFileException("The competition no longer exists in this event series.");
                if (validated.RaceType == RaceType.Fis && row.RaceType != RaceType.Fis)
                {
                    var plans = await (from list in db.StartLists join run in db.Runs on list.RunId equals run.Id
                        where run.CompetitionId == existingId select list.PlanJson).ToListAsync(ct);
                    if (plans.Any(json => StoredJson.Read<StartListPlan>(json, "start-list plan").Setup is not null))
                    { throw new DomainValidationException("This competition has a flexible start order, which a FIS competition cannot use. Keep it a Club race."); }
                }
                if (!Values(row).HasSameStartOrderRules(validated) && await db.Runs.AnyAsync(x => x.CompetitionId == existingId, ct))
                { throw new DomainValidationException("Discipline, date and run count affect the saved starting order and cannot be changed after drawing. Race type, names, codes and course details can be edited."); }
            }
            else
            {
                row = new CompetitionRow { Id = _environment.NewId(), SeriesId = series.Id };
            }

            var shared = new List<(CompetitionRow Row, CompetitionValues Values)>();
            if (saveCourseToSameDisciplineRaces || saveTdToAllRaces)
            {
                foreach (var other in await db.Competitions.Where(x => x.SeriesId == series.Id && x.Id != row.Id).ToListAsync(ct))
                {
                    var updated = Values(other);
                    // Course and homologation describe one discipline's slope; share them only within that discipline.
                    var shareCourse = saveCourseToSameDisciplineRaces && updated.Discipline == validated.Discipline;
                    if (!shareCourse && !saveTdToAllRaces) { continue; }
                    if (shareCourse) { updated = updated with
                    {
                        CourseName = validated.CourseName,
                        HomologationNumber = validated.HomologationNumber,
                        StartAltitudeMeters = validated.StartAltitudeMeters,
                        FinishAltitudeMeters = validated.FinishAltitudeMeters,
                        VerticalDropMeters = validated.VerticalDropMeters,
                        CourseLengthMeters = validated.CourseLengthMeters
                    }; }
                    if (saveTdToAllRaces)
                    {
                        var td = validated.Calendar?.TechnicalDelegate;
                        var calendar = updated.Calendar;
                        if (calendar is null && td is not null)
                        { calendar = new CompetitionCalendarData(FisSeason.FromDate(updated.Date), "", "", "", "", null); }
                        updated = updated with { Calendar = calendar is null ? null : calendar with { TechnicalDelegate = td } };
                    }
                    shared.Add((other, updated.Validated()));
                }
            }
            if (id is null) { db.Competitions.Add(row); }
            db.About(row.Id);
            Assign(row, validated);
            foreach (var (other, updated) in shared) { Assign(other, updated); }
            series.Revision++;
        }, ct);

    public Task<SeriesDetails> RemoveCompetitionAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeSeriesAsync(RaceChange.CompetitionRemoval, context, async db =>
        {
            var series = await LoadForWriteAsync(db, expectedRevision, ct);
            var competition = await db.Competitions.SingleOrDefaultAsync(x => x.Id == id && x.SeriesId == series.Id, ct)
                ?? throw new SeriesFileException("The competition no longer exists in this event series.");
            if (await db.Runs.AnyAsync(x => x.CompetitionId == id, ct))
            { throw new DomainValidationException("This competition has start-list history and cannot be removed."); }
            if (await db.Set<RaceInformationRow>().AnyAsync(x => x.CompetitionId == id, ct))
            { throw new DomainValidationException("This competition has saved race information and cannot be removed."); }
            // Announcement history is immutable, like the start-list and race information history above.
            if (await db.Database.SqlQuery<int>($"SELECT 1 AS Value FROM CompetitionAnnouncements WHERE CompetitionId = {id} LIMIT 1").AnyAsync(ct))
            { throw new DomainValidationException("This competition has announcement history and cannot be removed."); }
            db.About(id);
            // Loaded, the entries are removed with the competition here and not by the database, so the history names them.
            await db.Participations.Where(x => x.CompetitionId == id).LoadAsync(ct);
            await LogLiveLedgerRemovalAsync(db, id, ct);
            db.Competitions.Remove(competition);
            await RemoveCompetitionCustomPdfsAsync(db, id, ct);
            series.Revision++;
        }, ct);

    // A change of the series or its competitions; returns the series as it was saved.
    private async Task<SeriesDetails> ChangeSeriesAsync(RaceChange kind, CommandContext context, Func<SeriesDbContext, Task> change, CancellationToken ct)
    {
        await ChangeAsync(kind, context, async db => { await change(db); return true; }, ct,
            refused: ex => new SeriesFileException(ex.SqliteExtendedErrorCode == 2067
                ? "A competition with that short label already exists in this series."
                : "The database rejected this change because it violates a data rule.", ex));
        return await ReadAsync(ct);
    }

    private static async Task<SeriesRow> LoadForWriteAsync(SeriesDbContext db, long expectedRevision, CancellationToken ct)
    {
        var row = await db.Series.SingleAsync(ct);
        if (row.Revision != expectedRevision)
        {
            throw new SeriesConflictException();
        }
        return row;
    }

    public async Task BackupAsync(string destinationPath, CancellationToken ct = default)
    {
        CheckOpen();
        await _write.WaitAsync(ct);
        try { await SqliteSeriesFileStore.BackupFileAsync(FilePath, destinationPath, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw SqliteSeriesFileStore.FileError(ex);
        }
        finally { _write.Release(); }
    }

    private void CheckOpen()
    {
        if (_disposed)
        {
            throw new SeriesFileException("This event series is closed.");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_captureLease is not null) { throw new SeriesFileException("Timing capture must drain before closing this series."); }
        if (_disposed) { return ValueTask.CompletedTask; }
        _disposed = true;
        _observer?.Dispose();
        _write.Dispose();
        return _openedFile is not null ? new ValueTask(Task.Run(ReclaimSpaceAsync)) : ValueTask.CompletedTask;
    }

    // Only the file the operator opened is eligible. A replacement, an old format or an
    // unexpected schema must not be rewritten. Use the same exclusive lease as capture
    // and a private connection, so another process cannot start capture during VACUUM.
    private async Task ReclaimSpaceAsync()
    {
        const long minimum = 1024 * 1024;
        try
        {
            if (new FileInfo(FilePath).Length < minimum) { return; }
            using var lease = new FileStream(FilePath + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var file = OwnedFileHandle.Pin(FilePath);
            if (file is null || file.Identity != _openedFile) { return; }
            // Reading an unverified replacement through a writable connection can
            // recover a hot journal or change its WAL even without an explicit write.
            await using var probe = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadOnly));
            await probe.OpenAsync();
            await using var command = probe.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = "PRAGMA trusted_schema=OFF";
            await command.ExecuteNonQueryAsync();
            async Task<long> ReadPragma(string name)
            {
                command.CommandText = "PRAGMA " + name;
                return (long)(await command.ExecuteScalarAsync())!;
            }
            var free = await ReadPragma("freelist_count");
            var bytes = free * await ReadPragma("page_size");
            var reclaim = bytes >= minimum && (bytes >= 4 * minimum || free * 10 > await ReadPragma("page_count"));
            async Task<bool> IsOriginalAsync(SqliteConnection connection)
            {
                // The no-vacuum path needs a writable close for WAL cleanup, but
                // scanning every data page twice would delay the next capture.
                var version = reclaim ? await SqliteSeriesFileStore.VerifyFormatAsync(connection, default)
                    : await SqliteSeriesFileStore.VerifySchemaAsync(connection, default);
                if (version != SeriesMigrations.Current) { return false; }
                await using var identity = connection.CreateCommand();
                identity.CommandText = "SELECT Id FROM Series";
                return await identity.ExecuteScalarAsync() is string id && Guid.TryParse(id, out var actual) && actual == _openedSeries;
            }
            if (!await IsOriginalAsync(probe)) { return; }
            await using var db = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(FilePath, SqliteOpenMode.ReadWrite));
            await db.OpenAsync();
            if (!await IsOriginalAsync(db)) { return; }
            // Leave the writer as the last connection so it can checkpoint the WAL on close.
            await probe.CloseAsync();
            if (!reclaim) { return; }
            await using var vacuum = db.CreateCommand();
            vacuum.CommandTimeout = 1;
            vacuum.CommandText = "VACUUM";
            await vacuum.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or SeriesFileException)
        {
            // Optional maintenance. SQLite rolls back a failed VACUUM (including disk full).
            // Leave all free pages for reuse or a later close.
        }
    }

    internal static void Assign(CompetitionRow row, CompetitionValues values)
    {
        row.Name = values.Name;
        row.ShortLabel = values.ShortLabel;
        row.ShortLabelKey = values.ShortLabel.ToUpperInvariant();
        row.Date = values.Date;
        row.Discipline = values.Discipline;
        row.RaceType = values.RaceType;
        row.RunCount = values.RunCount;
        row.IntermediateCount = values.IntermediateCount;
        row.FisCode = values.FisCode;
        row.CourseName = values.CourseName;
        row.StartAltitudeMeters = values.StartAltitudeMeters;
        row.FinishAltitudeMeters = values.FinishAltitudeMeters;
        row.VerticalDropMeters = values.VerticalDropMeters;
        row.HomologationNumber = values.HomologationNumber;
        row.CourseLengthMeters = values.CourseLengthMeters;
        row.CalendarJson = values.Calendar is null ? null : JsonSerializer.Serialize(values.Calendar);
    }

    private static CompetitionValues Values(CompetitionRow row) => new(
        row.Name, row.ShortLabel, row.Date, row.Discipline, row.RaceType,
        row.RunCount, row.IntermediateCount, row.FisCode,
        row.CourseName, row.StartAltitudeMeters, row.FinishAltitudeMeters,
        row.VerticalDropMeters, row.HomologationNumber,
        StoredJson.ReadOptional<CompetitionCalendarData>(row.CalendarJson, "competition calendar data"), row.CourseLengthMeters);
}
