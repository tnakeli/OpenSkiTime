using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class CustomPdfTests : IDisposable
{
    private static readonly DateOnly s_date = new(2026, 12, 12);
    private static readonly DateTimeOffset s_at = new(2026, 12, 12, 12, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset s_later = s_at.AddMinutes(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-CustomPdf-" + Guid.NewGuid().ToString("N"));
    public CustomPdfTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    // A synthetic PDF: the %PDF- prefix and a marker so every document has distinct bytes. It is not rendered, only stored and hashed.
    private static byte[] Pdf(string marker, int padding = 0) =>
        [.. Encoding.ASCII.GetBytes("%PDF-1.4\n% synthetic " + marker + "\n"), .. new byte[padding], .. "\n%%EOF\n"u8.ToArray()];

    private async Task<(SeriesWorkspace Workspace, string Path, SeriesDetails Series)> NewSeriesAsync(string name = "race.ost")
    {
        var path = Path.Combine(_root, name);
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await workspace.CreateAsync(path, new("Synthetic series", "Test location", "Test club", s_date, s_date, "FIN", "2026/27"),
            [new("First race", "First", s_date, Discipline.Slalom, RaceType.Club, 1, 0),
             new("Second race", "Second", s_date, Discipline.Slalom, RaceType.Club, 1, 0)]);
        return (workspace, path, series);
    }

    [Fact]
    public async Task EmbeddedBytesNameAndScopeSurviveReopenAndBackupAfterTheOriginalFileIsDeleted()
    {
        var (workspace, path, series) = await NewSeriesAsync();
        await using var _ = workspace;
        var first = series.Competitions.Single(x => x.Values.ShortLabel == "First").Id;
        var source = Path.Combine(_root, "Entry Rules (final).pdf");
        var bytes = Pdf("entry rules", 4096);
        await File.WriteAllBytesAsync(source, bytes);
        var seriesId = Guid.NewGuid();
        var competitionId = Guid.NewGuid();
        await workspace.AddCustomPdfForFileAsync(path, seriesId, "  Entry rules  ", CustomPdfScope.Series, null, source, bytes, s_at);
        await workspace.AddCustomPdfForFileAsync(path, competitionId, "Course map", CustomPdfScope.Competition, first, "map.pdf", Pdf("map"), s_at);
        File.Delete(source);

        await workspace.CloseAsync();
        await workspace.OpenAsync(path);
        var settings = await workspace.ReadPdfFactoryAsync();
        var info = settings.CustomPdfs.Single(x => x.Id == seriesId);
        Assert.Equal("Entry rules", info.Title);
        Assert.Equal(CustomPdfScope.Series, info.Scope);
        Assert.Null(info.CompetitionId);
        // Only the name part is stored, never the machine path of the source.
        Assert.Equal("Entry Rules (final).pdf", info.OriginalFileName);
        Assert.Equal("Entry Rules _final.pdf", info.LiveFileName);
        Assert.Equal(bytes.Length, info.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), info.Sha256);
        Assert.False(info.Live);
        var map = settings.CustomPdfs.Single(x => x.Id == competitionId);
        Assert.Equal((CustomPdfScope.Competition, first), (map.Scope, map.CompetitionId));
        Assert.Empty(settings.LiveReports);
        Assert.Equal(bytes, (await workspace.ReadCustomPdfForFileAsync(path, seriesId)).Bytes);

        var backup = Path.Combine(_root, "transfer.ost");
        await workspace.BackupAsync(backup);
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await other.OpenAsync(backup);
        var copied = await other.ReadPdfFactoryAsync();
        Assert.Equal(settings.CustomPdfs, copied.CustomPdfs);
        Assert.Equal(bytes, (await other.ReadCustomPdfForFileAsync(backup, seriesId)).Bytes);
        Assert.Equal(Pdf("map"), (await other.ReadCustomPdfForFileAsync(backup, competitionId)).Bytes);

        SqliteConnection.ClearAllPools();
        var raw = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(path));
        Assert.DoesNotContain(_root, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FilesWithoutThePdfFactoryTableOpenUnchangedAndListNoCustomPdfs()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await workspace.CloseAsync();
        SqliteConnection.ClearAllPools();
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));
        await workspace.OpenAsync(path);
        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.Empty(settings.CustomPdfs);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ReadCustomPdfForFileAsync(path, Guid.NewGuid()));
        await workspace.CloseAsync();
        SqliteConnection.ClearAllPools();
        // Opening and reading never creates the optional extension: the file is byte-for-byte what it was.
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(path)));
        await using var connection = new SqliteConnection("Data Source=" + path + ";Mode=ReadOnly");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name='PdfFactory'";
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        await workspace.DisposeAsync();
    }

    [Fact]
    public async Task AFileWithCustomPdfsStillPassesTheSchemaCheckAndKeepsRaceData()
    {
        var (workspace, path, series) = await NewSeriesAsync();
        await using var _ = workspace;
        await workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "Rules", CustomPdfScope.Series, null, "rules.pdf", Pdf("rules"), s_at);
        await workspace.CloseAsync();
        var reopened = await workspace.OpenAsync(path);
        Assert.Equal(series.Id, reopened.Id);
        Assert.Equal(series.Competitions.Select(x => x.Id).Order(), reopened.Competitions.Select(x => x.Id).Order());
        Assert.Equal(series.Revision, reopened.Revision);
    }

    [Fact]
    public async Task AddingNeverSelectsLiveAndLiveSelectionFollowsTheSameMechanismAsReports()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var added = await workspace.AddCustomPdfForFileAsync(path, id, "Rules", CustomPdfScope.Series, null, "rules.pdf", Pdf("rules"), s_at);
        Assert.False((await workspace.ReadPdfFactoryAsync()).CustomPdfs.Single().Live);
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true);
        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.True(settings.CustomPdfs.Single().Live);
        Assert.Equal(["custom/" + id.ToString("N")], settings.LiveReports);
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, false);
        Assert.False((await workspace.ReadPdfFactoryAsync()).CustomPdfs.Single().Live);
        Assert.Empty((await workspace.ReadPdfFactoryAsync()).LiveReports);
    }

    [Fact]
    public async Task RenameAndReplaceKeepScopeAndLiveWhileRemoveDeletesBytesAndSelection()
    {
        var (workspace, path, series) = await NewSeriesAsync();
        await using var _ = workspace;
        var second = series.Competitions.Single(x => x.Values.ShortLabel == "Second").Id;
        var id = Guid.NewGuid();
        var added = await workspace.AddCustomPdfForFileAsync(path, id, "Bulletin", CustomPdfScope.Competition, second, "bulletin v1.pdf", Pdf("one"), s_at);
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true);

        var renamed = await workspace.RenameCustomPdfForFileAsync(path, id, " Bulletin 2 ", s_later);
        Assert.Equal("Bulletin 2", renamed.Title);
        var replacementBytes = Pdf("two", 100);
        var replaced = await workspace.ReplaceCustomPdfForFileAsync(path, id, "bulletin v2.pdf", replacementBytes, s_later.AddMinutes(1));
        Assert.Equal("bulletin v2.pdf", replaced.OriginalFileName);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(replacementBytes)), replaced.Sha256);
        Assert.Equal(s_at, replaced.AddedAt);

        await workspace.CloseAsync();
        await workspace.OpenAsync(path);
        var settings = await workspace.ReadPdfFactoryAsync();
        var stored = settings.CustomPdfs.Single();
        // Replacing clears Live: new bytes are never published without a fresh Live choice, and no orphan Live row remains.
        Assert.Equal(("Bulletin 2", CustomPdfScope.Competition, second, "bulletin v2.pdf", false), (stored.Title, stored.Scope, stored.CompetitionId, stored.OriginalFileName, stored.Live));
        Assert.Empty(settings.LiveReports);
        Assert.Equal(0, await RowCountAsync(path, "live/custom%"));
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true);
        Assert.True((await workspace.ReadPdfFactoryAsync()).CustomPdfs.Single().Live);
        Assert.Equal(replacementBytes, (await workspace.ReadCustomPdfForFileAsync(path, id)).Bytes);

        await workspace.RemoveCustomPdfForFileAsync(path, id);
        settings = await workspace.ReadPdfFactoryAsync();
        Assert.Empty(settings.CustomPdfs);
        Assert.Empty(settings.LiveReports);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ReadCustomPdfForFileAsync(path, id));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RemoveCustomPdfForFileAsync(path, id));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RenameCustomPdfForFileAsync(path, id, "Late", s_later));
        // A Live choice for a removed PDF fails instead of leaving an orphan row.
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SetPdfLiveForFileAsync(path, added.ReportId, true));
        Assert.Empty((await workspace.ReadPdfFactoryAsync()).LiveReports);
        Assert.Equal(0, await RowCountAsync(path, "custom%"));
        Assert.Equal(0, await RowCountAsync(path, "live/custom%"));
    }

    [Fact]
    public async Task InvalidReplacementOrRenameLeavesTheStoredPdfUnchanged()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var original = Pdf("keep");
        await workspace.AddCustomPdfForFileAsync(path, id, "Keep", CustomPdfScope.Series, null, "keep.pdf", original, s_at);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ReplaceCustomPdfForFileAsync(path, id, "bad.pdf", "<html>"u8.ToArray(), s_later));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RenameCustomPdfForFileAsync(path, id, "bad <title>", s_later));
        var stored = (await workspace.ReadCustomPdfForFileAsync(path, id));
        Assert.Equal(original, stored.Bytes);
        Assert.Equal(("Keep", "keep.pdf", s_at), (stored.Info.Title, stored.Info.OriginalFileName, stored.Info.UpdatedAt));
    }

    [Fact]
    public async Task InvalidAndOversizedInputsAreRejectedWithActionableErrorsAndStoreNothing()
    {
        var (workspace, path, series) = await NewSeriesAsync();
        await using var _ = workspace;
        Task<CustomPdfInfo> Add(string title, byte[] bytes, CustomPdfScope scope = CustomPdfScope.Series, Guid? competition = null, string file = "a.pdf")
            => workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), title, scope, competition, file, bytes, s_at);
        var tooLarge = Pdf("big", CustomPdfRules.MaxDocumentBytes);
        Assert.Contains("10 MiB", (await Assert.ThrowsAsync<DomainValidationException>(() => Add("Big", tooLarge))).Message);
        Assert.Contains("%PDF-", (await Assert.ThrowsAsync<DomainValidationException>(() => Add("Text", "plain text file"u8.ToArray()))).Message);
        Assert.Contains("empty", (await Assert.ThrowsAsync<DomainValidationException>(() => Add("Empty", []))).Message);
        Assert.Contains("title", (await Assert.ThrowsAsync<DomainValidationException>(() => Add("  ", Pdf("x")))).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("title", (await Assert.ThrowsAsync<DomainValidationException>(() => Add(new string('x', 101), Pdf("x")))).Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<DomainValidationException>(() => Add("Scope", Pdf("x"), CustomPdfScope.Competition, null));
        await Assert.ThrowsAsync<DomainValidationException>(() => Add("Scope", Pdf("x"), CustomPdfScope.Series, series.Competitions[0].Id));
        Assert.Contains("competition no longer exists", (await Assert.ThrowsAsync<DomainValidationException>(
            () => Add("Scope", Pdf("x"), CustomPdfScope.Competition, Guid.NewGuid()))).Message);
        await Assert.ThrowsAsync<DomainValidationException>(() => Add("Name", Pdf("x"), file: ""));
        Assert.Empty((await workspace.ReadPdfFactoryAsync()).CustomPdfs);
        // Exactly 10 MiB is accepted.
        var exact = Pdf("exact");
        exact = [.. exact[..^7], .. new byte[CustomPdfRules.MaxDocumentBytes - exact.Length], .. exact[^7..]];
        Assert.Equal(CustomPdfRules.MaxDocumentBytes, exact.Length);
        Assert.Equal(CustomPdfRules.MaxDocumentBytes, (await Add("Exact", exact)).Length);
    }

    [Fact]
    public async Task ASeriesHoldsAtMostFortyCustomPdfs()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        for (var i = 0; i < CustomPdfRules.MaxPerSeries; i++)
        { await workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "Doc " + i, CustomPdfScope.Series, null, "d" + i + ".pdf", Pdf("d" + i), s_at); }
        var error = await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "One more", CustomPdfScope.Series, null, "more.pdf", Pdf("more"), s_at));
        Assert.Contains("40", error.Message);
        Assert.Equal(CustomPdfRules.MaxPerSeries, (await workspace.ReadPdfFactoryAsync()).CustomPdfs.Count);
    }

    [Fact]
    public async Task ADamagedEmbeddedPdfIsRejectedOnReadAndOtherPdfsStayReadable()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var good = Guid.NewGuid();
        var bad = Guid.NewGuid();
        await workspace.AddCustomPdfForFileAsync(path, good, "Good", CustomPdfScope.Series, null, "good.pdf", Pdf("good"), s_at);
        await workspace.AddCustomPdfForFileAsync(path, bad, "Bad", CustomPdfScope.Series, null, "bad.pdf", Pdf("bad"), s_at);
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE PdfFactory SET Json=json_set(Json,'$.Data',$data) WHERE Id=$id";
            command.Parameters.AddWithValue("$data", Convert.ToBase64String(Pdf("other")));
            command.Parameters.AddWithValue("$id", "customdata/" + bad.ToString("N"));
            await command.ExecuteNonQueryAsync();
        }
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ReadCustomPdfForFileAsync(path, bad));
        Assert.Contains("stored hash", error.Message);
        Assert.Equal(Pdf("good"), (await workspace.ReadCustomPdfForFileAsync(path, good)).Bytes);
    }

    [Fact]
    public async Task RemovingACompetitionAlsoRemovesItsCustomPdfsButKeepsSeriesScopedOnes()
    {
        var (workspace, path, series) = await NewSeriesAsync();
        await using var _ = workspace;
        var second = series.Competitions.Single(x => x.Values.ShortLabel == "Second").Id;
        var scoped = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var scopedInfo = await workspace.AddCustomPdfForFileAsync(path, scoped, "Second only", CustomPdfScope.Competition, second, "s.pdf", Pdf("s"), s_at);
        await workspace.AddCustomPdfForFileAsync(path, shared, "Everyone", CustomPdfScope.Series, null, "e.pdf", Pdf("e"), s_at);
        await workspace.SetPdfLiveForFileAsync(path, scopedInfo.ReportId, true);
        await workspace.RemoveCompetitionAsync(second, series.Revision);
        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.Equal(shared, settings.CustomPdfs.Single().Id);
        Assert.Empty(settings.LiveReports);
        Assert.Equal(0, await RowCountAsync(path, "customdata/" + scoped.ToString("N")));
    }

    [Fact]
    public async Task ConcurrentRenameAndRemoveLeaveEitherNoPdfOrTheRenamedOne()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        await workspace.AddCustomPdfForFileAsync(path, id, "Start", CustomPdfScope.Series, null, "c.pdf", Pdf("c"), s_at);
        var rename = Task.Run(async () =>
        {
            try { await workspace.RenameCustomPdfForFileAsync(path, id, "Renamed", s_later); } catch (DomainValidationException) { /* Removed first. */ }
        });
        var remove = workspace.RemoveCustomPdfForFileAsync(path, id);
        await Task.WhenAll(rename, remove);
        // Never a data row without metadata, nor metadata without data.
        Assert.Empty((await workspace.ReadPdfFactoryAsync()).CustomPdfs);
        Assert.Equal(0, await RowCountAsync(path, "customdata/%"));
    }

    [Theory]
    [InlineData("Start List.pdf", "Start List.pdf")]
    [InlineData("results.PDF", "results.pdf")]
    [InlineData("C:\\Users\\me\\Docs\\Café Ünï.pdf", "Caf_ _n.pdf")]
    [InlineData("../../etc/passwd", "passwd.pdf")]
    [InlineData("..hidden..pdf", "hidden.pdf")]
    [InlineData("  .pdf", "Document.pdf")]
    [InlineData("___x.pdf", "x.pdf")]
    [InlineData("-dash.pdf", "Document_-dash.pdf")]
    [InlineData("a\"b'c<d>.pdf", "a_b_c_d.pdf")]
    public void FileNamesAreSanitizedToTheLiveDocumentRules(string original, string expected)
    {
        var name = CustomPdfRules.SanitizeFileName(original);
        Assert.Equal(expected, name);
        Assert.True(IsLiveFileName(name), name);
    }

    [Fact]
    public void LongAndRepeatedFileNamesStayWithinTheLiveLimitsAndUnique()
    {
        var name = CustomPdfRules.SanitizeFileName(new string('a', 300) + ".pdf");
        Assert.Equal(100, name.Length);
        Assert.True(IsLiveFileName(name));
        var first = Info(Guid.Parse("11111111-1111-1111-1111-111111111111"), new string('a', 300) + ".pdf", s_at);
        var second = Info(Guid.Parse("22222222-2222-2222-2222-222222222222"), new string('a', 300) + ".pdf", s_at.AddSeconds(1));
        var third = Info(Guid.Parse("33333333-3333-3333-3333-333333333333"), "StartList-1.pdf", s_at.AddSeconds(2));
        var names = CustomPdfRules.LiveNames([third, second, first], ["StartList-1.pdf"]);
        Assert.Equal(name[..63] + "-" + new string('1', 32) + ".pdf", names[first.Id]);
        Assert.Equal(name[..63] + "-" + new string('2', 32) + ".pdf", names[second.Id]);
        Assert.Equal("StartList-1-" + new string('3', 32) + ".pdf", names[third.Id]);
        Assert.Equal(3, names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names.Values, x => Assert.True(IsLiveFileName(x), x));
    }

    [Fact]
    public void LiveNamesOfDocumentsWithTheSameFileNameDoNotDependOnTheOtherSelectedDocuments()
    {
        var first = Info(Guid.Parse("11111111-1111-1111-1111-111111111111"), "rules.pdf", s_at);
        var second = Info(Guid.Parse("22222222-2222-2222-2222-222222222222"), "rules.pdf", s_at.AddSeconds(1));
        var both = CustomPdfRules.LiveNames([first, second], []);
        Assert.Equal("rules-" + new string('1', 32) + ".pdf", both[first.Id]);
        Assert.Equal("rules-" + new string('2', 32) + ".pdf", both[second.Id]);
        // Removing or unchecking the first never moves the survivor onto the first one's name.
        Assert.Equal("rules-" + new string('2', 32) + ".pdf", CustomPdfRules.LiveNames([second], [])[second.Id]);
        Assert.Equal("rules-" + new string('1', 32) + ".pdf", CustomPdfRules.LiveNames([first], [])[first.Id]);
    }

    [Fact]
    public void LiveNamesUseTheFullIdSoIdsSharingAnEightCharacterPrefixNeverMoveWhenOneIsRemoved()
    {
        var first = Info(Guid.Parse("abcdef12-0000-0000-0000-000000000001"), "rules.pdf", s_at);
        var second = Info(Guid.Parse("abcdef12-0000-0000-0000-000000000002"), "rules.pdf", s_at.AddSeconds(1));
        var both = CustomPdfRules.LiveNames([first, second], []);
        Assert.Equal("rules-abcdef120000000000000000" + "00000001.pdf", both[first.Id]);
        Assert.Equal("rules-abcdef120000000000000000" + "00000002.pdf", both[second.Id]);
        Assert.Equal(both[second.Id], CustomPdfRules.LiveNames([second], [])[second.Id]);
        Assert.Equal(both[first.Id], CustomPdfRules.LiveNames([first], [])[first.Id]);
    }

    [Fact]
    public async Task LiveChoiceOfAStaleRowFailsAfterTheContentWasReplacedByAnotherWorkspace()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var original = await workspace.AddCustomPdfForFileAsync(path, id, "Rules", CustomPdfScope.Series, null, "rules.pdf", Pdf("public"), s_at);
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await other.OpenAsync(path);
        var draft = await other.ReplaceCustomPdfForFileAsync(path, id, "draft.pdf", Pdf("private draft"), s_later);

        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SetPdfLiveForFileAsync(path, original.ReportId, true, expectedSha256: original.Sha256));
        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.Empty(settings.LiveReports);
        Assert.False(settings.CustomPdfs.Single().Live);
        Assert.Equal(0, await RowCountAsync(path, "live/custom%"));

        // A fresh selection of the content that is shown succeeds; unchecking never needs a hash.
        await workspace.SetPdfLiveForFileAsync(path, draft.ReportId, true, expectedSha256: draft.Sha256);
        Assert.True((await workspace.ReadPdfFactoryAsync()).CustomPdfs.Single().Live);
        await workspace.SetPdfLiveForFileAsync(path, draft.ReportId, false, expectedSha256: original.Sha256);
        Assert.False((await workspace.ReadPdfFactoryAsync()).CustomPdfs.Single().Live);
    }

    [Fact]
    public async Task AddAndReplaceAreRefusedWhileTimingIsCapturedWhileSmallChangesStayAvailable()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var added = await workspace.AddCustomPdfForFileAsync(path, id, "Rules", CustomPdfScope.Series, null, "rules.pdf", Pdf("one"), s_at);
        var big = Pdf("big", CustomPdfRules.MaxDocumentBytes - 200);
        Assert.True(big.Length <= CustomPdfRules.MaxDocumentBytes);

        // Another process (or this one) owning capture holds the exclusive capture lease of the file.
        using (new FileStream(path + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var addEx = await Assert.ThrowsAsync<SeriesFileException>(() =>
                workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "Big", CustomPdfScope.Series, null, "big.pdf", big, s_later));
            Assert.Contains("Timing is being captured", addEx.Message);
            await Assert.ThrowsAsync<SeriesFileException>(() => workspace.ReplaceCustomPdfForFileAsync(path, id, "big.pdf", big, s_later));
            // Small metadata changes are single short writes and stay available.
            await workspace.RenameCustomPdfForFileAsync(path, id, "Renamed", s_later);
            await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true, expectedSha256: added.Sha256);
        }
        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.Equal(("Renamed", "rules.pdf", added.Sha256), (settings.CustomPdfs.Single().Title, settings.CustomPdfs.Single().OriginalFileName, settings.CustomPdfs.Single().Sha256));

        // After capture ends the same operations succeed.
        var replaced = await workspace.ReplaceCustomPdfForFileAsync(path, id, "big.pdf", big, s_later);
        Assert.Equal(big.Length, replaced.Length);
        await workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "Big", CustomPdfScope.Series, null, "big2.pdf", big, s_later);
        Assert.Equal(2, (await workspace.ReadPdfFactoryAsync()).CustomPdfs.Count);
    }

    [Fact]
    public async Task TransferAfterRemovalDuringCaptureCarriesNeitherMetadataNorBytesAndKeepsTheSource()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var removed = Guid.NewGuid();
        var kept = Guid.NewGuid();
        await workspace.AddCustomPdfForFileAsync(path, removed, "Sensitive", CustomPdfScope.Series, null, "secret-name.pdf", Pdf("sensitive-marker", 4096), s_at);
        await workspace.AddCustomPdfForFileAsync(path, kept, "Keep", CustomPdfScope.Series, null, "keep.pdf", Pdf("keep"), s_at);
        var transfer = Path.Combine(_root, "after-removal.ost");
        using (new FileStream(path + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await workspace.RemoveCustomPdfForFileAsync(path, removed);
            Assert.Equal(1, await RowCountAsync(path, "customdata/" + removed.ToString("N")));
            await workspace.BackupAsync(transfer);
            // The source keeps the hidden row until idle; the copy never had it.
            Assert.Equal(1, await RowCountAsync(path, "customdata/" + removed.ToString("N")));
        }
        Assert.Equal(0, await RowCountAsync(transfer, "customdata/" + removed.ToString("N")));
        Assert.Equal(1, await RowCountAsync(transfer, "customdata/%"));
        var raw = await File.ReadAllBytesAsync(transfer);
        Assert.Equal(-1, raw.AsSpan().IndexOf("sensitive-marker"u8));
        Assert.Equal(-1, raw.AsSpan().IndexOf("secret-name.pdf"u8));
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await other.OpenAsync(transfer);
        Assert.Equal(kept, (await other.ReadPdfFactoryAsync()).CustomPdfs.Single().Id);
        Assert.Equal(Pdf("keep"), (await other.ReadCustomPdfForFileAsync(transfer, kept)).Bytes);

        // Reading PDF Factory once the capture ended is an idle trigger that reclaims the source bytes without another edit.
        await workspace.ReadPdfFactoryAsync();
        Assert.Equal(0, await RowCountAsync(path, "customdata/" + removed.ToString("N")));
    }

    [Fact]
    public async Task FailedCleanupAfterRemovalStillReportsSuccessAndTheLiveSelectionIsGone()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var added = await workspace.AddCustomPdfForFileAsync(path, id, "Rules", CustomPdfScope.Series, null, "r.pdf", Pdf("r"), s_at);
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true, expectedSha256: added.Sha256);
        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            await using var trigger = connection.CreateCommand();
            trigger.CommandText = "CREATE TRIGGER blockCleanup BEFORE DELETE ON PdfFactory WHEN old.Id LIKE 'customdata/%' BEGIN SELECT RAISE(ABORT, 'cleanup failed'); END";
            await trigger.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        await workspace.RemoveCustomPdfForFileAsync(path, id); // Does not throw: the removal itself is committed.

        var settings = await workspace.ReadPdfFactoryAsync();
        Assert.Empty(settings.CustomPdfs);
        Assert.Empty(settings.LiveReports);
        Assert.Equal(0, await RowCountAsync(path, "live/custom%"));
        Assert.Equal(1, await RowCountAsync(path, "customdata/" + id.ToString("N")));
    }

    [Fact]
    public async Task RemovingALargePdfDuringCaptureHidesItAtOnceAndReclaimsTheBytesOnceIdle()
    {
        var (workspace, path, _) = await NewSeriesAsync();
        await using var _ = workspace;
        var id = Guid.NewGuid();
        var big = Pdf("big", CustomPdfRules.MaxDocumentBytes - 200);
        var added = await workspace.AddCustomPdfForFileAsync(path, id, "Big", CustomPdfScope.Series, null, "big.pdf", big, s_at);
        await workspace.SetPdfLiveForFileAsync(path, added.ReportId, true, expectedSha256: added.Sha256);
        var dataRow = "customdata/" + id.ToString("N");

        using (new FileStream(path + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await workspace.RemoveCustomPdfForFileAsync(path, id);
            // Hidden and unpublished immediately, but the large row is not deleted while another instance captures timing.
            var during = await workspace.ReadPdfFactoryAsync();
            Assert.Empty(during.CustomPdfs);
            Assert.Empty(during.LiveReports);
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.ReadCustomPdfForFileAsync(path, id));
            Assert.Equal(0, await RowCountAsync(path, "custom/%"));
            Assert.Equal(0, await RowCountAsync(path, "live/custom%"));
            Assert.Equal(1, await RowCountAsync(path, dataRow));
        }

        // The next idle write reclaims the hidden bytes.
        await workspace.AddCustomPdfForFileAsync(path, Guid.NewGuid(), "Small", CustomPdfScope.Series, null, "s.pdf", Pdf("s"), s_later);
        Assert.Equal(0, await RowCountAsync(path, dataRow));
        Assert.Single((await workspace.ReadPdfFactoryAsync()).CustomPdfs);
    }

    [Fact]
    public void OnlyAnExactPdfPrefixWithinTheSizeLimitIsAccepted()
    {
        CustomPdfRules.ValidatePdf("%PDF-"u8.ToArray());
        Assert.Throws<DomainValidationException>(() => CustomPdfRules.ValidatePdf("%PDF"u8.ToArray()));
        Assert.Throws<DomainValidationException>(() => CustomPdfRules.ValidatePdf(" %PDF-1.7"u8.ToArray()));
        Assert.Throws<DomainValidationException>(() => CustomPdfRules.ValidatePdf(null));
        Assert.Throws<DomainValidationException>(() => CustomPdfRules.ValidatePdf(new byte[CustomPdfRules.MaxDocumentBytes + 1]));
    }

    [Theory]
    [InlineData("Entry rules 2026", true)]
    [InlineData("Päivä – ohjeet", true)]
    [InlineData("<script>", false)]
    [InlineData("Say \"hi\"", false)]
    [InlineData("back\\slash", false)]
    [InlineData("two\nlines", false)]
    [InlineData("tab\there", false)]
    [InlineData("a\u202Eb", false)]
    [InlineData("no\u00A0break", false)]
    public void TitlesFollowTheLiveTitleRules(string title, bool valid)
    {
        if (valid) { Assert.Equal(title, CustomPdfRules.NormalizeTitle(title)); }
        else { Assert.Throws<DomainValidationException>(() => CustomPdfRules.NormalizeTitle(title)); }
    }

    [Fact]
    public void SeriesScopeIsOfferedToEveryCompetitionAndCompetitionScopeOnlyToItsOwner()
    {
        var owner = Guid.NewGuid();
        var series = Info(Guid.NewGuid(), "a.pdf", s_at);
        var scoped = series with { Id = Guid.NewGuid(), Scope = CustomPdfScope.Competition, CompetitionId = owner };
        Assert.True(CustomPdfRules.IsOfferedTo(series, owner));
        Assert.True(CustomPdfRules.IsOfferedTo(series, Guid.NewGuid()));
        Assert.True(CustomPdfRules.IsOfferedTo(scoped, owner));
        Assert.False(CustomPdfRules.IsOfferedTo(scoped, Guid.NewGuid()));
    }

    private static CustomPdfInfo Info(Guid id, string file, DateTimeOffset added) =>
        new(id, "Title", CustomPdfScope.Series, null, file, 10, new string('0', 64), added, added);

    // The live document rule, written independently of the production sanitizer: plain ASCII, ends in .pdf, starts with a letter or digit.
    private static bool IsLiveFileName(string name) => name.Length is >= 5 and <= 100 && name.EndsWith(".pdf", StringComparison.Ordinal)
        && char.IsAsciiLetterOrDigit(name[0]) && !name.Contains("..", StringComparison.Ordinal) && name[^5] != ' '
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ');

    private static async Task<long> RowCountAsync(string path, string like)
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection("Data Source=" + path + ";Mode=ReadOnly");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM PdfFactory WHERE Id LIKE $like";
        command.Parameters.AddWithValue("$like", like);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
