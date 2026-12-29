using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;
using static OpenSkiTime.Tests.BackupFixture;

namespace OpenSkiTime.Tests;

// The online backup service: a verified standalone snapshot per series, published without replacing anything, with a
// retention policy that deletes only files it can prove it created.
[Trait("Shard", "2")]
public sealed class SeriesBackupServiceTests : IDisposable
{
    private readonly BackupFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private SeriesBackupOptions Options(int attempts = 3) => new() { DestinationDirectory = _folder.Backups, MaxAttempts = attempts, RetryDelay = TimeSpan.Zero };

    // ---- Snapshot ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task BackupDuringCaptureHoldsPacketsAndAuditAndOpensWithoutWalFiles()
    {
        var path = _folder.PathFor("race.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, CaptureOpts(), "Synthetic operator");
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks + 9999999);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        await timing.ArmAsync(2, 1);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks + TimeSpan.FromSeconds(30).Ticks);
        await source.PulseAsync(1, TimeSpan.FromHours(12).Ticks + TimeSpan.FromSeconds(63).Ticks + 9999998);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.Finished);
        await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: timing.Snapshot!.Results[0].CompetitorId, Hundredths: 6300), "Operator", "Synthetic verified time");
        var live = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(3, live.Packets.Count);
        Assert.NotEmpty(live.Audit);

        await using var service = new SeriesBackupService(path, Options(), new ManualClock(T0));
        var result = await Within(service.RequestBackupAsync());

        Assert.True(File.Exists(result.Path));
        Assert.False(File.Exists(result.Path + "-wal"));
        Assert.False(File.Exists(result.Path + "-shm"));
        Assert.Equal("delete", await ScalarAsync(result.Path, "PRAGMA journal_mode"));
        await using var session = await new SqliteSeriesFileStore().OpenAsync(result.Path);
        var copy = await ((ITimingStore)session).ReadTimingAsync(list.Id);
        Assert.Equal(live.Packets.Select(x => (x.Sequence, Convert.ToHexString(x.Bytes))), copy.Packets.Select(x => (x.Sequence, Convert.ToHexString(x.Bytes))));
        Assert.Equal(live.Audit.Select(x => x.Id), copy.Audit.Select(x => x.Id));
        Assert.Equal(await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None), (await session.ReadAsync()).Id);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.GetDirectoryName(result.Path)!), x => x.EndsWith("-wal", StringComparison.Ordinal) || x.EndsWith("-shm", StringComparison.Ordinal) || x.EndsWith(".tmp", StringComparison.Ordinal));
        await timing.StopAsync();
    }

    [Fact]
    public async Task NamesUseSeriesIdAndTimestampAndNeverReplaceAnExistingFile()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        var directory = Path.Combine(_folder.Backups, id.ToString("N"));
        Directory.CreateDirectory(directory);
        // A manual backup that happens to use the name of the next automatic backup stays untouched.
        var manual = Path.Combine(directory, $"{id:N}-20260310-120000000.ost");
        await File.WriteAllTextAsync(manual, "manual copy", TestContext.Current.CancellationToken);
        var untouched = Path.Combine(directory, "my-own-backup.ost");
        await File.WriteAllTextAsync(untouched, "keep me", TestContext.Current.CancellationToken);

        await using var service = new SeriesBackupService(path, Options(), new ManualClock(T0));
        var first = await Within(service.RequestBackupAsync());
        var second = await Within(service.RequestBackupAsync());

        Assert.Equal(Path.Combine(directory, $"{id:N}-20260310-120000001.ost"), first.Path);
        Assert.Equal(Path.Combine(directory, $"{id:N}-20260310-120000002.ost"), second.Path);
        Assert.Equal("manual copy", await File.ReadAllTextAsync(manual, TestContext.Current.CancellationToken));
        Assert.Equal("keep me", await File.ReadAllTextAsync(untouched, TestContext.Current.CancellationToken));
        Assert.Equal(T0.AddMilliseconds(1), first.CreatedAt);
    }

    [Fact]
    public async Task EachSeriesHasItsOwnFolderAndTheDefaultIsLocalApplicationDataBackups()
    {
        var a = _folder.PathFor("a.ost"); var b = _folder.PathFor("b.ost");
        await SeedAsync(a); await SeedAsync(b);
        await using var one = new SeriesBackupService(a, Options(), new ManualClock(T0));
        await using var two = new SeriesBackupService(b, Options(), new ManualClock(T0));
        var first = await Within(one.RequestBackupAsync());
        var second = await Within(two.RequestBackupAsync());
        Assert.NotEqual(Path.GetDirectoryName(first.Path), Path.GetDirectoryName(second.Path));
        Assert.Equal(_folder.Backups, Path.GetDirectoryName(Path.GetDirectoryName(first.Path)));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime", "Backups"), SeriesBackupService.DefaultDirectory);
    }

    // ---- Verification -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-1)]
    [InlineData(999)]
    public async Task CopyWithAnUnsupportedSchemaVersionIsNeitherPublishedNorPrunes(int userVersion)
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        for (var i = 0; i < 13; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Within(service.RequestBackupAsync()); }
        var before = Backups(_folder.Backups);
        Assert.Equal(12, before.Length);

        await ExecuteAsync(path, $"PRAGMA user_version = {userVersion.ToString(CultureInfo.InvariantCulture)}");
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<SeriesFileException>(() => Within(service.RequestBackupAsync()));

        Assert.Equal(before, Backups(_folder.Backups));
        Assert.Empty(Directory.EnumerateFiles(_folder.Backups, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EveryConnectionOfTheServiceDistrustsTheSchema()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var connection = await SeriesBackupService.OpenReadOnlyAsync(path, CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema";
        Assert.Equal(0L, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        Assert.NotEqual(Guid.Empty, await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None));
    }

    // ---- Names ------------------------------------------------------------------------------------------------------

    [Fact]
    public void FileNamesAcceptOnlyAsciiDigitsAndTheSeriesOwnIdentity()
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");
        Assert.True(SeriesBackupService.TryParseFileName($"{id:N}-20260310-120000123.ost", id, out var at));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 12, 0, 0, 123, TimeSpan.Zero), at);
        // Arabic-Indic digits, full-width digits, other series, impossible dates and other extensions are ignored, not errors.
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-٢٠٢٦٠٣١٠-120000123.ost", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-20260310-１２００００１２３.ost", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{Guid.NewGuid():N}-20260310-120000123.ost", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-20261310-120000123.ost", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-20260310-246000123.ost", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-20260310-120000123.ost.owner", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-20260310-120000123.bak", id, out _));
        Assert.False(SeriesBackupService.TryParseFileName($"{id:N}-2026031-1120000123.ost", id, out _));
    }

    [Fact]
    public async Task FilesWithUnicodeDigitNamesAreIgnoredByRetention()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        var directory = Path.Combine(_folder.Backups, id.ToString("N"));
        Directory.CreateDirectory(directory);
        var strange = Path.Combine(directory, $"{id:N}-٢٠٢٦٠٣١٠-120000123.ost");
        await File.WriteAllTextAsync(strange, "x", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(strange + ".owner", "x", TestContext.Current.CancellationToken);
        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        for (var i = 0; i < 14; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Within(service.RequestBackupAsync()); }
        Assert.True(File.Exists(strange));
        Assert.Equal(13, Backups(_folder.Backups).Length); // 12 kept plus the ignored file
    }

    // ---- Retention --------------------------------------------------------------------------------------------------

    private static readonly string[] KeptExpected = ["inside-window", "new01", "new02", "new03", "new04", "new05", "new06", "new07", "new08", "new09", "new10", "new11", "new12"];

    [Fact]
    public void RetentionKeepsTheUnionOfTwelveNewestAndOnePerHourOfTheLastDay()
    {
        var now = new DateTimeOffset(2026, 3, 11, 12, 0, 0, TimeSpan.Zero);
        var list = new List<SeriesBackupService.Candidate>();
        for (var minute = 1; minute <= 12; minute++) { list.Add(new($"new{minute:00}", now.AddMinutes(-minute))); } // 12 newest
        list.Add(new("exactly-24h", now.AddHours(-24)));                 // 13th, boundary is exclusive: not kept
        list.Add(new("inside-window", now.AddHours(-23).AddMinutes(-30))); // kept: newest of its hour
        list.Add(new("inside-window-older", now.AddHours(-23).AddMinutes(-45))); // same hour, older: not kept
        list.Add(new("old", now.AddDays(-5)));
        var kept = SeriesBackupService.SelectKept(list, now);
        Assert.Equal(KeptExpected.OrderBy(x => x, StringComparer.Ordinal), kept.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void RetentionNeverEmptiesTheSetAndKeepsEverythingBelowTheLimit()
    {
        var now = new DateTimeOffset(2026, 3, 11, 12, 0, 0, TimeSpan.Zero);
        Assert.Empty(SeriesBackupService.SelectKept([], now));
        var ancient = new List<SeriesBackupService.Candidate> { new("a", now.AddYears(-1)) };
        Assert.Equal(["a"], SeriesBackupService.SelectKept(ancient, now));
        // A backup stamped in the future (the clock was set back) is the newest, not an error.
        var future = new List<SeriesBackupService.Candidate> { new("future", now.AddHours(2)), new("past", now.AddDays(-9)) };
        Assert.Contains("future", SeriesBackupService.SelectKept(future, now));
    }

    [Fact]
    public async Task ThirtySixHoursOfHalfHourlyBackupsRotateToTheExpectedFiles()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        // k = 0..71: one backup every 30 minutes, the first at 12:00 UTC (on the hour).
        for (var k = 0; k < 72; k++)
        {
            clock.Set(T0.AddMinutes(30 * k));
            await Within(service.RequestBackupAsync());
        }
        // Worked out by hand. The last backup k=71 is at +35.5 h; the window opens after +11.5 h, so k >= 24 count. Every
        // hour of the window holds an on-the-hour and a half-past backup; the half-past one (odd k) is the newest of its
        // hour: k = 25, 27 ... 71 (24 files). The twelve newest are k = 60..71, which adds the even k = 60, 62 ... 70.
        var expected = Enumerable.Range(0, 72).Where(k => (k >= 25 && k % 2 == 1) || k >= 60).ToArray();
        Assert.Equal(30, expected.Length);
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        var names = Backups(_folder.Backups).Select(Path.GetFileName).ToArray();
        Assert.Equal(expected.Select(k => SeriesBackupService.FileName(id, T0.AddMinutes(30 * k))).OrderBy(x => x, StringComparer.Ordinal), names);
        Assert.Equal(30, Directory.EnumerateFiles(_folder.Backups, "*.owner", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task DailyBackupsKeepTheTwelveNewest()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        for (var day = 0; day < 20; day++) { clock.Set(T0.AddDays(day)); await Within(service.RequestBackupAsync()); }
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        Assert.Equal(Enumerable.Range(8, 12).Select(day => SeriesBackupService.FileName(id, T0.AddDays(day))).OrderBy(x => x, StringComparer.Ordinal),
            Backups(_folder.Backups).Select(Path.GetFileName));
    }

    [Fact]
    public async Task RetentionNeverTouchesManualUnrelatedOrUnprovenFiles()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        var directory = Path.Combine(_folder.Backups, id.ToString("N"));
        Directory.CreateDirectory(directory);
        var other = Guid.NewGuid();
        var files = new[]
        {
            Path.Combine(directory, "manual.ost"),
            Path.Combine(directory, $"{id:N}-20200101-000000000.ost"),          // our naming, but no ownership record
            Path.Combine(directory, $"{other:N}-20200101-000000000.ost"),       // another series' name
            Path.Combine(directory, "notes.txt"),
        };
        foreach (var file in files) { await File.WriteAllTextAsync(file, "manual", TestContext.Current.CancellationToken); }
        var folderOfOther = Path.Combine(_folder.Backups, other.ToString("N"));
        Directory.CreateDirectory(folderOfOther);
        var foreign = Path.Combine(folderOfOther, $"{other:N}-20200101-000000000.ost");
        await File.WriteAllTextAsync(foreign, "other series", TestContext.Current.CancellationToken);

        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        for (var i = 0; i < 20; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Within(service.RequestBackupAsync()); }

        foreach (var file in files.Append(foreign)) { Assert.True(File.Exists(file), file); }
        Assert.Equal(12, Directory.EnumerateFiles(directory, "*.owner").Count());
    }

    [Fact]
    public async Task ARecordedBackupWhoseContentChangedIsKept()
    {
        var (service, clock, path, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            await File.AppendAllTextAsync(oldest, "x", TestContext.Current.CancellationToken); // not what was recorded any more
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await Within(service.RequestBackupAsync());
            Assert.True(File.Exists(oldest));
            Assert.Equal(1, result.KeptUnproven);
            Assert.Equal(0, result.Pruned);
            Assert.True(File.Exists(path));
        }
    }

    [Fact]
    public async Task AFileReplacedDuringRotationIsKeptEvenWithIdenticalSizeAndTimestamps()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            var size = new FileInfo(oldest).Length;
            var written = File.GetLastWriteTimeUtc(oldest);
            var created = File.GetCreationTimeUtc(oldest);
            var movedAside = oldest + ".original";
            // Between the ownership check and the deletion the file is swapped for a different one of the same size.
            service.AfterRetentionCheckHookForTesting = file =>
            {
                if (file != oldest) { return Task.CompletedTask; }
                File.Move(oldest, movedAside);
                File.WriteAllBytes(oldest, new byte[size]);
                File.SetLastWriteTimeUtc(oldest, written);
                File.SetCreationTimeUtc(oldest, created);
                return Task.CompletedTask;
            };
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await Within(service.RequestBackupAsync());
            Assert.True(File.Exists(oldest));
            Assert.Equal(size, new FileInfo(oldest).Length);
            Assert.All(await File.ReadAllBytesAsync(oldest, TestContext.Current.CancellationToken), b => Assert.Equal(0, b));
            Assert.Equal(0, result.Pruned);
            Assert.Equal(1, result.KeptUnproven);
        }
    }

    [Fact]
    public async Task AFileReplacedBeforeTheCheckWithIdenticalSizeAndTimestampsIsKept()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            var size = new FileInfo(oldest).Length;
            var written = File.GetLastWriteTimeUtc(oldest);
            service.BeforeRetentionCheckHookForTesting = file =>
            {
                if (file != oldest) { return Task.CompletedTask; }
                File.Delete(oldest);
                File.WriteAllBytes(oldest, new byte[size]);
                File.SetLastWriteTimeUtc(oldest, written);
                return Task.CompletedTask;
            };
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await Within(service.RequestBackupAsync());
            Assert.True(File.Exists(oldest));
            Assert.Equal(0, result.Pruned);
            Assert.Equal(1, result.KeptUnproven);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AByteIdenticalReplacementWithTheOriginalRecordInPlaceIsKept(bool duringTheCheck)
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            var bytes = await File.ReadAllBytesAsync(oldest, TestContext.Current.CancellationToken);
            var written = File.GetLastWriteTimeUtc(oldest);
            var created = File.GetCreationTimeUtc(oldest);
            Task Replace(string file)
            {
                if (file != oldest) { return Task.CompletedTask; }
                File.Move(oldest, oldest + ".original"); // the operator's own copy: same content, size and timestamps, another file
                File.WriteAllBytes(oldest, bytes);
                File.SetLastWriteTimeUtc(oldest, written);
                File.SetCreationTimeUtc(oldest, created);
                return Task.CompletedTask;
            }
            if (duringTheCheck) { service.AfterRetentionCheckHookForTesting = Replace; }
            else { await Replace(oldest); }
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await Within(service.RequestBackupAsync());
            Assert.True(File.Exists(oldest));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(oldest, TestContext.Current.CancellationToken));
            Assert.Equal(0, result.Pruned);
            Assert.Equal(1, result.KeptUnproven);
        }
    }

    [Fact]
    public async Task TheBackupOfTheRequestSurvivesAClockThatMovedBackwards()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var clock = new ManualClock(T0.AddMinutes(30));
        await using var service = new SeriesBackupService(path, Options(1), clock);
        for (var i = 0; i < 13; i++) { clock.Set(T0.AddMinutes(30).AddSeconds(i)); await Within(service.RequestBackupAsync()); }
        clock.Set(T0.AddMinutes(30).AddSeconds(-30)); // the same hour, earlier than every backup so far

        var result = await Within(service.RequestBackupAsync());
        Assert.True(File.Exists(result.Path));
        await using (await new SqliteSeriesFileStore().OpenAsync(result.Path, TestContext.Current.CancellationToken)) { }
        Assert.Contains(result.Path, Backups(_folder.Backups));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string target, IntPtr security);

    [Fact]
    public void MaintenancePinAllowsWritersButBlocksReplacementUntilDisposed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Maintenance requires Windows file identity.");
        var file = _folder.PathFor("pinned.ost");
        var moved = _folder.PathFor("moved.ost");
        File.WriteAllText(file, "synthetic");
        using (var pin = OwnedFileHandle.Pin(file))
        {
            Assert.NotNull(pin?.Identity);
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
            Assert.Throws<IOException>(() => File.Move(file, moved));
        }
        File.Move(file, moved);
        Assert.True(File.Exists(moved));
        Assert.True(CreateHardLinkW(file, moved, IntPtr.Zero));
        Assert.Null(OwnedFileHandle.Pin(moved));
        Assert.Null(OwnedFileHandle.Pin(file));
    }

    [Fact]
    public void FileIdentityUsesTheNativeLayoutAndTellsFilesApart()
    {
        Assert.Equal(52, System.Runtime.InteropServices.Marshal.SizeOf<OwnedFileHandle.ByHandleFileInformation>());
        if (!OperatingSystem.IsWindows()) { return; }
        var one = _folder.PathFor("one.bin");
        var two = _folder.PathFor("two.bin");
        File.WriteAllText(one, "same");
        File.WriteAllText(two, "same");
        using var first = OwnedFileHandle.Open(one)!;
        using var again = OwnedFileHandle.Open(one)!;
        using var other = OwnedFileHandle.Open(two)!;
        Assert.NotNull(first.Identity);
        Assert.Equal(first.Identity, again.Identity);
        Assert.NotEqual(first.Identity, other.Identity);
        Assert.NotEqual("00000000", first.Identity![..8]); // the volume serial number is read
        Assert.True(first.IsStillAt(one));
        Assert.False(first.IsStillAt(two));
    }

    [Fact]
    public async Task AFailedPublicationRacingAnExistingFileLeavesNoRecordBehind()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        var clock = new ManualClock(T0);
        await using var service = new SeriesBackupService(path, Options(1), clock);
        var destination = Path.Combine(_folder.Backups, id.ToString("N"), SeriesBackupService.FileName(id, T0));
        // Another process creates the destination after the name was chosen, before the copy is moved into place.
        service.BeforePublishHookForTesting = (_, _) => { File.WriteAllText(destination, "manual"); return Task.CompletedTask; };
        await Assert.ThrowsAsync<SeriesFileException>(() => Within(service.RequestBackupAsync()));
        Assert.Equal("manual", await File.ReadAllTextAsync(destination, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(destination + ".owner"));
    }

    [Fact]
    public async Task AnUntouchedOldBackupIsDeletedTogetherWithItsRecord()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await Within(service.RequestBackupAsync());
            Assert.Equal(1, result.Pruned);
            Assert.False(File.Exists(oldest));
            Assert.False(File.Exists(oldest + ".owner"));
            Assert.Equal(12, Backups(directory).Length);
            Assert.True(File.Exists(result.Path));
        }
    }

    [Fact]
    public async Task AnOldBackupHeldOpenElsewhereIsKeptNotForced()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(12);
        await using (service)
        {
            var oldest = Backups(directory).First();
            await using (new FileStream(oldest, FileMode.Open, FileAccess.Read, FileShare.Read)) // no delete sharing
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                var result = await Within(service.RequestBackupAsync());
                Assert.Equal(0, result.Pruned);
            }
            Assert.True(File.Exists(oldest));
        }
    }

    private async Task<(SeriesBackupService Service, ManualClock Clock, string Path, string Directory)> ServiceWithBackupsAsync(int count)
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var clock = new ManualClock(T0);
        var service = new SeriesBackupService(path, Options(1), clock);
        for (var i = 0; i < count; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Within(service.RequestBackupAsync()); }
        var id = await SeriesBackupService.ReadSeriesIdAsync(path, CancellationToken.None);
        return (service, clock, path, Path.Combine(_folder.Backups, id.ToString("N")));
    }

    private static string[] Backups(string directory) => BackupFixture.Backups(directory);

    // ---- Failures ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task MissingOrUnusableDestinationFailsAndKeepsEarlierBackups()
    {
        var (service, clock, path, directory) = await ServiceWithBackupsAsync(3);
        await service.DisposeAsync();
        var before = Backups(directory).Select(f => (f, File.ReadAllBytes(f))).ToArray();

        // The destination folder cannot be created because its parent is a file.
        var blocker = _folder.PathFor("not-a-folder");
        await File.WriteAllTextAsync(blocker, "file", TestContext.Current.CancellationToken);
        await using var blocked = new SeriesBackupService(path, new SeriesBackupOptions { DestinationDirectory = Path.Combine(blocker, "sub"), MaxAttempts = 2, RetryDelay = TimeSpan.Zero }, clock);
        await Assert.ThrowsAsync<SeriesFileException>(() => Within(blocked.RequestBackupAsync()));

        // The series file itself is missing.
        await using var missing = new SeriesBackupService(_folder.PathFor("gone.ost"), Options(), clock);
        await Assert.ThrowsAsync<SeriesFileException>(() => Within(missing.RequestBackupAsync()));

        Assert.Equal(before.Select(x => x.f), Backups(directory));
        Assert.All(before, x => Assert.Equal(x.Item2, File.ReadAllBytes(x.f)));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), "disk full")]
    [InlineData(unchecked((int)0x80070020), "file locked")]
    public async Task FullOrLockedDestinationIsNeverAcknowledgedAndLeavesNoPartialFile(int hresult, string reason)
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(3);
        await using (service)
        {
            var before = Backups(directory);
            var attempts = 0;
            service.BeforePublishHookForTesting = (_, _) => { attempts++; throw new IOException(reason, hresult); };
            clock.Advance(TimeSpan.FromMinutes(1));
            await Assert.ThrowsAsync<SeriesFileException>(() => Within(service.RequestBackupAsync()));
            Assert.Equal(1, attempts); // Options(1): a single attempt
            Assert.Equal(before, Backups(directory));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
            Assert.Equal(before.Length, Directory.EnumerateFiles(directory, "*.owner").Count());
        }
    }

    [Fact]
    public async Task BackupWaitsForATransientSourceLockBeforeCopyingPages()
    {
        var path = _folder.PathFor("race.ost");
        var list = await SeedAsync(path);
        var destination = _folder.PathFor("waiting.ost");
        using var db = new SqliteConnection(SqliteSeriesFileStore.ConnectionString(path, SqliteOpenMode.ReadWrite));
        db.Open();
        using var command = db.CreateCommand();
        // An exclusive rollback-journal writer prevents a new reader from opening a snapshot.
        // Unlike a WAL recovery race, the lock can be held until the copy has started.
        command.CommandText = "PRAGMA journal_mode=DELETE; BEGIN EXCLUSIVE";
        command.ExecuteNonQuery();
        var copy = Task.Run(() => SqliteSeriesFileStore.CopyDatabaseAsync(path, destination, CancellationToken.None, verify: true));
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!copy.IsCompleted && !Directory.EnumerateFiles(Path.GetDirectoryName(destination)!, ".waiting.ost.*.tmp").Any())
            {
                Assert.True(started.Elapsed < Limit);
                await Task.Delay(10);
            }
            await Task.WhenAny(copy, Task.Delay(250));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            command.CommandText = "ROLLBACK";
            command.ExecuteNonQuery();
        }
        await Within(copy);
        await using var reopened = await new SqliteSeriesFileStore().OpenAsync(destination);
        Assert.Equal(list.Plan.CompetitionId, Assert.Single((await reopened.ReadAsync()).Competitions).Id);
    }

    [Fact]
    public async Task BusyDatabaseIsRetriedAFixedNumberOfTimesThenReported()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(2);
        await using (service)
        {
            var before = Backups(directory);
            var inner = new SeriesBackupService(_folder.PathFor("race.ost"), Options(4), clock);
            await using (inner)
            {
                var attempts = new List<int>();
                inner.AttemptHookForTesting = (attempt, _) => { attempts.Add(attempt); throw new SqliteException("database is locked", 5); };
                clock.Advance(TimeSpan.FromMinutes(1));
                var failure = await Assert.ThrowsAsync<SeriesFileException>(() => Within(inner.RequestBackupAsync()));
                Assert.Contains("busy", failure.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal([1, 2, 3, 4], attempts);
                Assert.Equal(before, Backups(directory));
            }
        }
    }

    [Fact]
    public async Task ABusyDatabaseThatRecoversIsBackedUpOnTheRetry()
    {
        var (service, clock, _, directory) = await ServiceWithBackupsAsync(1);
        await using (service)
        {
            var attempts = 0;
            service.AttemptHookForTesting = (_, _) => { if (++attempts < 3) { throw new SqliteException("database is locked", 5); } return Task.CompletedTask; };
            var inner = new SeriesBackupService(_folder.PathFor("race.ost"), Options(4), clock);
            await using (inner)
            {
                inner.AttemptHookForTesting = service.AttemptHookForTesting;
                clock.Advance(TimeSpan.FromMinutes(1));
                var result = await Within(inner.RequestBackupAsync());
                Assert.Equal(3, attempts);
                Assert.True(File.Exists(result.Path));
                Assert.Equal(2, Backups(directory).Length);
            }
        }
    }

    [Fact]
    public async Task ExtendedBusyCodesAreRetriedLikeTheirPrimaryCode()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, Options(3), new ManualClock(T0));
        var attempts = 0;
        service.AttemptHookForTesting = (_, _) => { if (++attempts == 1) { throw new SqliteException("busy recovery", 261); } return Task.CompletedTask; };
        Assert.True(File.Exists((await Within(service.RequestBackupAsync())).Path));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ErrorsThatRetryingCannotFixAreNotRetried()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, Options(5), new ManualClock(T0));
        var attempts = 0;
        service.AttemptHookForTesting = (_, _) => { attempts++; throw new SeriesFileException("unsupported"); };
        await Assert.ThrowsAsync<SeriesFileException>(() => Within(service.RequestBackupAsync()));
        Assert.Equal(1, attempts);
    }

    // ---- Requests ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RepeatedRequestsWhileACopyRunsShareOneFollowUpBackup()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, new SeriesBackupOptions { DestinationDirectory = _folder.Backups }); // production retry defaults
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        service.AttemptHookForTesting = async (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) { entered.TrySetResult(); await release.Task.WaitAsync(Limit, CancellationToken.None); }
        };

        var first = service.RequestBackupAsync();
        await Within(entered.Task);
        var later = Enumerable.Range(0, 8).Select(_ => service.RequestBackupAsync()).ToArray();
        release.SetResult();
        var firstResult = await Within(first);
        var results = await Within(Task.WhenAll(later));

        Assert.Equal(2, Volatile.Read(ref attempts)); // one running copy and one shared follow-up
        Assert.Single(results.Select(x => x.Path).Distinct());
        Assert.NotEqual(firstResult.Path, results[0].Path);
        Assert.Equal(2, Backups(_folder.Backups).Length);
    }

    [Fact]
    public async Task ACancelledTokenStartsNoJob()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, Options(), new ManualClock(T0));
        var attempts = 0;
        service.AttemptHookForTesting = (_, _) => { attempts++; return Task.CompletedTask; };
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RequestBackupAsync(cancelled.Token));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, attempts);
        Assert.Empty(Backups(_folder.Backups));
        Assert.EndsWith(".ost", (await Within(service.RequestBackupAsync())).Path, StringComparison.Ordinal); // still usable
    }

    [Fact]
    public async Task CancellingTheOnlyCallerStopsTheCopyAndLeavesNothingBehind()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, Options(), new ManualClock(T0));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AttemptHookForTesting = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        using var cts = new CancellationTokenSource();
        var request = service.RequestBackupAsync(cts.Token);
        await Within(entered.Task);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(request));

        service.AttemptHookForTesting = null;
        var next = await Within(service.RequestBackupAsync()); // the job was cancelled, so the next request runs
        Assert.True(File.Exists(next.Path));
        Assert.Single(Backups(_folder.Backups));
        Assert.Empty(Directory.EnumerateFiles(_folder.Backups, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OneCallerCancellingDoesNotCancelTheJobOfTheOthers()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        await using var service = new SeriesBackupService(path, Options(), new ManualClock(T0));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        service.AttemptHookForTesting = async (_, ct) => { Interlocked.Increment(ref attempts); entered.TrySetResult(); await release.Task.WaitAsync(Limit, ct); };
        using var first = new CancellationTokenSource();
        var running = service.RequestBackupAsync(first.Token); // occupies the running job
        await Within(entered.Task);
        // Both callers now share the one follow-up job.
        using var impatient = new CancellationTokenSource();
        var quitter = service.RequestBackupAsync(impatient.Token);
        var patient = service.RequestBackupAsync();
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(quitter));
        release.SetResult();
        Assert.True(File.Exists((await Within(running)).Path));
        Assert.True(File.Exists((await Within(patient)).Path)); // the shared job was not cancelled by the one caller leaving
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task AFailureAfterEveryCallerCancelledIsObserved()
    {
        var path = _folder.PathFor("race.ost");
        await SeedAsync(path);
        var injected = new IOException("synthetic failure after cancellation");
        var unobserved = 0;
        // Finalization is process-wide. Other scenarios can also have faulted tasks.
        void Collect(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.Flatten().InnerExceptions.Any(ex => ReferenceEquals(ex.GetBaseException(), injected)))
            { Interlocked.Increment(ref unobserved); }
        }
        TaskScheduler.UnobservedTaskException += Collect;
        try
        {
            var service = new SeriesBackupService(path, Options(1), new ManualClock(T0));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The copy ignores the cancellation and then fails: nobody is waiting for the result any more.
            service.AttemptHookForTesting = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Limit, CancellationToken.None);
                throw injected;
            };
            using var cts = new CancellationTokenSource();
            var request = service.RequestBackupAsync(cts.Token);
            await Within(entered.Task);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(request));
            release.SetResult();
            await Within(service.DisposeAsync().AsTask());
            for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally { TaskScheduler.UnobservedTaskException -= Collect; }
    }

    [Fact]
    public async Task OptionsAreValidated()
    {
        var path = _folder.PathFor("race.ost");
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeriesBackupService(path, new SeriesBackupOptions { RetryDelay = TimeSpan.FromMilliseconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeriesBackupService(path, new SeriesBackupOptions { MaxAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeriesBackupService(path, new SeriesBackupOptions { MaxAttempts = 11 }));
        Assert.Throws<ArgumentException>(() => new SeriesBackupService(path, new SeriesBackupOptions { DestinationDirectory = "  " }));
        Assert.Throws<ArgumentException>(() => new SeriesBackupService(" "));
        await using var valid = new SeriesBackupService(path, new SeriesBackupOptions { RetryDelay = TimeSpan.Zero });
        await valid.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => valid.RequestBackupAsync());
    }

    // ---- Concurrent capture -----------------------------------------------------------------------------------------

    [Fact]
    public async Task CaptureStaysDurableAndEverySnapshotIsConsistentWhileBackupsRun()
    {
        var path = _folder.PathFor("race.ost");
        var list = await SeedAsync(path);
        var (session, store, capture) = await BeginCaptureAsync(path, list.Id);
        await using var sessionScope = session;
        await using var captureScope = new EndCaptureOnDispose(store, capture);
        // Production retry defaults, real clock.
        await using var service = new SeriesBackupService(path, new SeriesBackupOptions { DestinationDirectory = _folder.Backups });
        const int packets = 120;
        var acknowledged = 0;
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= packets; i++)
            {
                await store.AppendRawAsync(TimingRulesTests.Packet(capture, i, $"0001* C0 12:00:{i % 60:00}.0000\r"));
                Interlocked.Increment(ref acknowledged);
            }
        }, TestContext.Current.CancellationToken);
        var requests = new List<Task<SeriesBackupResult>>();
        while (!writer.IsCompleted)
        {
            requests.Add(service.RequestBackupAsync());
            await Task.WhenAny(requests[^1], writer).WaitAsync(Limit);
        }
        await Within(writer); // surfaces a failed writer instead of hanging
        requests.Add(service.RequestBackupAsync());
        await Within(Task.WhenAll(requests));
        var published = Backups(_folder.Backups); // retention may already have removed the oldest

        Assert.NotEmpty(published);
        Assert.Equal(packets, (await store.ReadTimingAsync(list.Id)).Packets.Count);
        var lastCount = -1;
        foreach (var file in published.OrderBy(x => x, StringComparer.Ordinal))
        {
            await using var copy = await new SqliteSeriesFileStore().OpenAsync(file);
            var read = await ((ITimingStore)copy).ReadTimingAsync(list.Id);
            // A consistent snapshot: the acknowledged packets up to some point, in order, without gaps.
            Assert.Equal(Enumerable.Range(1, read.Packets.Count).Select(x => (long)x), read.Packets.Select(x => x.Sequence));
            Assert.True(read.Packets.Count >= lastCount, "Later snapshots never hold less than earlier ones.");
            lastCount = read.Packets.Count;
            Assert.False(File.Exists(file + "-wal"));
        }
        Assert.Equal(packets, lastCount); // the request made after the last acknowledgement holds everything
        Assert.Equal(packets, Volatile.Read(ref acknowledged));
    }
}
