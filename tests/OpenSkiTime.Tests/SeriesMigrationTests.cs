using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Devices;
using OpenSkiTime.Timing;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests.Rehearsal;
using Xunit;

namespace OpenSkiTime.Tests;

// Schema versions and upgrades of event series files (SeriesMigrations, SqliteSeriesFileStore.MigrateAsync).
[Collection<IsolatedDatabaseTests>]
public sealed class SeriesMigrationTests : IDisposable
{
    private const string Probe = "CREATE TABLE MigrationProbe (Id INTEGER PRIMARY KEY NOT NULL); ALTER TABLE Competitions ADD COLUMN Probe TEXT NULL;";
    private static readonly SeriesValues s_series = new("Levi Weekend", "Levi", "Test Club", new DateOnly(2026, 1, 10), new DateOnly(2026, 1, 11), "FIN", "2025/26");
    private static readonly CompetitionValues s_competition = new("Slalom", "3.1 SL", new DateOnly(2026, 1, 10), Discipline.Slalom, RaceType.Club, 2, 1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-m1-tests", Guid.NewGuid().ToString("N"));

    public SeriesMigrationTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private async Task<string> CreateAsync(string name)
    {
        var path = Path.Combine(_root, name);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var created = await workspace.CreateAsync(path, s_series);
        await workspace.SaveCompetitionAsync(null, s_competition, created.Revision);
        return path;
    }

    private static async Task<object?> ScalarAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    // The schema a file has after the probe migration, taken from a migrated copy of a fresh file.
    private async Task<string[]> ProbeSchemaAsync()
    {
        var copy = await CreateBaselineAsync("probe-schema.ost");
        await ScalarAsync(copy, Probe);
        await using var connection = new SqliteConnection($"Data Source={copy};Pooling=False");
        await connection.OpenAsync();
        return await SqliteSeriesFileStore.SchemaAsync(connection, CancellationToken.None);
    }

    private async Task<string> CreateBaselineAsync(string name, int version = 1)
    {
        var path = await CreateAsync(name);
        await SetBaselineAsync(path, version);
        return path;
    }

    // Version 6 added these; the files of the earlier versions do not have them.
    private const string DropChangeLog = "DROP TABLE ChangeLog; DROP TABLE CommandReceipts;";

    private static Task<object?> SetBaselineAsync(string path, int version = 1) => ScalarAsync(path, $"""
            {DropChangeLog}
            DROP TABLE LivePublicationLedger;
            DROP TABLE CompetitionAnnouncementClears;
            DROP TABLE CompetitionAnnouncements;
            PRAGMA user_version = {version};
            """);

    private string[] Backups() => Directory.GetFiles(_root, "*-backup-*.ost");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NewFilesRecordTheCurrentVersionAndBaselineFilesUpgradeWithBackup(int baselineVersion)
    {
        var path = await CreateAsync("current.ost");
        Assert.Equal((long)SeriesMigrations.Current, await ScalarAsync(path, "PRAGMA user_version"));
        path = await CreateBaselineAsync("baseline.ost", baselineVersion);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await Assert.ThrowsAsync<SeriesUpgradeRequiredException>(() => workspace.OpenAsync(path));
        Assert.Empty(Backups());
        Assert.Equal("Levi Weekend", (await workspace.OpenUpgradedAsync(path)).Values.Name);
        await workspace.CloseAsync();
        Assert.Equal((long)SeriesMigrations.Current, await ScalarAsync(path, "PRAGMA user_version"));
        var backup = Assert.Single(Backups());
        Assert.Equal((long)baselineVersion, await ScalarAsync(backup, "PRAGMA user_version"));
        Assert.Equal("Slalom", await ScalarAsync(backup, "SELECT Name FROM Competitions"));
        Assert.Equal(0L, await ScalarAsync(backup, "SELECT count(*) FROM sqlite_schema WHERE name = 'CompetitionAnnouncements'"));
        Assert.Equal("Slalom", Assert.Single((await workspace.OpenAsync(path)).Competitions).Values.Name);
    }

    [Theory]
    [InlineData(3)] // before the framing marks of the timing journal, which 0.6.5 and earlier do not know
    [InlineData(5)] // before the change log
    [InlineData(4)] // before printouts of the device memory were recognized, which 0.7.2 and earlier time as new impulses
    public async Task FilesFromBeforeTheChangeLogUpgradeToTheCurrentSchemaWithBackup(int version)
    {
        var path = await CreateAsync("before-log.ost");
        var schema = await SchemaOfAsync(path);
        await ScalarAsync(path, DropChangeLog + $"PRAGMA user_version = {version};");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        Assert.Equal("Slalom", Assert.Single((await workspace.OpenUpgradedAsync(path)).Competitions).Values.Name);
        await workspace.CloseAsync();
        Assert.Equal((long)SeriesMigrations.Current, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Equal(schema, await SchemaOfAsync(path));
        var backup = Assert.Single(Backups());
        Assert.Equal((long)version, await ScalarAsync(backup, "PRAGMA user_version"));
        Assert.Equal("Slalom", await ScalarAsync(backup, "SELECT Name FROM Competitions"));
    }

    private async Task<(string Path, byte[] Original)> OlderAsync(string name)
    {
        var path = Path.Combine(_root, name + ".ost");
        await UnpackAsync(name, path);
        return (path, await File.ReadAllBytesAsync(path));
    }

    /// <summary>Writes a file that the real earlier version made.</summary>
    internal static async Task UnpackAsync(string name, string path)
    {
        using var packed = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "older-versions", name + ".ost.gz")), CompressionMode.Decompress);
        await using var file = File.Create(path);
        await packed.CopyToAsync(file);
    }

    [Theory]
    [InlineData("0.7.2")]
    [InlineData("0.7.2-with-pdfs")]
    [InlineData("version-5")]
    [InlineData("version-5-with-pdfs")]
    public async Task AFileMadeWithAnEarlierVersionKeepsEverythingAndItsHistoryBegins(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var (path, original) = await OlderAsync(name);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        await Assert.ThrowsAsync<SeriesUpgradeRequiredException>(() => workspace.OpenAsync(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Backups());

        var series = await workspace.OpenUpgradedAsync(path);
        var race = Assert.Single(series.Competitions).Id;
        var timing = TimingReplay.Restore(await workspace.ReadTimingAsync(Assert.Single((await workspace.ReadStartListsAsync(race)).Revisions).Id), new AlgeDecoderFactory());
        Assert.Equal([(1, TimingStatus.Finished, 6000L), (2, TimingStatus.DNS, null)], timing.Results.Select(x => (x.Bib, x.Status, x.Hundredths)));
        Assert.Equal(name.EndsWith("pdfs", StringComparison.Ordinal) ? ["Course map"] : [], (await workspace.ReadPdfFactoryAsync()).CustomPdfs.Select(x => x.Title));
        await workspace.CloseAsync();
        Assert.Equal((long)SeriesMigrations.Current, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Equal(EventFileText.Read(original).Text, EventFileText.Read(await File.ReadAllBytesAsync(path), original).Text);
        Assert.Equal(EventFileText.Read(original).Text, EventFileText.Read(await File.ReadAllBytesAsync(Assert.Single(Backups()))).Text);

        // What was done with the earlier version stays unknown; the next change is the first one of the history.
        Assert.Equal(0L, await ScalarAsync(path, "SELECT count(*) FROM CommandReceipts"));
        await workspace.OpenAsync(path);
        await workspace.SaveSeriesAsync(series.Values with { Location = "Another hill" }, series.Revision);
        await workspace.CloseAsync();
        Assert.Equal("Committed", await ScalarAsync(path, "SELECT Event FROM ChangeLog JOIN CommandReceipts USING (RequestId) WHERE Command = 'SeriesDetails' AND Channel = 'Desktop'"));
    }

    // What the disk holds just before and just after the upgrade is saved is what a power failure would leave there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterruptedUpgradeLeavesTheOldOrTheNewFileWhole(bool saved)
    {
        var (path, original) = await OlderAsync("version-5-with-pdfs");
        var left = Path.Combine(_root, "left.ost");
        SqliteCommits.Watch((file, done) =>
        {
            if (done != saved || !string.Equals(file, path, StringComparison.OrdinalIgnoreCase)) { return; }
            foreach (var suffix in (string[])["", "-journal", "-wal"]) { if (File.Exists(path + suffix)) { File.Copy(path + suffix, left + suffix, overwrite: true); } }
        });
        try { await new SqliteSeriesFileStore().UpgradeAsync(path); }
        finally { SqliteCommits.Watch(null); }

        Assert.Equal(saved ? (long)SeriesMigrations.Current : 5L, await ScalarAsync(left, "PRAGMA user_version"));
        Assert.Equal(EventFileText.Read(original).Text, EventFileText.Read(await File.ReadAllBytesAsync(left), original).Text);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        Assert.Equal("Synthetic timing", (await workspace.OpenUpgradedAsync(left)).Values.Name);
    }

    [Fact]
    public async Task AFileInWhichAnotherWindowReceivesTimesIsNotUpgraded()
    {
        var (path, original) = await OlderAsync("0.7.2");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        // Every version holds this lock while it receives times.
        await using (new FileStream(path + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var refused = await Assert.ThrowsAsync<SeriesFileException>(() => workspace.UpgradeAsync(path));
            Assert.Contains("another OpenSkiTime window", refused.Message, StringComparison.Ordinal);
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Backups());
        Assert.Equal("Synthetic timing", (await workspace.OpenUpgradedAsync(path)).Values.Name);
    }

    [Fact]
    public async Task AWindowWhoseFileANewerVersionUpgradedSavesNothingMore()
    {
        var path = await CreateAsync("upgraded-elsewhere.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await workspace.OpenAsync(path);
        await ScalarAsync(path, $"PRAGMA user_version = {SeriesMigrations.Current + 1}");
        var refused = await Assert.ThrowsAsync<SeriesFileException>(() => workspace.SaveSeriesAsync(series.Values with { Name = "Another name" }, series.Revision));
        Assert.Contains("Another version of OpenSkiTime has upgraded", refused.Message, StringComparison.Ordinal);
        Assert.Equal("Levi Weekend", await ScalarAsync(path, "SELECT Name FROM Series"));
    }

    [Fact]
    public async Task CopySourceReadsAnOlderFileWithoutUpgradingOrBackingItUp()
    {
        var path = await CreateBaselineAsync("older.ost");
        var bytes = await File.ReadAllBytesAsync(path);
        var source = await new SqliteSeriesFileStore().ReadCopySourceAsync(path);
        Assert.Equal("Levi Weekend", source.SeriesName);
        var race = Assert.Single(source.Races);
        Assert.Equal("3.1 SL", race.Competition.Values.ShortLabel);
        Assert.Equal(2, race.Information.Runs.Count);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Empty(Backups());
        Assert.Equal(1L, await ScalarAsync(path, "PRAGMA user_version"));
    }

    [Fact]
    public async Task CopySourceRejectsANewerFileWithoutChangingIt()
    {
        var path = await CreateAsync("newer.ost");
        await ScalarAsync(path, $"PRAGMA user_version = {SeriesMigrations.Current + 1}");
        var bytes = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => new SqliteSeriesFileStore().ReadCopySourceAsync(path));
        Assert.Contains("newer version", error.Message, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Category\":\"\",\"Jury\":[null],\"Runs\":[]}")]
    public async Task CopySourceRejectsMalformedRaceInformationWithoutChangingTheFile(string json)
    {
        var path = await CreateAsync("malformed.ost");
        await ScalarAsync(path, $"INSERT INTO RaceInformation (CompetitionId, Revision, ValuesJson, SavedAt) SELECT Id, 1, '{json}', '2026-01-01 00:00:00+00:00' FROM Competitions");
        var bytes = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => new SqliteSeriesFileStore().ReadCopySourceAsync(path));
        Assert.Contains("unreadable", error.Message, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    private static async Task<string[]> SchemaOfAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        return await SqliteSeriesFileStore.SchemaAsync(connection, CancellationToken.None);
    }

    [Fact]
    public async Task V2UpgradeBacksUpAndCommitsNoDowngradeStateAcrossReopen()
    {
        var path = await CreateAsync("v2.ost");
        await ScalarAsync(path, DropChangeLog + "DROP TABLE LivePublicationLedger; PRAGMA user_version = 2;");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var race = Assert.Single((await workspace.OpenUpgradedAsync(path)).Competitions).Id;
        var legacy = Guid.NewGuid();
        var session = Guid.NewGuid();
        var legacyWrite = new LiveLedgerRequest(race, legacy, false, LiveLedgerAction.ReservePreDraw);
        Assert.Equal(new LiveLedgerState(0, true, null), await workspace.UpdateLiveLedgerAsync(path, legacyWrite, CancellationToken.None));
        var reserve = new LiveLedgerRequest(race, session, true, LiveLedgerAction.ReservePreDraw);
        Assert.Equal(new LiveLedgerState(1, false, null), await workspace.UpdateLiveLedgerAsync(path, reserve, CancellationToken.None));
        Assert.Equal(new LiveLedgerState(2, false, null), await workspace.UpdateLiveLedgerAsync(path, reserve, CancellationToken.None));
        var first = reserve with { Action = LiveLedgerAction.PrepareLive, QualifyingSnapshot = "{\"version\":1}" };
        Assert.Equal(new LiveLedgerState(2, true, first.QualifyingSnapshot), await workspace.UpdateLiveLedgerAsync(path, first, CancellationToken.None));
        await workspace.CloseAsync();
        Assert.Equal((long)SeriesMigrations.Current, await ScalarAsync(path, "PRAGMA user_version"));
        var backup = Assert.Single(Backups());
        Assert.Equal(2L, await ScalarAsync(backup, "PRAGMA user_version"));
        Assert.Equal(0L, await ScalarAsync(backup, "SELECT count(*) FROM sqlite_schema WHERE name = 'LivePublicationLedger'"));
        Assert.Null(await ScalarAsync(path, "PRAGMA foreign_key_check"));
        await workspace.OpenAsync(path);
        Assert.Equal(new LiveLedgerState(2, true, first.QualifyingSnapshot),
            await workspace.UpdateLiveLedgerAsync(path, reserve with { NewSession = false }, CancellationToken.None));
        Assert.Equal(new LiveLedgerState(2, true, null), await workspace.UpdateLiveLedgerAsync(path,
            reserve with { Action = LiveLedgerAction.ConfirmLive, NewSession = false }, CancellationToken.None));
    }

    [Fact]
    public async Task IdleWorkspaceCannotWriteTheLiveLedgerWhileAnotherWorkspaceCaptures()
    {
        var path = Path.Combine(_root, "capture-ledger.ost");
        await using var owner = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(owner, path, 1);
        await using var idle = new SeriesWorkspace(new SqliteSeriesFileStore());
        var race = Assert.Single((await idle.OpenAsync(path)).Competitions).Id;
        var request = new LiveLedgerRequest(race, Guid.NewGuid(), true, LiveLedgerAction.ReservePreDraw);

        var timing = owner.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.StartAsync(new SimulatorTimingSource(),
            new("Simulator", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");

        var error = await Assert.ThrowsAsync<SeriesFileException>(() =>
            idle.UpdateLiveLedgerAsync(path, request, CancellationToken.None));
        Assert.Contains("Another instance is capturing timing", error.Message);
        Assert.Equal(new LiveLedgerState(1, false, null), await owner.UpdateLiveLedgerAsync(path, request, CancellationToken.None));
        await owner.CloseAsync();
        Assert.Equal(new LiveLedgerState(2, false, null), await idle.UpdateLiveLedgerAsync(path, request, CancellationToken.None));
    }

    [Fact]
    public async Task UpgradePreservesCapturedBytesAndManualTimingAudit()
    {
        var path = Path.Combine(_root, "captured.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks + 11234567);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        await timing.StopAsync();
        var competitor = Assert.Single(timing.Snapshot!.Results).CompetitorId;
        await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: competitor, Hundredths: 6015),
            "Race desk", "Verified backup");
        var before = await workspace.ReadTimingAsync(list.Id);
        Assert.Contains("12:00:01.1234567", Encoding.ASCII.GetString(Assert.Single(before.Packets).Bytes), StringComparison.Ordinal);
        Assert.Contains(before.Audit, a => a.Operator == "Race desk" && a.Reason == "Verified backup");
        await workspace.CloseAsync();
        await SetBaselineAsync(path);

        await workspace.OpenUpgradedAsync(path);
        var after = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(before.Audit.ToArray(), after.Audit.ToArray());
        Assert.Equal(before.Sessions.ToArray(), after.Sessions.ToArray());
        Assert.Equal(before.Packets.Select(p => (p.SessionId, p.Sequence, p.ReceivedAt, Convert.ToHexString(p.Bytes))),
            after.Packets.Select(p => (p.SessionId, p.Sequence, p.ReceivedAt, Convert.ToHexString(p.Bytes))));
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Equal(6015, Assert.Single(workspace.Timing.Snapshot!.Results).Hundredths);
        Assert.Single(Backups());
    }

    [Fact]
    public async Task AnnouncementsAndImmutableClearsSurviveUpgradeReopenAndTransfer()
    {
        var path = await CreateBaselineAsync("announcements.ost");
        var transfer = Path.Combine(_root, "transfer.ost");
        var at = new DateTimeOffset(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);
        const string literal = "<b>Jury update</b>";
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var race = Assert.Single((await workspace.OpenUpgradedAsync(path)).Competitions).Id;
        Assert.Empty(await workspace.ReadAnnouncementsAsync(race));
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ChangeAnnouncementsAsync(race,
            new(AnnouncementAction.Post, "Race desk", at, "invalid\ntext")));
        var first = Assert.Single(await workspace.ChangeAnnouncementsAsync(race,
            new(AnnouncementAction.Post, "Race desk", at, literal)));
        for (var i = 1; i < 10; i++)
        {
            await workspace.ChangeAnnouncementsAsync(race, new(AnnouncementAction.Post, "Race desk", at, $"Notice {i}"));
        }
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ChangeAnnouncementsAsync(race,
            new(AnnouncementAction.Post, "Race desk", at, "Over the limit")));
        Assert.Equal(Enumerable.Range(1, 9).Reverse().Select(i => $"Notice {i}").Append(literal),
            (await workspace.ReadAnnouncementsAsync(race)).Select(a => a.Text));
        Assert.Equal(9, (await workspace.ChangeAnnouncementsAsync(race,
            new(AnnouncementAction.Clear, "Chief of race", at.AddMinutes(1), Id: first.Id))).Length);
        await workspace.BackupAsync(transfer);
        await workspace.CloseAsync();
        await workspace.OpenAsync(transfer);
        Assert.Equal(9, (await workspace.ReadAnnouncementsAsync(race)).Length);
        Assert.Empty(await workspace.ChangeAnnouncementsAsync(race,
            new(AnnouncementAction.ClearAll, "Jury", at.AddHours(1))));
        await workspace.CloseAsync();
        await workspace.OpenAsync(transfer);
        Assert.Empty(await workspace.ReadAnnouncementsAsync(race));
        Assert.Equal(10L, await ScalarAsync(transfer, "SELECT count(*) FROM CompetitionAnnouncements"));
        Assert.Equal("Race desk", await ScalarAsync(transfer, "SELECT Operator FROM CompetitionAnnouncements WHERE Id = 1"));
        Assert.Equal(at.UtcTicks, await ScalarAsync(transfer, "SELECT PostedTicks FROM CompetitionAnnouncements WHERE Id = 1"));
        Assert.Equal("Chief of race", await ScalarAsync(transfer, "SELECT Operator FROM CompetitionAnnouncementClears WHERE ClearAll = 0"));
        Assert.Equal(at.AddMinutes(1).UtcTicks, await ScalarAsync(transfer, "SELECT ClearedTicks FROM CompetitionAnnouncementClears WHERE ClearAll = 0"));
        Assert.Equal(9L, await ScalarAsync(transfer, "SELECT count(*) FROM CompetitionAnnouncementClears WHERE ClearAll = 1 AND Operator = 'Jury'"));
        foreach (var sql in new[]
        {
            "UPDATE CompetitionAnnouncements SET Text = 'changed'",
            "DELETE FROM CompetitionAnnouncements",
            "UPDATE CompetitionAnnouncementClears SET Operator = 'changed'",
            "DELETE FROM CompetitionAnnouncementClears",
            "INSERT OR REPLACE INTO CompetitionAnnouncementClears SELECT AnnouncementId, ClearedTicks, Operator, ClearAll FROM CompetitionAnnouncementClears"
        })
        { await Assert.ThrowsAsync<SqliteException>(() => ScalarAsync(transfer, sql)); }
    }

    [Fact]
    public async Task FileFromANewerVersionIsRejectedWithoutChangingIt()
    {
        var path = await CreateAsync("newer.ost");
        await ScalarAsync(path, $"PRAGMA user_version = {SeriesMigrations.Current + 1}");
        var original = await File.ReadAllBytesAsync(path);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => workspace.OpenAsync(path));
        Assert.Contains("newer version", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task UpgradeKeepsTheDataAndLeavesABackupOfTheOriginal()
    {
        var expected = await ProbeSchemaAsync();
        var path = await CreateBaselineAsync("upgrade.ost");
        var original = await File.ReadAllBytesAsync(path);
        var backup = await SqliteSeriesFileStore.MigrateAsync(path, 1, [new(1, "Probe table and column", Probe)], 2, [expected], CancellationToken.None);
        Assert.Equal(2L, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Equal("Slalom", await ScalarAsync(path, "SELECT Name FROM Competitions"));
        Assert.Equal(0L, await ScalarAsync(path, "SELECT count(*) FROM MigrationProbe"));
        // The backup is a complete copy of the file as it was, and opens with this version.
        Assert.Equal(Path.Combine(_root, Assert.Single(Backups())), backup);
        Assert.StartsWith(Path.Combine(_root, "upgrade.v1-backup-"), backup, StringComparison.Ordinal);
        Assert.Equal("Slalom", await ScalarAsync(backup, "SELECT Name FROM Competitions"));
        Assert.NotEqual(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task FailedUpgradeChangesNothingAndLeavesNoBackup()
    {
        var expected = await ProbeSchemaAsync();
        var path = await CreateBaselineAsync("tampered.ost");
        await ScalarAsync(path, "CREATE TRIGGER Tamper AFTER INSERT ON RawTimingPackets BEGIN SELECT 1; END");
        var original = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<SeriesFileException>(() =>
            SqliteSeriesFileStore.MigrateAsync(path, 1, [new(1, "Probe table and column", Probe)], 2, [expected], CancellationToken.None));
        Assert.Contains("unexpected database structure", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal(1L, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Empty(Backups());
    }

    [Fact]
    public async Task UpgradeRejectsOrphanedCompetitionWithoutChangingBaseline()
    {
        var path = await CreateBaselineAsync("orphaned-competition.ost");
        await ScalarAsync(path, """
            PRAGMA foreign_keys = OFF;
            UPDATE Competitions SET SeriesId = '00000000-0000-0000-0000-000000000001';
            """);
        Assert.Equal(1L, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Equal("ok", await ScalarAsync(path, "PRAGMA integrity_check"));
        Assert.Equal("Competitions", await ScalarAsync(path, "PRAGMA foreign_key_check"));
        var original = await File.ReadAllBytesAsync(path);

        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await Assert.ThrowsAsync<SeriesUpgradeRequiredException>(() => workspace.OpenAsync(path));
        Assert.False(workspace.IsOpen);
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => workspace.OpenUpgradedAsync(path));
        Assert.Contains("violates a data rule", error.Message, StringComparison.Ordinal);
        Assert.False(workspace.IsOpen);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal(1L, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Empty(Backups());
    }

    [Fact]
    public async Task TamperedBaselineFailsTheRealUpgradeWithoutChangingTheFile()
    {
        var path = await CreateBaselineAsync("tampered-baseline.ost");
        await ScalarAsync(path, "DROP TRIGGER RawTimingPackets_NoUpdate");
        var original = await File.ReadAllBytesAsync(path);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.OpenUpgradedAsync(path));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal(1L, await ScalarAsync(path, "PRAGMA user_version"));
        Assert.Empty(Backups());
    }

    [Fact]
    public async Task MissingUpgradeStepIsRejectedWithoutChangingTheFile()
    {
        var path = await CreateBaselineAsync("gap.ost");
        var original = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<SeriesFileException>(() =>
            SqliteSeriesFileStore.MigrateAsync(path, 1, [new(2, "Second step only", Probe)], 3, [], CancellationToken.None));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Backups());
    }
}
