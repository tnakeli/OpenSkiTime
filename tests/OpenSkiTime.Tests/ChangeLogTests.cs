using System.Text;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests.Rehearsal;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Who asked for each change of the race: saved in the transaction of the change, and never altered afterwards.
public sealed class ChangeLogTests : IDisposable
{
    private const string RaceDesk = "Race desk";
    private static readonly DateTimeOffset s_at = TimingRulesTests.At;
    private static readonly AlgeDecoderFactory s_decoders = new();
    private readonly string _root = Directory.CreateTempSubdirectory("openskitime-change-log-").FullName;
    private readonly HashSet<string> _saved = [];
    private string _path = "";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task EveryChangeIsSavedTogetherWithWhoAskedForItOrNotAtAll()
    {
        _path = Path.Combine(_root, "race.ost");
        await File.WriteAllBytesAsync(_path, RaceRecording.Read("fis-slalom").EventFile);
        var files = new SqliteSeriesFileStore(s_decoders);
        await files.UpgradeAsync(_path);
        await using var file = await files.OpenAsync(_path);
        async Task<long> RevisionAsync() => (await file.ReadAsync()).Revision;
        var race = Assert.Single((await file.ReadAsync()).Competitions);
        await ResultsAsync(file, race);
        await TimingReportAsync(file, race);

        // The event and another competition.
        var series = (await file.ReadAsync()).Values;
        var revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.SaveSeriesAsync), c => file.SaveSeriesAsync(series with { Location = "Another hill" }, revision, c));
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.ApplyCalendarAsync), c => file.ApplyCalendarAsync(series, [new("Downhill", "DH", race.Values.Date, Discipline.Downhill,
            RaceType.Fis, 1, 0, "9777", Calendar: new(2027, "Another hill", "FIN", "FIS", "W", RaceId: 77))], revision, c));
        var planned = (await file.ReadAsync()).Competitions.Single(x => x.Id != race.Id).Id;
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.SaveCompetitionAsync), c => file.SaveCompetitionAsync(null, new("Club race", "CLUB", race.Values.Date, Discipline.Slalom, RaceType.Club, 1, 0), revision, c));
        var other = (await file.ReadAsync()).Competitions.Single(x => x.Id != race.Id && x.Id != planned);

        // Competitors, categories and imports.
        CompetitorValues Athlete(string surname) => new(surname, "Synthetic", 2001, null, "FIN", "Club", Gender.Female);
        foreach (var surname in (string[])["ONE", "TWO"])
        {
            revision = await RevisionAsync();
            await SavedTogetherAsync(nameof(file.SaveDeskRowAsync), c => file.SaveDeskRowAsync(null, Athlete(surname), other.Id, true, null, revision, c));
        }
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.SaveCategoryRuleAsync), c => file.SaveCategoryRuleAsync(null, new("Masters", 1900, 1980, Gender.Female, 90), revision, c));
        revision = await RevisionAsync();
        var category = (await file.ReadCompetitorDeskAsync()).Categories.Single(x => x.Values.Label == "Masters").Id;
        await SavedTogetherAsync(nameof(file.RemoveCategoryRuleAsync), c => file.RemoveCategoryRuleAsync(category, revision, c));
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.ReplaceCategoryRulesAsync), c => file.ReplaceCategoryRulesAsync([new("Women", 1850, 2020, Gender.Female, 0)], revision, c));
        var desk = await file.ReadCompetitorDeskAsync();
        await SavedTogetherAsync(nameof(file.ApplyImportAsync), c => file.ApplyImportAsync(new(desk.SeriesId, desk.Revision, new string('A', 64), [new(null, Athlete("IMPORTED"), [])]), c));
        desk = await file.ReadCompetitorDeskAsync();
        var imported = desk.Competitors.Single(x => x.Values.Surname == "IMPORTED").Id;
        await SavedTogetherAsync(nameof(file.ApplyDeskBatchAsync), c => file.ApplyDeskBatchAsync(new(desk.SeriesId, desk.Revision, [new(null, Athlete("BATCH"), [])], [imported]), c));
        desk = await file.ReadCompetitorDeskAsync();
        await SavedTogetherAsync(nameof(file.RemoveCompetitorAsync), c => file.RemoveCompetitorAsync(desk.Competitors.Single(x => x.Values.Surname == "BATCH").Id, desk.Revision, c));

        // The start list of the other competition, a late entry and training times.
        desk = await file.ReadCompetitorDeskAsync();
        var entrants = desk.Competitors.Where(x => x.Values.Surname is "ONE" or "TWO").Select(x => new DrawEntrant(x.Id, x.Values, null, "All")).ToArray();
        var plan = FlexStartOrder.FirstRun(other.Id, other.Values, null, entrants, PointsListSource.None, new(), new([new("All", ["All"], new(), new(), "test")]));
        await SavedTogetherAsync(nameof(file.SaveStartListAsync), c => file.SaveStartListAsync(new(plan, desk.Revision, RaceDesk, "First draw", s_at), c));
        var list = Assert.Single((await file.ReadStartListsAsync(other.Id)).Revisions);
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ILateEntryStore.AddLateCompetitorAsync), c => ((ILateEntryStore)file).AddLateCompetitorAsync(
            new(list.Id, revision, null, Athlete("LATE"), "All", 3, 3, RaceDesk, "Late registration", s_at, null, true), null, c));
        list = await LatestAsync(file, other.Id);
        var timing = (ITimingStore)file;
        var training = await timing.BeginCaptureAsync(list.Id, new("Training", "Synthetic", race.Values.Date, Simulation: true), RaceDesk, s_at);
        await timing.AppendRawAsync(new(training.Id, 1, s_at, "alge-ascii/v1", "Synthetic", "1", Encoding.ASCII.GetBytes(" 0001* C0 12:00:00.0000\r")));
        await timing.EndCaptureAsync(training.Id, s_at);
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ITimingStore.SetTrainingAsideAsync), c => timing.SetTrainingAsideAsync(list.Id, revision, c));
        list = await LatestAsync(file, other.Id);
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(file.MarkRunStartedAsync), c => file.MarkRunStartedAsync(list.Id, revision, c));

        // Timing decisions that the operator makes.
        TimingAuditChange Status(int position, TimingStatus status) => new(new(DecisionKind.Status, CompetitorId: list.Plan.Entries[position].Entrant.CompetitorId),
            new(DecisionKind.Status, CompetitorId: list.Plan.Entries[position].Entrant.CompetitorId, Status: status));
        var version = (await timing.ReadTimingAsync(list.Id)).Audit is { Count: > 0 } audit ? audit[^1].Id : 0;
        var first = Status(0, TimingStatus.DNS);
        await SavedTogetherAsync(nameof(ITimingStore.AppendTimingAuditAsync), c => timing.AppendTimingAuditAsync(list.Id, version, first.Before, first.After, RaceDesk, "Absent", s_at, c));
        version = (await timing.ReadTimingAsync(list.Id)).Audit[^1].Id;
        await SavedTogetherAsync(nameof(ITimingStore.AppendTimingAuditBatchAsync), c => timing.AppendTimingAuditBatchAsync(list.Id, version, [Status(1, TimingStatus.DNS), Status(2, TimingStatus.DNS)], RaceDesk, "Absent", s_at, c));

        // Race information, announcements and the bookkeeping of Live.
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(IRaceInformationStore.SaveRaceInformationAsync), c => ((IRaceInformationStore)file).SaveRaceInformationAsync(other.Id,
            RaceInformation.Empty(other.Values) with { Category = "Club" }, revision, c));
        await SavedTogetherAsync(nameof(IAnnouncementStore.ChangeAnnouncementsAsync), c => ((IAnnouncementStore)file).ChangeAnnouncementsAsync(race.Id, new(AnnouncementAction.Post, RaceDesk, s_at, "Start delayed"), c, default));
        await SavedTogetherAsync(nameof(IAnnouncementStore.ChangeAnnouncementsAsync), c => ((IAnnouncementStore)file).ChangeAnnouncementsAsync(race.Id, new(AnnouncementAction.ClearAll, RaceDesk, s_at), c, default));
        var live = Guid.NewGuid();
        await SavedTogetherAsync(nameof(ILiveLedgerStore.UpdateLiveLedgerAsync), c => ((ILiveLedgerStore)file).UpdateLiveLedgerAsync(new(race.Id, live, true, LiveLedgerAction.ReservePreDraw), c, default));

        await PdfsAsync((IPdfFactoryStore)file);

        // An import that replaces a competition, and the removal of one.
        var imports = await SkiAlpProFileReader.ReadAsync(SkiAlpProTestEvent.TwoRuns().Write(Path.Combine(_root, "scdb")));
        var commit = SkiAlpProImport.Build(new(imports, SkiAlpProScope.Run2Times, await file.ReadAsync(), await file.ReadCompetitorDeskAsync(), null, imports.Codex, [], RaceDesk, s_at), s_decoders, Guid.NewGuid);
        await SavedTogetherAsync(nameof(ISkiAlpProImportStore.ApplySkiAlpProImportAsync), c => ((ISkiAlpProImportStore)file).ApplySkiAlpProImportAsync(commit, c));
        revision = await RevisionAsync();
        await ((ILiveLedgerStore)file).UpdateLiveLedgerAsync(new(planned, Guid.NewGuid(), true, LiveLedgerAction.ReservePreDraw), TestCommand.New(RaceDesk, s_at), default);
        await SavedTogetherAsync(nameof(file.RemoveCompetitionAsync), c => file.RemoveCompetitionAsync(planned, revision, c));
        Assert.Equal(("removed", """{"WriteSequence":1,"FirstRunPublished":false,"PendingTransition":false}""", 1L), Row("""
            SELECT json_extract(j.value,'$.action'), json_extract(j.value,'$.old'), 1 FROM ChangeLog t, json_each(t.Details,'$.rows') j
            WHERE json_extract(j.value,'$.table')='LivePublicationLedger' ORDER BY t.Id DESC LIMIT 1
            """));

        // A pending approval writes only the history. Failure between the receipt and its event must leave neither.
        var history = (ICommandHistory)file;
        var ask = new CommandContext(Guid.NewGuid(), new(ChangeChannel.Cli, "Synthetic", "1", Guid.NewGuid()), RaceDesk, s_at)
        {
            Command = "competitions.remove", ContentHash = new string('A', 64), Target = new(1, (await file.ReadAsync()).Id, other.Id)
        };
        Execute("CREATE TRIGGER FailAsk BEFORE INSERT ON ChangeLog WHEN NEW.Event='ApprovalAsked' BEGIN SELECT RAISE(ABORT,'Test'); END");
        var beforeAsk = Everything();
        await Assert.ThrowsAsync<SeriesFileException>(() => history.RecordRequestAsync(ask, RequestEvent.ApprovalAsked, s_at, null, default));
        Assert.Equal(beforeAsk, Everything());
        Execute("DROP TRIGGER FailAsk");
        await history.RecordRequestAsync(ask, RequestEvent.ApprovalAsked, s_at, null, default);
        Assert.Equal(RequestEvent.ApprovalAsked, (await history.FindRequestAsync(ask.RequestId, default))!.Last);
        _saved.Add(nameof(ICommandHistory.RecordRequestAsync));

        var operation = new TimingOperation(list.Id, TimingAction.Expect, Position: 0, Bib: 1);
        var expect = ask with { RequestId = Guid.NewGuid(), Command = "timing.expect", Target = ask.Target! with { Run = 1 } };
        Task RecordAsync(RequestEvent step) => history.RecordTimingOperationAsync(expect, operation, step, s_at, default);
        Execute("CREATE TRIGGER FailClaim BEFORE INSERT ON ChangeLog WHEN NEW.Event='StepDone' BEGIN SELECT RAISE(ABORT,'Test'); END");
        var beforeClaim = Everything();
        await Assert.ThrowsAsync<SeriesFileException>(() => RecordAsync(RequestEvent.StepDone));
        Assert.Equal(beforeClaim, Everything());
        Execute("DROP TRIGGER FailClaim");
        await RecordAsync(RequestEvent.StepDone);
        await Assert.ThrowsAsync<SeriesConflictException>(() => RecordAsync(RequestEvent.StepDone));
        await Assert.ThrowsAsync<SeriesConflictException>(() => history.RecordTimingOperationAsync(expect, operation with { Bib = 2 },
            RequestEvent.Committed, s_at, default));
        Assert.Equal(RequestEvent.StepDone, (await history.FindRequestAsync(expect.RequestId, default))!.Last);
        await RecordAsync(RequestEvent.Committed);
        await Assert.ThrowsAsync<SeriesConflictException>(() => RecordAsync(RequestEvent.Failed));
        Assert.Equal(RequestEvent.Committed, (await history.FindRequestAsync(expect.RequestId, default))!.Last);
        await history.RecordTimingOperationAsync(TestCommand.New(RaceDesk, s_at), operation, RequestEvent.Committed, s_at, default);
        _saved.Add(nameof(ICommandHistory.RecordTimingOperationAsync));

        // A local file action has no portable transaction. Its claim must survive failure of the
        // final append, and neither local event may enter the open event file.
        var local = new LocalCommandHistory(_root);
        var open = ask with { RequestId = Guid.NewGuid(), Command = "series.open", Target = null };
        var beforeLocal = Everything();
        await local.AppendAsync(open, RequestEvent.Started, s_at);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_root, "local-history.sqlite3"), Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            using var trigger = connection.CreateCommand();
            trigger.CommandText = "CREATE TRIGGER FailCompletion BEFORE INSERT ON LocalHistory BEGIN SELECT RAISE(ABORT,'Test'); END";
            await trigger.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<SeriesFileException>(() => local.AppendAsync(open, RequestEvent.Committed, s_at, revision: 1));
            Assert.Equal(RequestEvent.Started, (await local.FindRequestAsync(open.RequestId))!.Last);
            trigger.CommandText = "DROP TRIGGER FailCompletion";
            await trigger.ExecuteNonQueryAsync();
        }
        await local.AppendAsync(open, RequestEvent.Committed, s_at, revision: 1);
        Assert.Equal(RequestEvent.Committed, (await local.FindRequestAsync(open.RequestId))!.Last);
        Assert.Equal(beforeLocal, Everything());
        _saved.Add(nameof(ILocalCommandHistory.AppendAsync));

        // A new way to change the race must be added here. A file that is being created has nothing to be left half done.
        var changes = typeof(ISeriesFileSession).Assembly.GetTypes().Where(x => x.IsInterface).SelectMany(x => x.GetMethods())
            .Where(x => x.GetParameters().Any(p => p.ParameterType == typeof(CommandContext))).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(changes.Except([nameof(ISeriesFileStore.CreateAsync)]).Order(StringComparer.Ordinal), _saved.Order(StringComparer.Ordinal));
        await TheAuditTrailTellsWhoMadeEachRecordAsync();

        // Once more over the imported competition: the backup copy made first must not be left behind either.
        var importedRace = (await file.ReadAsync()).Competitions.Single(x => x.Values.FisCode == imports.Codex && x.Id != race.Id).Id;
        var again = SkiAlpProImport.Build(new(imports, SkiAlpProScope.Run2Times, await file.ReadAsync(), await file.ReadCompetitorDeskAsync(), importedRace, imports.Codex, [], RaceDesk, s_at), s_decoders, Guid.NewGuid);
        await SavedTogetherAsync(nameof(ISkiAlpProImportStore.ApplySkiAlpProImportAsync), c => ((ISkiAlpProImportStore)file).ApplySkiAlpProImportAsync(again, c));
        Assert.Equal((Key(importedRace), "replaced", 1L), Row("SELECT json_extract(j.value,'$.key'), json_extract(j.value,'$.action'), 1 FROM ChangeLog t, json_each(t.Details,'$.rows') j WHERE json_extract(j.value,'$.action')='replaced'"));
    }

    // Every record that a change wrote and that is still in the file is found by the name the history gives it.
    private async Task TheAuditTrailTellsWhoMadeEachRecordAsync()
    {
        var reader = new SqliteAuditTrailReader();
        var named = Read(connection => RaceRecording.Rows(connection, """
            SELECT DISTINCT json_extract(j.value,'$.table'), json_extract(j.value,'$.key') FROM ChangeLog t, json_each(t.Details,'$.rows') j
            WHERE NOT EXISTS (SELECT 1 FROM ChangeLog l, json_each(l.Details,'$.rows') r WHERE (l.Id, r.key) >= (t.Id, j.key) AND json_extract(r.value,'$.action')='removed'
                AND json_extract(r.value,'$.table')=json_extract(j.value,'$.table') AND json_extract(r.value,'$.key')=json_extract(j.value,'$.key'))
            """).Select(x => ((string)x[0].Value!, (string)x[1].Value!)).ToHashSet());
        var shown = new HashSet<(string, string)>();
        foreach (var area in Enum.GetValues<AuditArea>())
        {
            AuditCursor? next = null;
            do
            {
                var page = await reader.ReadAsync(_path, new(area, After: next, PageSize: 250, ChangedBy: ChangeChannel.Desktop));
                Assert.All(page.Records, x => Assert.Equal("Desktop", x.ChangedBy));
                shown.UnionWith(page.Records.Where(x => x.Reference.Source != "ChangeLog").Select(x => (x.Reference.Source, x.Reference.StoredKey!)));
                next = page.Next;
            } while (next is not null);
        }
        Assert.Equal(named.Order(), shown.Order());
    }

    [Fact]
    public async Task ANewFileBeginsWithWhoCreatedIt()
    {
        _path = Path.Combine(_root, "new.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var context = workspace.NewCommand() with { Operator = RaceDesk };
        var date = new DateOnly(2026, 12, 12);
        var created = await workspace.CreateAsync(_path, new("New", "Hill", "Club", date, date, "FIN", "2026/27"), [new("Race", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0)],
            [new("Women", 1850, 2020, Gender.Female, 0)], context);
        Assert.Equal(2, created.Revision);
        Assert.Single(created.Competitions);
        Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories);
        Assert.Equal(("Desktop", RaceDesk, 1L), Row("SELECT Channel, Operator, (SELECT count(*) FROM CommandReceipts) FROM CommandReceipts WHERE Command = 'SeriesCreated'"));
        Assert.Equal((Key(context), RaceDesk, 1L), Row("SELECT RequestId, Operator, (SELECT count(*) FROM ChangeLog) FROM ChangeLog WHERE Event = 'Committed' AND Revision = 2"));
    }

    [Fact]
    public async Task TheHistoryKeepsOldAndNewValuesAndNamesWhatHasItsOwnHistory()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        _path = Path.Combine(_root, "values.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, _path, 1);
        string Details() => Read(connection => (string)RaceRecording.Rows(connection, "SELECT Details FROM ChangeLog ORDER BY Id DESC LIMIT 1").Single()[0].Value!);
        var run = Read(connection => (string)RaceRecording.Rows(connection, "SELECT Id FROM Runs").Single()[0].Value!);
        Assert.Equal($$"""{"change":"StartList","rows":[{"table":"Runs","key":"{{run}}","action":"added"},{"table":"StartLists","key":"{{Key(list.Id)}}","action":"added"}]}""", Details());

        var race = list.Plan.CompetitionId;
        CompetitorValues before = new("BEFORE", "Synthetic", 2001, null, "FIN", "Club", Gender.Female), after = before with { Surname = "AFTER", Club = null };
        var added = await workspace.SaveDeskRowAsync(null, before, null, false, null, (await workspace.ReadAsync()).Revision);
        var changed = await workspace.SaveDeskRowAsync(added.Value.Id, after, null, false, null, added.Revision);
        Assert.Equal($$$"""{"change":"Competitors","rows":[{"table":"Competitors","key":"{{{Key(added.Value.Id)}}}","action":"changed","old":{"Club":"Club","Surname":"BEFORE"},"new":{"Club":null,"Surname":"AFTER"}}]}""", Details());

        // Nothing else in the file tells who a removed competitor was.
        await workspace.RemoveCompetitorAsync(added.Value.Id, changed.Revision);
        Assert.Contains("\"action\":\"removed\",\"old\":{", Details(), StringComparison.Ordinal);
        Assert.Contains("\"Surname\":\"AFTER\"", Details(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"new\"", Details(), StringComparison.Ordinal);
        Assert.Equal(race, (await workspace.ReadAsync()).Competitions[0].Id);
    }

    [Fact]
    public async Task ARequestThatChangesNothingAndAnAutomaticAssignmentLeaveNoRecord()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(s_decoders), s_decoders);
        _path = Path.Combine(_root, "automatic.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, _path, 1);
        var series = await workspace.ReadAsync();
        var import = new ImportCommit(series.Id, series.Revision, new string('A', 64), [new(null, new("IMPORTED", "Synthetic", 2001, null, "FIN", "Club", Gender.Female), [])]);
        await workspace.ApplyImportAsync(import);
        long Count(string table) => Read(connection => (long)RaceRecording.Rows(connection, "SELECT count(*) FROM " + table).Single()[0].Value!);
        var records = Count("ChangeLog");
        Assert.True((await workspace.ApplyImportAsync(import)).AlreadyApplied);

        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Synthetic", TimingRulesTests.Date, Simulation: true), "Timer");
        await timing.ArmAsync(1, null);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        await timing.StopAsync();
        Assert.Equal(1, Count("TimingAudit"));
        Assert.Equal((records, records), (Count("ChangeLog"), Count("CommandReceipts")));
    }

    [Theory]
    [InlineData("UPDATE CommandReceipts SET Operator = 'changed'")]
    [InlineData("DELETE FROM CommandReceipts")]
    [InlineData("INSERT OR REPLACE INTO CommandReceipts SELECT * FROM CommandReceipts")]
    [InlineData("UPDATE ChangeLog SET Operator = 'changed'")]
    [InlineData("DELETE FROM ChangeLog")]
    [InlineData("INSERT OR REPLACE INTO ChangeLog SELECT * FROM ChangeLog")]
    [InlineData("INSERT OR REPLACE INTO ChangeLog (RequestId, Event, At, Operator, Details) SELECT RequestId, 'Committed', At, 'changed', '{}' FROM ChangeLog LIMIT 1")]
    [InlineData("INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details) SELECT RequestId, 'Committed', At, Operator, '{}' FROM ChangeLog LIMIT 1")]
    [InlineData("INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details) VALUES ('unknown', 'Committed', '2026-12-12', 'x', '{}')")]
    [InlineData("INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details) SELECT RequestId, 'Else', At, Operator, '{}' FROM ChangeLog LIMIT 1")]
    [InlineData("INSERT INTO CommandReceipts (RequestId, Command, Channel, Operator, At) VALUES ('agent', 'without the hash of its content', 'Mcp', 'x', '2026-12-12')")]
    public async Task TheHistoryCannotBeChanged(string sql)
    {
        await SeedHistoryAsync();
        var before = Everything();
        Assert.Equal(19, Assert.Throws<SqliteException>(() => Execute(sql)).SqliteErrorCode);
        Assert.Equal(before, Everything());
    }

    // Only the automatic assignment of an impulse may be saved without who asked for it.
    [Fact]
    public async Task ADecisionOfAPersonIsNotSavedWithoutWhoAskedForIt()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(s_decoders), s_decoders);
        _path = Path.Combine(_root, "decisions.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, _path, 2);
        await workspace.CloseAsync();
        await using var file = await new SqliteSeriesFileStore().OpenAsync(_path);
        var timing = (ITimingStore)file;
        var capture = await timing.BeginCaptureAsync(list.Id, new("Timing", "Synthetic", TimingRulesTests.Date), "Timer", s_at);
        await timing.AppendRawAsync(new(capture.Id, 1, s_at, "alge-ascii/v1", "Synthetic", "1", Encoding.ASCII.GetBytes(" 0001 C0 12:00:00.0000\r")));
        var observation = TimingReplay.Restore(await timing.ReadTimingAsync(list.Id), s_decoders).Observations[0].Observation.Key;
        var athlete = list.Plan.Entries[0].Entrant.CompetitorId;
        var free = new TimingDecision(DecisionKind.Assignment, observation);
        var assigned = free with { Bib = 1 };
        (TimingDecision Before, TimingDecision After, long? Reverses)[] byPerson =
        [
            (new(DecisionKind.Status, CompetitorId: athlete), new(DecisionKind.Status, CompetitorId: athlete, Status: TimingStatus.DNS), null),
            (free, free with { Ignored = true }, null),
            (assigned, free, null),
            (free, assigned, 1),
            (free with { ObservationKey = ManualTimestamp.KeyPrefix + "1" }, assigned with { ObservationKey = ManualTimestamp.KeyPrefix + "1" }, null)
        ];
        var before = Everything();
        foreach (var (old, next, reverses) in byPerson)
        { await Assert.ThrowsAsync<ArgumentNullException>(() => timing.AppendTimingAuditAsync(list.Id, 0, old, next, "Timer", "Test", s_at, context: null, reverses)); }
        Assert.Equal(before, Everything());
        await timing.AppendTimingAuditAsync(list.Id, 0, free, assigned, "Timer", "Explicit device bib", s_at, context: null, startsRun: true);
        Assert.Contains(observation, Everything(), StringComparison.Ordinal);
        await timing.EndCaptureAsync(capture.Id, s_at);
    }

    // The same setting saved again is not a change, and a change that the history may not tell still says who made it.
    [Fact]
    public async Task APdfSettingLeavesARecordOnlyWhenItChanges()
    {
        await SeedHistoryAsync();
        await using var file = await new SqliteSeriesFileStore().OpenAsync(_path);
        var pdfs = (IPdfFactoryStore)file;
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\nfirst\n%%EOF\n");
        var id = Guid.NewGuid();
        var report = CustomPdfInfo.IdPrefix + id.ToString("N");
        await pdfs.AddCustomPdfAsync(new(id, "Course", CustomPdfScope.Series, null, "course.pdf", bytes.Length, CustomPdfRules.Sha256(bytes), s_at, s_at), bytes, TestCommand.New(RaceDesk, s_at));
        await pdfs.SavePrintProfileAsync(new(TopMm: 20), TestCommand.New(RaceDesk, s_at));
        await pdfs.SetPdfLiveAsync(report, true, CustomPdfRules.Sha256(bytes), TestCommand.New(RaceDesk, s_at));
        long Records() => Read(connection => (long)RaceRecording.Rows(connection, "SELECT count(*) FROM CommandReceipts").Single()[0].Value!);
        var records = Records();
        await pdfs.SavePrintProfileAsync(new(TopMm: 20), TestCommand.New(RaceDesk, s_at));
        await pdfs.SetPdfLiveAsync(report, true, CustomPdfRules.Sha256(bytes), TestCommand.New(RaceDesk, s_at));
        Assert.Equal(records, Records());

        await pdfs.RenameCustomPdfAsync(id, "Course map", s_at, TestCommand.New("Renamer", s_at));
        Assert.Equal(records + 1, Records());
        Assert.Equal(("Renamer", $$"""{"change":"PdfSettings","rows":[{"table":"PdfFactory","key":"{{report}}","action":"changed"}]}""", 1L),
            Row("SELECT Operator, Details, 1 FROM ChangeLog ORDER BY Id DESC LIMIT 1"));
    }

    // Two processes cannot both send the same content: the second one finds the first one's record.
    [Fact]
    public async Task OnlyOneSendOfTheSameContentIsOpenAtATime()
    {
        await SeedHistoryAsync();
        Execute("INSERT INTO CommandReceipts (RequestId, Command, Channel, Operator, At) VALUES ('later', 'send', 'Desktop', 'x', '2026-12-12')");
        void Send(string what, string key, bool later = false) => Execute("INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details, SendKey) SELECT RequestId, '" + what + "', At, Operator, '{}', '" + key
            + "' FROM CommandReceipts WHERE (RequestId = 'later') = " + (later ? "1" : "0") + " LIMIT 1");
        Send("SendStarted", "a");
        Send("SendStarted", "b");
        Assert.Throws<SqliteException>(() => Send("SendStarted", "a"));
        // Not knowing what became of it does not allow another one.
        Send("OutcomeUnknown", "a");
        Assert.Throws<SqliteException>(() => Send("SendStarted", "a"));
        Send("Reconciled", "a");
        Send("SendStarted", "a");
        Send("ResponseReceived", "a");
        Send("SendStarted", "a");
        Assert.Throws<SqliteException>(() => Send("SendStarted", "a"));
        // The receiver answers several times, or after a person decided the matter: that does not open the way for two others.
        Send("Reconciled", "a");
        Send("ResponseReceived", "a");
        Send("ResponseReceived", "a");
        Send("SendStarted", "a", later: true);
        Assert.Throws<SqliteException>(() => Send("SendStarted", "a"));
        Send("ResponseReceived", "a");
        Send("Reconciled", "a");
        Assert.Throws<SqliteException>(() => Send("SendStarted", "a"));
        Send("ResponseReceived", "a", later: true);
        Send("SendStarted", "a");
        Assert.Throws<SqliteException>(() => Execute("INSERT INTO ChangeLog (RequestId, Event, At, Operator, Details) SELECT RequestId, 'SendStarted', At, Operator, '{}' FROM CommandReceipts LIMIT 1"));
    }

    private async Task SeedHistoryAsync()
    {
        _path = Path.Combine(_root, "history.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var date = new DateOnly(2026, 12, 12);
        await workspace.CreateAsync(_path, new("New", "Hill", "Club", date, date, "FIN", "2026/27"));
    }

    private static string Key(CommandContext context) => Key(context.RequestId);
    private static string Key(Guid id) => id.ToString().ToUpperInvariant();

    private async Task ResultsAsync(ISeriesFileSession file, CompetitionDetails race)
    {
        var results = (IResultStore)file;
        var approved = (await results.ReadApprovedResultsAsync(race.Id))[^1];
        var sources = new List<TimingReplayData>();
        foreach (var run in (await file.ReadStartListsAsync(race.Id)).Revisions.GroupBy(x => x.Plan.RunNumber).OrderBy(x => x.Key))
        { sources.Add(await ((ITimingStore)file).ReadTimingAsync(run.MaxBy(x => x.Revision)!.Id)); }
        var request = new ApproveResultRequest(race.Id, sources[0].List.Id, sources[1].List.Id, ResultSourceFingerprint.Create(sources[0], sources[1]),
            (await file.ReadAsync()).Revision, RaceDesk, approved.XmlFileName, approved.Xml, approved.CalculatedPenalty + 1, approved.AppliedPenalty);
        await SavedTogetherAsync(nameof(IResultStore.ApproveResultAsync), c => results.ApproveResultAsync(request, c));
    }

    private async Task TimingReportAsync(ISeriesFileSession file, CompetitionDetails race)
    {
        var reports = (ITimingReportStore)file;
        async Task<long> RevisionAsync() => (await file.ReadAsync()).Revision;
        var revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ITimingReportStore.SaveTimingReportImagesAsync), c => reports.SaveTimingReportImagesAsync(
            [new(Guid.NewGuid(), race.Id, TimingReportImageRole.B, "synthetic.png", "image/png", [1, 2, 3], "12:00:00.1234", "test", s_at)], revision, c));

        var sources = new List<TimingReplayData>();
        foreach (var run in (await file.ReadStartListsAsync(race.Id)).Revisions.GroupBy(x => x.Plan.RunNumber).OrderBy(x => x.Key))
        { sources.Add(await ((ITimingStore)file).ReadTimingAsync(run.MaxBy(x => x.Revision)!.Id)); }
        var associations = new List<TimingReportAssociation>();
        TimingReportRun Run(TimingReplayData source)
        {
            var run = TimingReportProjection.FromTiming(source, TimingReplay.Restore(source, s_decoders));
            TimingReportBib Backup(TimingReportBib bib)
            {
                TimingReportStamp Hand(TimingReportStamp x) => x with { Precision = 2, Ticks = x.Ticks / 100_000 * 100_000, SourceReference = "manual" };
                var result = bib with { BStart = bib.AStart! with { SourceReference = "manual" }, BFinish = bib.AFinish! with { SourceReference = "manual" }, HandStart = Hand(bib.AStart!), HandFinish = Hand(bib.AFinish!) };
                associations.AddRange([new(run.Run, bib.Bib!.Value, 0, TimingReportImageRole.B, result.BStart!), new(run.Run, bib.Bib.Value, 1, TimingReportImageRole.B, result.BFinish!),
                    new(run.Run, bib.Bib.Value, 0, TimingReportImageRole.HandStart, result.HandStart!), new(run.Run, bib.Bib.Value, 1, TimingReportImageRole.HandFinish, result.HandFinish!)]);
                return result;
            }
            return run with { First = Backup(run.First), Last = Backup(run.Last), MissedA = run.MissedA.Select(x => x with { Reason = "No impulse", TimeFrom = "B" }).ToArray() };
        }
        var valid = TimingReportTests.ValidDraft();
        var draft = valid with
        {
            CompetitionId = race.Id, SourceFingerprint = TimingReportProjection.Fingerprint(sources), Runs = sources.Select(Run).ToArray(),
            Header = valid.Header with { Codex = race.Values.FisCode!, Discipline = "SL", Gender = "W", Date = race.Values.Date }
        };
        draft = draft with { Associations = associations.Distinct().ToArray() };
        Assert.Empty(TimingReportXml.Validate(draft));
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ITimingReportStore.ApplyTimingReportImportAsync), c => reports.ApplyTimingReportImportAsync(draft with { Reviewed = false }, revision, "Imported", c));
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ITimingReportStore.SaveTimingReportAsync), c => reports.SaveTimingReportAsync(draft, revision, "Reviewed", c));
        revision = await RevisionAsync();
        var saved = (await reports.ReadTimingReportAsync(race.Id))!;
        await SavedTogetherAsync(nameof(ITimingReportStore.ApproveTimingReportAsync), c => reports.ApproveTimingReportAsync(new(race.Id, saved.Revision, revision, RaceDesk, s_at, "test"), s_decoders, c));
        var report = Assert.Single(await reports.ReadApprovedTimingReportsAsync(race.Id));
        revision = await RevisionAsync();
        await SavedTogetherAsync(nameof(ITimingReportStore.SaveTimingReportSubmissionAsync), c => reports.SaveTimingReportSubmissionAsync(new(report.Id, Guid.NewGuid(), "TEST accepted", "{}", s_at), revision, c));
        Assert.Equal((Key(race.Id), "TimingReport", 1L), Row("SELECT CompetitionId, Command, 1 FROM CommandReceipts ORDER BY rowid DESC LIMIT 1"));
    }

    private async Task PdfsAsync(IPdfFactoryStore pdfs)
    {
        await SavedTogetherAsync(nameof(pdfs.SavePrintProfileAsync), c => pdfs.SavePrintProfileAsync(new(TopMm: 20), c));
        await SavedTogetherAsync(nameof(pdfs.SaveGeneratedPdfAsync), c => pdfs.SaveGeneratedPdfAsync(new("start-list", "Start list.pdf", s_at, "test", "none"), c));
        await SavedTogetherAsync(nameof(pdfs.SetPdfLiveAsync), c => pdfs.SetPdfLiveAsync("start-list", true, null, c));
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\nfirst\n%%EOF\n");
        var id = Guid.NewGuid();
        await SavedTogetherAsync(nameof(pdfs.AddCustomPdfAsync), c => pdfs.AddCustomPdfAsync(new(id, "Course", CustomPdfScope.Series, null, "course.pdf", bytes.Length, CustomPdfRules.Sha256(bytes), s_at, s_at), bytes, c));
        await SavedTogetherAsync(nameof(pdfs.RenameCustomPdfAsync), c => pdfs.RenameCustomPdfAsync(id, "Course map", s_at.AddMinutes(1), c));
        await SavedTogetherAsync(nameof(pdfs.ReplaceCustomPdfAsync), c => pdfs.ReplaceCustomPdfAsync(id, "course-2.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\nsecond\n%%EOF\n"), s_at.AddMinutes(2), c));
        await SavedTogetherAsync(nameof(pdfs.RemoveCustomPdfAsync), c => pdfs.RemoveCustomPdfAsync(id, c));
    }

    private static async Task<StartListRevision> LatestAsync(ISeriesFileSession file, Guid competitionId)
        => (await file.ReadStartListsAsync(competitionId)).Revisions.MaxBy(x => x.Revision)!;

    /// <summary>
    /// Asks for a change whose record cannot be saved: nothing of the change may be saved either, not even another file. Then
    /// asks for the same change again: it is saved, and exactly one record says who asked for it.
    /// </summary>
    private async Task SavedTogetherAsync(string change, Func<CommandContext, Task> ask)
    {
        _saved.Add(change);
        // A record of the same request is there already, so this one cannot be saved. The structure of the file stays valid.
        var taken = TestCommand.New(RaceDesk, s_at);
        Execute($"INSERT INTO CommandReceipts (RequestId, Command, Channel, Operator, At) VALUES ('{Key(taken)}', 'taken', 'System', 'x', '2026-12-12')");
        var before = Everything();
        var files = Directory.GetFiles(_root).Order(StringComparer.Ordinal).ToArray();
        var failure = await Record.ExceptionAsync(() => ask(taken));
        Assert.True(failure is SeriesFileException { InnerException: SqliteException { SqliteErrorCode: 19 } sql } && sql.Message.Contains("History is immutable", StringComparison.Ordinal),
            $"{change}: {failure?.ToString() ?? "it was saved without its record"}");
        Assert.True(before == Everything(), $"{change} was saved without its record.");
        Assert.Equal(files, Directory.GetFiles(_root).Order(StringComparer.Ordinal));

        var context = TestCommand.New(RaceDesk, s_at);
        failure = await Record.ExceptionAsync(() => ask(context));
        Assert.True(failure is null, $"{change}: {failure}");
        Assert.True(before != Everything(), $"{change} changed nothing.");
        var request = Key(context);
        Assert.Equal(("Desktop", RaceDesk, 1L), Row("SELECT Channel, Operator, (SELECT count(*) FROM CommandReceipts WHERE RequestId = R.RequestId) FROM CommandReceipts R WHERE RequestId = '" + request + "'"));
        Assert.Equal(("Committed", RaceDesk, 1L), Row("SELECT Event, Operator, (SELECT count(*) FROM ChangeLog WHERE RequestId = L.RequestId) FROM ChangeLog L WHERE RequestId = '" + request + "'"));
    }

    private (string, string, long) Row(string sql) => Read(connection =>
    {
        var row = Assert.Single(RaceRecording.Rows(connection, sql));
        return ((string)row[0].Value!, (string)row[1].Value!, (long)row[2].Value!);
    });

    private string Everything() => Read(connection =>
    {
        var text = new StringBuilder();
        foreach (var table in RaceRecording.Rows(connection, "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name").Select(x => (string)x[0].Value!).ToArray())
        {
            text.Append(table).Append('\n');
            foreach (var row in RaceRecording.Rows(connection, $"SELECT * FROM \"{table}\""))
            { text.AppendJoin('|', row.Select(x => x.Value is byte[] bytes ? Convert.ToHexString(bytes) : x.Value)).Append('\n'); }
        }
        return text.ToString();
    });

    private T Read<T>(Func<SqliteConnection, T> read)
    {
        using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        return read(connection);
    }

    private void Execute(string sql) => Read(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    });
}
