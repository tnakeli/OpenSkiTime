using System.Globalization;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class AuditTrailTests
{
    [Fact]
    public async Task EntireHistoryPagesWithoutLossAtEqualTimestampsAndReadsWithoutChangingFile()
    {
        using var folder = new Folder();
        var path = folder.PathFor("history.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        await workspace.CloseAsync();
        var at = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.FromHours(3)).AddTicks(1234567);
        await using (var sql = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await sql.OpenAsync();
            using var transaction = sql.BeginTransaction();
            using var command = sql.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "INSERT INTO TimingAudit(ListId,At,Operator,Reason,BeforeJson,AfterJson) VALUES($list,$at,'Synthetic operator',$reason,'{}',$after)";
            command.Parameters.AddWithValue("$list", list.Id.ToString().ToUpperInvariant());
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$reason", "Synthetic correction");
            command.Parameters.AddWithValue("$after", "{\"Kind\":2,\"Bib\":1,\"Hundredths\":1234}");
            for (var i = 0; i < 651; i++)
            {
                if (i == 650)
                {
                    command.Parameters["$after"].Value = System.Text.Json.JsonSerializer.Serialize(new OpenSkiTime.Timing.TimingDecision(
                        OpenSkiTime.Timing.DecisionKind.Status, CompetitorId: list.Plan.Entries[0].Entrant.CompetitorId, Status: OpenSkiTime.Timing.TimingStatus.DNS));
                }
                await command.ExecuteNonQueryAsync();
            }
            command.CommandText = "UPDATE Competitors SET Surname='CURRENT'";
            await command.ExecuteNonQueryAsync();
            transaction.Commit();
        }
        var original = await File.ReadAllBytesAsync(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var reader = new SqliteAuditTrailReader();
            var all = new List<AuditRecord>(); AuditCursor? cursor = null;
            do
            {
                var page = await reader.ReadAsync(path, new(Source: "TimingAudit", CompetitionId: list.Plan.CompetitionId,
                    Run: 1, Search: "correction", Operator: "operator", Bib: 1, From: at.AddTicks(-1), Until: at.AddTicks(1), After: cursor, PageSize: 77));
                all.AddRange(page.Records); cursor = page.Next;
            } while (cursor is not null);
            Assert.Equal(651, all.Count);
            Assert.Equal(651, all.Select(r => r.Reference).Distinct().Count());
            Assert.All(all, row => Assert.Equal(at, row.At));
            Assert.All(all, row => Assert.Equal(list.Plan.Entries[0].Entrant.Athlete.Surname, row.Surname));
            var detail = await reader.ReadDetailAsync(path, all[0].Reference);
            Assert.Contains("1234", detail.Text, StringComparison.Ordinal);
            Assert.Contains(detail.Links, link => link.Reference.Source == "StartLists");
            var summary = await reader.ReadSummaryAsync(path);
            Assert.Equal(651, summary.Tables.Single(t => t.Source == "TimingAudit").Count);
            var state = await reader.ReadAsync(path, new(AuditArea.CurrentState, Source: "Competitors"));
            Assert.Equal("Current state", Assert.Single(state.Records).Provenance);
            Assert.Null(state.Records[0].At);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task RawBytesRemainExactAndSnapshotLeaseRejectsActiveCaptureThenTransfersReplay()
    {
        using var folder = new Folder();
        var path = folder.PathFor("capture.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        await workspace.CloseAsync();
        await using var session = await new SqliteSeriesFileStore().OpenAsync(path);
        var store = (ITimingStore)session;
        var capture = await store.BeginCaptureAsync(list.Id, new("Simulator", "test", TimingRulesTests.Date, Simulation: true), "Synthetic operator", TimingRulesTests.At);
        byte[] bytes = [0, 255, 13, 10, 1];
        var packet = new RawTimingPacket(capture.Id, 1, TimingRulesTests.At, "timy", "test", "stream", bytes);
        await store.AppendRawAsync(packet);
        var reader = new SqliteAuditTrailReader(new AlgeDecoderFactory());
        var raw = Assert.Single((await reader.ReadAsync(path, new(AuditArea.RawTiming))).Records);
        var detail = await reader.ReadDetailAsync(path, raw.Reference);
        Assert.Contains(Convert.ToBase64String(bytes), detail.Text, StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexString(bytes), detail.Text, StringComparison.Ordinal);
        Assert.Contains("Derived by replay", detail.Text, StringComparison.Ordinal);
        Assert.Contains(detail.Links, link => link.Reference.Source == "TimingCaptures");
        var backup = folder.PathFor("copy.ost");
        var error = await Assert.ThrowsAsync<SeriesFileException>(() => reader.CreateSupportSnapshotAsync(path, backup));
        Assert.Contains("Disconnect", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(backup));
        // Inspection and a failed export leave capture writable, including a duplicate original packet.
        await store.AppendRawAsync(packet with { Sequence = 2 });
        var precise = packet with { Sequence = 3, Protocol = "alge-ascii/v1", Bytes = System.Text.Encoding.ASCII.GetBytes(" 0001 C0 12:00:00.1234567\r") };
        await store.AppendRawAsync(precise);
        var preciseRow = (await reader.ReadAsync(path, new(AuditArea.RawTiming))).Records.Single(r => r.Summary.Contains("sequence 3", StringComparison.Ordinal));
        var preciseDetail = await reader.ReadDetailAsync(path, preciseRow.Reference);
        Assert.Contains("\"Precision\": 7", preciseDetail.Text, StringComparison.Ordinal);
        var expectedTicks = TimingRulesTests.Date.ToDateTime(new TimeOnly(12, 0)).Ticks + 1234567;
        Assert.Contains(expectedTicks.ToString(CultureInfo.InvariantCulture), preciseDetail.Text, StringComparison.Ordinal);
        await store.EndCaptureAsync(capture.Id, TimingRulesTests.At);
        await reader.CreateSupportSnapshotAsync(path, backup);
        await using var reopened = await new SqliteSeriesFileStore().OpenAsync(backup);
        var replay = await ((ITimingStore)reopened).ReadTimingAsync(list.Id);
        Assert.Equal(3, replay.Packets.Count);
        Assert.All(replay.Packets.Take(2), p => Assert.Equal(bytes, p.Bytes));
        Assert.Equal(precise.Bytes, replay.Packets[2].Bytes);
        Assert.All(replay.Sessions, s => Assert.True(s.CleanStop));
    }

    [Fact]
    public async Task TheTrailTellsWhoChangedWhatAndFindsItByWhoAsked()
    {
        using var folder = new Folder();
        var path = folder.PathFor("changed-by.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
        var athlete = list.Plan.Entries[0].Entrant;
        var agent = new CommandContext(Guid.NewGuid(), new(ChangeChannel.Mcp, "Test client", "1.0", Guid.NewGuid()), "Race desk", TimingRulesTests.At) { Command = "update_competitor", ContentHash = new string('A', 64) };
        await workspace.SaveDeskRowAsync(athlete.CompetitorId, athlete.Athlete with { Club = "Another club" }, list.Plan.CompetitionId, true, null, (await workspace.ReadAsync()).Revision, agent);
        var reader = new SqliteAuditTrailReader();

        // The present state is of the last change, and the operator's own work keeps its origin.
        var changed = Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors", ChangedBy: ChangeChannel.Mcp))).Records);
        Assert.Equal((athlete.Athlete.Surname, "AI agent · Test client"), (changed.Surname, changed.ChangedBy));
        Assert.Equal("Desktop", Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors", ChangedBy: ChangeChannel.Desktop))).Records).ChangedBy);
        Assert.Equal("Desktop", Assert.Single((await reader.ReadAsync(path, new(Source: "StartLists"))).Records).ChangedBy);
        Assert.Empty((await reader.ReadAsync(path, new(ChangedBy: ChangeChannel.Cli))).Records);
        Assert.Single((await reader.ReadAsync(path, new(Search: "test client"))).Records);

        // The change itself: who, what, and the old and new values, with a way to the record and back.
        var change = Assert.Single((await reader.ReadAsync(path, new(ChangedBy: ChangeChannel.Mcp))).Records);
        Assert.Equal(("ChangeLog", "Race desk", TimingRulesTests.At, "update_competitor · Competitors changed"), (change.Reference.Source, change.Operator, change.At, change.Summary));
        var detail = await reader.ReadDetailAsync(path, change.Reference);
        Assert.Contains($"Club: \"{athlete.Athlete.Club}\" → \"Another club\"", detail.Text, StringComparison.Ordinal);
        Assert.Contains(agent.ContentHash, detail.Text, StringComparison.Ordinal);
        var link = Assert.Single(detail.Links, x => x.Label == "Competitors changed");
        Assert.Equal(changed.Reference, link.Reference);
        var back = (await reader.ReadDetailAsync(path, link.Reference)).Links;
        Assert.Equal(["Changed by update_competitor · AI agent · Test client", "Changed by Competitors · Desktop"], back.Select(x => x.Label));
        Assert.Equal(change.Reference.RowId, back[0].Reference.RowId);
    }

    // An event is of the change that made it. One that is older than the change log stays without, whatever happens to it later.
    [Fact]
    public async Task ALaterChangeOfAnOldEventDidNotMakeIt()
    {
        using var folder = new Folder();
        var path = folder.PathFor("old-event.ost");
        await SeriesMigrationTests.UnpackAsync("version-5", path);
        await using (var workspace = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var series = await workspace.OpenUpgradedAsync(path);
            var race = (await workspace.ReadStartListsAsync(series.Competitions[0].Id)).Revisions;
            Assert.NotEmpty(race);
        }
        var reader = new SqliteAuditTrailReader();
        var list = (await reader.ReadAsync(path, new(Source: "StartLists"))).Records[0].Reference;
        Insert(path, "started", "Committed", $$"""{"rows":[{"table":"StartLists","key":"{{list.StoredKey}}","action":"changed"}]}""");
        Assert.Equal("", (await reader.ReadAsync(path, new(Source: "StartLists"))).Records.Single(x => x.Reference == list).ChangedBy);
        Assert.Equal(["Changed by started · Desktop"], Changes((await reader.ReadDetailAsync(path, list)).Links));

        // What was only asked for wrote nothing. A key that is used again is of the change that added the row that is there.
        Insert(path, "asked", "ApprovalAsked", $$"""{"rows":[{"table":"StartLists","key":"{{list.StoredKey}}","action":"added"}]}""");
        Assert.Equal("", (await reader.ReadAsync(path, new(Source: "StartLists"))).Records.Single(x => x.Reference == list).ChangedBy);
        Insert(path, "again", "Committed", $$"""{"rows":[{"table":"StartLists","key":"{{list.StoredKey}}","action":"added"}]}""");
        Assert.Equal("Desktop", (await reader.ReadAsync(path, new(Source: "StartLists"))).Records.Single(x => x.Reference == list).ChangedBy);
        Assert.Equal(["Changed by again · Desktop"], Changes((await reader.ReadDetailAsync(path, list)).Links));
        static IEnumerable<string> Changes(IEnumerable<AuditLink> links) => links.Select(x => x.Label).Where(x => x.StartsWith("Changed by", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("7")]
    [InlineData("""{"rows":null}""")]
    [InlineData("""{"rows":7}""")]
    [InlineData("""{"rows":[{}]}""")]
    [InlineData("""{"rows":{"x":{"table":"Competitors","key":"KEY","action":"added"}}}""")]
    [InlineData("""{"rows":[7,"text",null]}""")]
    [InlineData("""{"rows":[{"table":1,"key":2,"action":3}]}""")]
    [InlineData("""{"rows":[{"table":"Competitors","key":"\ud800","action":"changed","old":{"\ud800":1},"new":{}}]}""")]
    public async Task ADamagedRecordOfAChangeHidesNothingElse(string details)
    {
        ArgumentNullException.ThrowIfNull(details);
        using var folder = new Folder();
        var path = folder.PathFor("damaged.ost");
        await using (var workspace = new SeriesWorkspace(new SqliteSeriesFileStore())) { await TimingStorageTests.SeedAsync(workspace, path, 1); }
        var reader = new SqliteAuditTrailReader();
        var before = (await reader.ReadAsync(path, new())).Records.Count;
        var competitor = Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors"))).Records);
        Insert(path, "damaged", "Committed", details.Replace("KEY", competitor.Reference.StoredKey, StringComparison.Ordinal));
        var records = (await reader.ReadAsync(path, new())).Records;
        Assert.Equal(before + 1, records.Count);
        Assert.Equal(competitor, Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors"))).Records));
        Assert.Equal(["Changed by Competitors · Desktop"], (await reader.ReadDetailAsync(path, competitor.Reference)).Links.Select(x => x.Label));
        var detail = await reader.ReadDetailAsync(path, records.Single(x => x.Summary.StartsWith("damaged", StringComparison.Ordinal)).Reference);
        Assert.Contains("Change summary unavailable", detail.Text, StringComparison.Ordinal);
    }

    private static void Insert(string path, string command, string what, string details)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO CommandReceipts (RequestId, Command, Channel, Operator, At) VALUES ($command, $command, 'Desktop', 'x', '2026-12-12T12:00:00+00:00');
            INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details) VALUES ($command, $event, '2026-12-12T12:00:00+00:00', 'x', $details);
            """;
        insert.Parameters.AddWithValue("$command", command); insert.Parameters.AddWithValue("$event", what); insert.Parameters.AddWithValue("$details", details);
        insert.ExecuteNonQuery();
    }

    [Fact]
    public async Task AFileOfAnEarlierVersionIsReadWithoutTellingWhoChangedIt()
    {
        using var folder = new Folder();
        var path = folder.PathFor("version-5.ost");
        await SeriesMigrationTests.UnpackAsync("version-5", path);
        var before = await File.ReadAllBytesAsync(path);
        var reader = new SqliteAuditTrailReader();
        var lists = (await reader.ReadAsync(path, new(Source: "StartLists"))).Records;
        Assert.NotEmpty(lists);
        Assert.All(lists, x => Assert.Equal("", x.ChangedBy));
        Assert.DoesNotContain((await reader.ReadDetailAsync(path, lists[0].Reference)).Links, x => x.Label.StartsWith("Changed by", StringComparison.Ordinal));
        Assert.Empty((await reader.ReadAsync(path, new(ChangedBy: ChangeChannel.Desktop))).Records);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task IncompatibleFileAndCancelledInspectionLeaveSourceUnchanged()
    {
        using var folder = new Folder();
        var path = folder.PathFor("incompatible.ost");
        await using (var sql = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await sql.OpenAsync(); using var command = sql.CreateCommand();
            command.CommandText = "CREATE TABLE Series(FormatId TEXT); INSERT INTO Series VALUES('unsupported')";
            await command.ExecuteNonQueryAsync();
        }
        var before = await File.ReadAllBytesAsync(path);
        var reader = new SqliteAuditTrailReader();
        await Assert.ThrowsAsync<SeriesFileException>(() => reader.ReadAsync(path, new()));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(path, new(), cancel.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadDetailAsync(path, new("Series; DELETE FROM Series", 1)));
    }

    private sealed class Folder : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "ost-audit-tests", Guid.NewGuid().ToString("N"));
        public Folder() => Directory.CreateDirectory(_path);
        public string PathFor(string name) => Path.Combine(_path, name);
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    [Fact]
    public async Task ReusedCurrentStateRowCannotSubstituteAnotherCompetitorInOldSelection()
    {
        using var folder = new Folder();
        var path = folder.PathFor("registration.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var series = await workspace.CreateAsync(path, new("Synthetic", "Test", "Test", TimingRulesTests.Date, TimingRulesTests.Date, "FIN", "2026/27"));
        var first = await workspace.SaveDeskRowAsync(null, new("FIRST", "Synthetic", 2000, null, "FIN", "Test", null), null, false, null, series.Revision);
        var reader = new SqliteAuditTrailReader();
        var oldSelection = Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors"))).Records).Reference;
        var revision = await workspace.RemoveCompetitorAsync(first.Value.Id, first.Revision);
        await workspace.SaveDeskRowAsync(null, new("SECOND", "Synthetic", 2000, null, "FIN", "Test", null), null, false, null, revision);
        var newSelection = Assert.Single((await reader.ReadAsync(path, new(AuditArea.CurrentState, "Competitors"))).Records).Reference;
        Assert.Equal(oldSelection.RowId, newSelection.RowId);
        Assert.NotEqual(oldSelection.StoredKey, newSelection.StoredKey);
        var detail = await reader.ReadDetailAsync(path, oldSelection);
        Assert.Contains("no longer available", detail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECOND", detail.Text, StringComparison.Ordinal);
    }
}
