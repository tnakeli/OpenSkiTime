using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Cli;
using OpenSkiTime.AiControl;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ControlReadTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("openskitime-reads-");
    private readonly AlgeDecoderFactory _decoders = new();
    private string FileName => Path.Combine(_folder.FullName, "test.ost");

    public void Dispose() => _folder.Delete(true);

    private ControlHost Start(SeriesWorkspace workspace) => new(_folder.FullName, new ReadDispatcher(workspace,
        _decoders, new SqliteAuditTrailReader(_decoders), _ => new DesktopStatus(), ReportStatusService.GetStatus));

    private Task<ControlReply> Send(string name, object? args = null) =>
        new ControlClient(_folder.FullName, "cli", "test", "1").SendAsync(null,
            new(Guid.NewGuid(), name, args is null ? null : JsonSerializer.SerializeToElement(args)), TestContext.Current.CancellationToken);

    private async Task<JsonElement> Read(string name, object? args = null)
    {
        var reply = await Send(name, args);
        Assert.True(reply.Error is null, name + " " + reply.Error);
        Assert.False(string.IsNullOrEmpty(reply.Basis));
        return reply.Result!.Value;
    }

    [Fact]
    public async Task DoctorChecksTheRequestedWindowAndNeverPrintsEventData()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<string> Doctor(int expected, params string[] args)
        {
            using var process = ControlProcess.Start(_folder.FullName, ["doctor", "--json", .. args]);
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            Assert.Equal(expected, process.ExitCode);
            if (expected == 0) { Assert.Empty(await error); }
            else { Assert.Empty(await output); }
            return expected == 0 ? await output : await error;
        }
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        Assert.Contains(ControlErrors.NotAvailable, await Doctor(5), StringComparison.Ordinal);
        await using var host = Start(workspace);
        var empty = await Doctor(0);
        var result = JsonSerializer.Deserialize<JsonElement>(empty);
        Assert.Equal(["instance", "version", "protocol", "access"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("read", result.GetProperty("access").GetString());
        Assert.Equal(host.Record.Instance, result.GetProperty("instance").GetGuid());
        Assert.Equal(ControlProtocol.Version, result.GetProperty("protocol").GetInt32());
        Assert.Equal(ControlProtocol.Build, result.GetProperty("version").GetString());
        await TimingStorageTests.SeedAsync(workspace, FileName, 3);
        await using var second = Start(workspace);
        Assert.Contains(ControlErrors.Invalid, await Doctor(2), StringComparison.Ordinal);
        Assert.Equal(empty, await Doctor(0, "--instance", host.Record.Instance.ToString()));
        Assert.Contains(ControlErrors.NotAvailable, await Doctor(5, "--instance", Guid.NewGuid().ToString()), StringComparison.Ordinal);
        Assert.Contains(ControlErrors.Invalid, await Doctor(2, "--changes", "true"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PseudonymsKeepLocalSourceRowsAndHistoryOutOfClientReplies()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var date = TimingRulesTests.Date;
        await workspace.CreateAsync(FileName, new("PrivateEvent", "Venue", "HiddenClub", date, date, "FIN", "2026/27"));
        await using var changes = new ChangeRequests(workspace, () => true, new LocalCommandHistory(_folder.FullName));
        var reads = new ReadDispatcher(workspace, _decoders, new SqliteAuditTrailReader(_decoders),
            _ => new DesktopStatus { RecentFiles = [FileName] }, ReportStatusService.GetStatus, () => changes,
            new ControlFiles(Path.Combine(_folder.FullName, "settings"), () => workspace.FilePath, () => ""), pseudonymise: true);
        Assert.Null(reads.SeriesName);
        await using var host = new ControlHost(_folder.FullName, new ControlDispatcher(workspace, reads, () => changes));
        var path = Path.Combine(_folder.FullName, "HiddenClub.tsv");
        await File.WriteAllTextAsync(path, "Code\tSurname\tClub\n990432\tSecretName\tHiddenClub\n990433\tOtherName\tHiddenClub");
        var preview = await Send("import.preview", new { path, limit = 1 });
        Assert.Null(preview.Error);
        var totals = preview.Result!.Value;
        Assert.False(totals.TryGetProperty("rows", out _));
        Assert.True(totals.GetProperty("rowsWithheld").GetBoolean());
        Assert.Equal(2, totals.GetProperty("context").GetProperty("additions").GetInt32());
        var id = Guid.NewGuid();
        var request = new { request_id = id, basis = preview.Basis, path };
        var client = new ControlClient(_folder.FullName, "mcp", "SecretName", "1");
        var change = await client.SendAsync(null, new(id, "import.add", JsonSerializer.SerializeToElement(request)),
            TestContext.Current.CancellationToken);
        Assert.Null(change.Error);
        var saved = await workspace.ReadCompetitorDeskAsync();
        Assert.Equal(2, saved.Competitors.Count);
        Assert.All(saved.Competitors, x => Assert.Equal("HiddenClub", x.Values.Club));

        var people = await Read("competitors.find");
        var rows = people.GetProperty("rows");
        var first = rows[0].GetProperty("id").GetString();
        var club = rows[0].GetProperty("club").GetString();
        Assert.NotEqual(first, rows[1].GetProperty("id").GetString());
        Assert.Equal(club, rows[1].GetProperty("club").GetString());
        Assert.Equal(2, (await Read("competitors.find", new { text = club })).GetProperty("total").GetInt32());
        Assert.Equal(1, (await Read("competitors.find", new { text = first })).GetProperty("total").GetInt32());
        var history = await Read("audit.search", new { area = "current_state", limit = 1 });
        var record = history.GetProperty("rows")[0].GetProperty("record").GetString();
        Assert.StartsWith("Record ", record, StringComparison.Ordinal);
        var blocked = await Send("audit.search", new { text = "SecretName" });
        Assert.Equal(ControlErrors.Invalid, blocked.Error?.Code);
        var missing = await Send("import.preview", new { path = Path.Combine(_folder.FullName, "SecretName.tsv") });
        Assert.NotNull(missing.Error);
        foreach (var reply in new[] { preview, change, blocked, missing, await Send("app.status"), await Send("competitors.find"),
            await Send("series.show"), await Send("series.recent"), await Send("audit.search"), await Send("audit.show", new { record }) })
        {
            var json = JsonSerializer.Serialize(reply, ControlJson.Default.ControlReply);
            foreach (var value in new[] { "SecretName", "OtherName", "990432", "990433", "HiddenClub", "PrivateEvent", "test.ost" })
            { Assert.DoesNotContain(value, json, StringComparison.OrdinalIgnoreCase); }
            Assert.All(saved.Competitors, x => Assert.DoesNotContain(x.Id.ToString(), json, StringComparison.OrdinalIgnoreCase));
        }

        // The user can also supply real data directly, including a club name which resembles a reference.
        var addition = Guid.NewGuid();
        var values = new { request_id = addition, basis = (await Send("series.show")).Basis,
            surname = "Example", first_name = "Test", club_name = "Club North Hill" };
        Assert.Null((await client.SendAsync(null, new(addition, "competitors.save", JsonSerializer.SerializeToElement(values)),
            TestContext.Current.CancellationToken)).Error);
        Assert.Contains((await workspace.ReadCompetitorDeskAsync()).Competitors, x => x.Values.Club == "Club North Hill");
        Assert.DoesNotContain("North Hill", (await Read("competitors.find")).GetRawText(), StringComparison.OrdinalIgnoreCase);

        await workspace.CloseAsync();
        Assert.Null(workspace.Session.Aliases.FindCompetitor(first!));
        Assert.Null(workspace.Session.Aliases.FindClub(club!));
        await workspace.CreateAsync(Path.Combine(_folder.FullName, "next.ost"), new("Next", "Venue", "Club", date, date, "FIN", "2026/27"));
        Assert.Equal(ControlErrors.Invalid, (await Send("competitors.show", new { id = first })).Error?.Code);
        Assert.NotNull((await Send("audit.show", new { record })).Error);
        Assert.Empty((await workspace.ReadCompetitorDeskAsync()).Competitors);
    }

    [Fact]
    public async Task McpAsksForTheOperatorsWindowBeforeReadingAnyRace()
    {
        await using var first = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        await using var second = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        await TimingStorageTests.SeedAsync(first, FileName, 3);
        await using var a = Start(first);
        await using var b = Start(second);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = ControlProcess.Start(_folder.FullName, "mcp");
        try
        {
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"practice","version":"1"}}}""");
            Assert.NotNull(await server.StandardOutput.ReadLineAsync(limit.Token));
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            async Task<JsonElement> Status(int id, object arguments, bool error = false)
            {
                await server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id, method = "tools/call", @params = new { name = "status", arguments }
                }));
                var line = await server.StandardOutput.ReadLineAsync(limit.Token);
                Assert.NotNull(line);
                var result = JsonSerializer.Deserialize<JsonElement>(line).GetProperty("result");
                Assert.Equal(error, result.TryGetProperty("isError", out var failed) && failed.GetBoolean());
                return JsonSerializer.Deserialize<JsonElement>(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            }
            var choice = await Status(2, new { }, error: true);
            Assert.Equal(ControlErrors.Invalid, choice.GetProperty("code").GetString());
            Assert.Contains("Settings → AI control", choice.GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(a.Record.Instance.ToString(), choice.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(b.Record.Instance.ToString(), choice.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Null(a.LastConnection);
            Assert.Null(b.LastConnection);
            var selected = await Status(3, new { instance = b.Record.Instance });
            Assert.Equal(JsonValueKind.Null, selected.GetProperty("result").GetProperty("series").ValueKind);
            Assert.Null(a.LastConnection);
            Assert.NotNull(b.LastConnection);
            server.StandardInput.Close();
            await server.WaitForExitAsync(limit.Token);
            Assert.Equal(0, server.ExitCode);
        }
        finally { if (!server.HasExited) { server.Kill(); } }
    }

    [Fact]
    public async Task EveryReadRunsThroughThePipeWithoutChangingTheFileOrSelection()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        await using var host = Start(workspace);
        Assert.Equal(JsonValueKind.Null, (await Read("app.status")).GetProperty("series").ValueKind);
        Assert.Equal(ControlErrors.Blocked, (await Send("competitions.list")).Error!.Code);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 3);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var viewed = new RunSelection(list.Plan.CompetitionId, 1);
        workspace.Session.View(viewed);
        var projection = timing.Snapshot;
        var original = workspace.Session.Series;
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = FileName, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA data_version";
        var before = await version.ExecuteScalarAsync();
        var hash = SHA256.HashData(await File.ReadAllBytesAsync(FileName));
        var events = await Read("audit.search");
        var record = events.GetProperty("rows")[0].GetProperty("record").GetString();
        var race = new { competition = "SL1" };
        var run = new { competition = "0001", run = 1 };
        var id = list.Plan.Entries[0].Entrant.CompetitorId;
        var fixtures = new Dictionary<string, object?>
        {
            ["app.status"] = null, ["series.show"] = null, ["series.recent"] = null,
            ["backups.settings"] = null, ["categories.presets"] = null, ["categories.preset"] = null,
            ["lookups.show"] = new { operation = Guid.NewGuid() },
            ["points.search"] = new { search = "990" }, ["points.preview"] = null,
            ["skialp.preview"] = new { path = Path.Combine(_folder.FullName, "Event901.scdb"), scope = "Competitors" },
            ["copy.sources"] = null, ["copy.preview"] = new { part = "CategoryRules", path = Path.Combine(_folder.FullName, "other.ost") },
            ["requests.wait"] = new { request_id = Guid.NewGuid() },
            ["import.preview"] = new { path = Path.Combine(_folder.FullName, "entries.tsv") },
            ["competitions.list"] = null, ["competitions.show"] = race, ["competitions.checklist"] = race,
            ["competitors.find"] = null, ["competitors.show"] = new { id }, ["categories.list"] = null, ["points.lists"] = null,
            ["startlists.list"] = race, ["startlists.show"] = run, ["startlists.evidence"] = run,
            ["startlists.preview"] = run,
            ["timing.state"] = null, ["timing.ranking"] = run, ["timing.competitor"] = new { bib = 1 },
            ["timing.history"] = run,
            ["timing.eet-preview"] = new { run.competition, run.run, list = list.Id, bib = 1, position = "start",
                source = "HandTime", time = "10:00:00.15", reason = "Missing start" },
            ["timing.timestamps"] = run, ["timing.clocks"] = null, ["devices.list"] = null,
            ["raceinfo.show"] = race, ["results.show"] = race, ["results.penalty"] = race, ["results.files"] = race,
            ["report.settings"] = null, ["report.show"] = race, ["report.missing"] = race, ["report.files"] = race,
            ["pdf.status"] = race, ["live.status"] = null, ["announcements.list"] = race,
            ["audit.search"] = new { changed_by = "desktop" }, ["audit.show"] = new { record }
        };
        Assert.Equal(CommandCatalogue.All.Where(x => x.Risk == RiskClass.Read).Select(x => x.Name).Order(), fixtures.Keys.Order());
        foreach (var (name, args) in fixtures)
        {
            if (name == "requests.wait")
            {
                var values = JsonSerializer.SerializeToElement(args);
                var answer = await new ControlClient(_folder.FullName, "cli", "test", "1").SendAsync(null,
                    new(values.GetProperty("request_id").GetGuid(), name, values), TestContext.Current.CancellationToken);
                Assert.Equal(ControlErrors.Blocked, answer.Error!.Code);
                continue;
            }
            if (name is "timing.eet-preview" or "results.penalty" or "import.preview" or "report.settings" or "backups.settings" or "categories.presets" or "categories.preset" or "copy.preview" or
                "skialp.preview" or "lookups.show" or "points.search" or "points.preview" or "startlists.preview")
            { Assert.Equal(ControlErrors.Blocked, (await Send(name, args)).Error!.Code); continue; }
            var result = await Read(name, args);
            Assert.True(result.ValueKind is JsonValueKind.Array or JsonValueKind.Object);
        }
        var competitor = await Read("competitors.show", new { id });
        Assert.Equal(1, competitor.GetProperty("races")[0].GetProperty("places")[0].GetProperty("bib").GetInt32());
        Assert.Equal(3, (await Read("pdf.status")).GetProperty("reports").GetArrayLength());
        var organization = (await Read("competitions.checklist", race)).GetProperty("organization");
        Assert.DoesNotContain(organization.EnumerateArray(), item =>
            item.GetProperty("label").GetString() == RaceInformation.JuryFunctionLabel("TechnicalDelegate"));
        Assert.Equal(before, await version.ExecuteScalarAsync());
        Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(FileName)));
        Assert.Same(original, workspace.Session.Series);
        Assert.Same(projection, timing.Snapshot);
        Assert.Equal(viewed, workspace.Session.Viewed);
    }

    [Fact]
    public async Task PagingAndAuditReferencesCannotCrossAFilterEditOrReopening()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 4);
        await using var host = Start(workspace);
        var first = await Read("competitors.find", new { limit = 2 });
        var cursor = first.GetProperty("next").GetString();
        var second = await Read("competitors.find", new { cursor, limit = 2 });
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next").ValueKind);
        Assert.Equal(4, new[] { first, second }.SelectMany(page => page.GetProperty("rows").EnumerateArray())
            .Select(x => x.GetProperty("id").GetGuid()).Distinct().Count());
        Assert.Equal(ControlErrors.Conflict, (await Send("competitors.find", new { cursor, limit = 2, text = "TEST" })).Error!.Code);
        Assert.Equal(ControlErrors.Invalid, (await Send("timing.state", new { run = 1 })).Error!.Code);
        Assert.Equal(ControlErrors.Invalid, (await Send("series.open", new { path = FileName })).Error!.Code);
        var auditPage = await Read("audit.search", new { limit = 1 });
        var record = auditPage.GetProperty("rows")[0].GetProperty("record").GetString();
        var next = auditPage.GetProperty("next").GetString();
        await Read("audit.search", new { limit = 1, cursor = next });
        await workspace.SaveDeskRowAsync(null, new("EXTRA", "Test", 2000, null, null, null, Gender.Female),
            list.Plan.CompetitionId, true, null, workspace.Session.Series!.Revision);
        Assert.Equal(ControlErrors.Conflict, (await Send("competitors.find", new { cursor, limit = 2 })).Error!.Code);
        Assert.Equal(ControlErrors.Conflict, (await Send("audit.search", new { limit = 1, cursor = next })).Error!.Code);
        var basis = (await Send("series.show")).Basis;
        await workspace.OpenAsync(FileName);
        Assert.NotEqual(basis, (await Send("series.show")).Basis);
        Assert.Equal(ControlErrors.Conflict, (await Send("audit.show", new { record })).Error!.Code);
    }

    [Fact]
    public async Task AReadWithoutAnArgumentsObjectCanContinueOnTheNextPage()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        await TimingStorageTests.SeedAsync(workspace, FileName, CommandCatalogue.DefaultPage + 1);
        await using var host = Start(workspace);
        var first = await Read("competitors.find");
        var cursor = first.GetProperty("next").GetString();
        var second = await Read("competitors.find", new { cursor });
        Assert.Single(second.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task SeparateFieldsOfTheSameRunKeepTheirOwnBlockersAndStartLists()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var date = TimingRulesTests.Date;
        var race = new CompetitionValues("Club race", "CR", date, Discipline.Slalom, RaceType.Club, 2, 0);
        var series = await workspace.CreateAsync(FileName, new("Synthetic", "Test", "Test", date, date, "FIN", "2026/27"));
        series = await workspace.SaveCompetitionAsync(null, race, series.Revision);
        var id = series.Competitions[0].Id;
        var revision = series.Revision;
        var entrants = new List<DrawEntrant>();
        foreach (var gender in new[] { Gender.Female, Gender.Male })
        {
            var athlete = new CompetitorValues("TEST", gender.ToString(), 2000, null, "FIN", "Club", gender);
            var saved = await workspace.SaveDeskRowAsync(null, athlete, id, true, null, revision);
            revision = saved.Revision;
            entrants.Add(new(saved.Value.Id, athlete, null, "Open"));
        }
        foreach (var entrant in entrants)
        {
            var setup = new StartOrderSetup([new("Open", ["Open"], new(), new(), "synthetic")]);
            var plan = FlexStartOrder.FirstRun(id, race, entrant.Athlete.Gender, [entrant], PointsListSource.None,
                new(FirstBib: entrant.Athlete.Gender == Gender.Female ? 1 : 21), setup);
            revision = (await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Draw", TimingRulesTests.At))).SeriesRevision;
        }
        await using var host = Start(workspace);
        var blockers = (await Read("report.missing", new { competition = "CR" })).GetProperty("blockers");
        Assert.Equal(2, blockers.GetArrayLength());
        Assert.All(blockers.EnumerateArray(), x => Assert.Equal("NotStarted", x.GetProperty("captureIssue").GetString()));
        var male = blockers.EnumerateArray().Single(x => x.GetProperty("gender").GetString() == "Male");
        var list = male.GetProperty("list").GetGuid();
        Assert.Equal(ControlErrors.Invalid, (await Send("timing.state", new { competition = "CR", run = 1 })).Error!.Code);
        var args = new { competition = "CR", run = 1, list };
        var target = new { competition = "CR", run = 1, bib = 21 };
        Assert.Equal(ControlErrors.Invalid, (await Send("competitors.show", target)).Error?.Code);
        Assert.Equal(entrants[1].CompetitorId,
            (await Read("competitors.show", new { target.competition, target.run, target.bib, list })).GetProperty("id").GetGuid());
        Assert.Equal(ControlErrors.Invalid, (await Send("competitors.show", new { target.competition, target.run, bib = 1, list })).Error?.Code);
        Assert.Equal(21, (await Read("startlists.show", args)).GetProperty("rows")[0].GetProperty("bib").GetInt32());
        Assert.Equal(21, (await Read("timing.state", args)).GetProperty("next")[0].GetProperty("bib").GetInt32());

        var firstLists = (await workspace.ReadStartListsAsync(id)).Revisions;
        foreach (var first in firstLists)
        {
            var started = await workspace.MarkRunStartedAsync(first.Id, revision, "Operator", TimingRulesTests.At);
            revision = started.SeriesRevision;
            await Finish(first);
            if (first.Plan.Gender == Gender.Male) { continue; }
            var version = TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id));
            var plan = FlexStartOrder.LaterRun(started.Revisions.Single(x => x.Id == first.Id), [], first.Plan.Setup!);
            var saved = await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Second run", TimingRulesTests.At, version));
            revision = saved.SeriesRevision;
            await Finish(saved.Revisions.Single(x => x.Plan.RunNumber == 2));
        }
        var results = (await Read("results.show", new { competition = "CR" })).GetProperty("context");
        Assert.True(results.GetProperty("provisional").GetBoolean());
        Assert.Equal(2, Assert.Single(results.GetProperty("missing").EnumerateArray()).GetInt32());

        async Task Finish(StartListRevision run)
        {
            var timing = workspace.Timing!;
            await timing.SelectRunAsync(run.Id);
            await timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", date, Simulation: true), "Test");
            await timing.StopAsync();
            await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: run.Plan.Entries[0].Entrant.CompetitorId,
                Hundredths: 6000), "Test", "Synthetic verified time");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]
    [InlineData("L")]
    [InlineData("W")]
    public async Task SavedDraftKeepsTheApplicableCaptureBlockers(string gender)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 1);
        var template = TimingReportTests.ValidDraft();
        var draft = template with { CompetitionId = list.Plan.CompetitionId, Header = template.Header with { Gender = gender } };
        await workspace.SaveTimingReportAsync(draft, (await workspace.ReadAsync()).Revision, "Test", "Saved draft", TimingRulesTests.At);
        await using var host = Start(workspace);
        var report = await Read("report.missing", new { competition = "SL1" });
        Assert.Equal(2, Assert.Single(report.GetProperty("missingRuns").EnumerateArray()).GetInt32());
        var blocker = Assert.Single(report.GetProperty("blockers").EnumerateArray());
        Assert.Equal("NotStarted", blocker.GetProperty("captureIssue").GetString());
    }

    private sealed class OpenSession(ISeriesFileSession session) : ISeriesFileStore
    {
        public Task<ISeriesFileSession> OpenAsync(string filePath, CancellationToken ct = default) => Task.FromResult(session);
        public Task<bool> RequiresUpgradeAsync(string filePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ISeriesFileSession> CreateAsync(string filePath, SeriesValues values, IReadOnlyList<CompetitionValues>? competitions,
            IReadOnlyList<CategoryRuleValues>? categories, CommandContext context, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpgradeAsync(string filePath, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task CommittedCaptureWithoutItsLiveProjectionRequestsARetry()
    {
        StartListRevision list;
        await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders))
        { list = await TimingStorageTests.SeedAsync(seed, FileName, 1); }
        var session = await new SqliteSeriesFileStore().OpenAsync(FileName);
        await using var workspace = new SeriesWorkspace(new OpenSession(session), _decoders);
        await workspace.OpenAsync(FileName);
        await using var host = Start(workspace);
        var store = (ITimingStore)session;
        var capture = await store.BeginCaptureAsync(list.Id, new("Test", "Synthetic", TimingRulesTests.Date), "Test", TimingRulesTests.At);
        try
        {
            var reply = await Send("report.missing", new { competition = "SL1" });
            Assert.Equal(ControlErrors.Conflict, reply.Error!.Code);
            Assert.Null(reply.Result);
        }
        finally { await store.EndCaptureAsync(capture.Id, TimingRulesTests.At); }
    }

    [Fact]
    public async Task RestartingTheSameListDoesNotHideAPreviousInterruptedSession()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 1);
        var options = new CaptureOptions("Simulator", "Test", TimingRulesTests.Date, Simulation: true);
        await using (var session = await new SqliteSeriesFileStore().OpenAsync(FileName))
        {
            var store = (ITimingStore)session;
            var capture = await store.BeginCaptureAsync(list.Id, options, "Operator", TimingRulesTests.At);
            await store.EndCaptureAsync(capture.Id, TimingRulesTests.At);
        }
        // Model a crash at the persisted boundary, without leaving a live capture lease in the test process.
        await using (var sql = new SqliteConnection($"Data Source={FileName};Pooling=False"))
        {
            await sql.OpenAsync();
            using var interrupt = sql.CreateCommand();
            interrupt.CommandText = "UPDATE TimingCaptures SET CleanStop=0, StoppedAt=NULL";
            Assert.Equal(1, await interrupt.ExecuteNonQueryAsync());
        }
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.StartAsync(new SimulatorTimingSource(), options, "Test");
        await using var host = Start(workspace);
        var missing = await Read("report.missing", new { competition = "SL1" });
        Assert.True(missing.GetProperty("isLive").GetBoolean());
        Assert.Equal("Interrupted", missing.GetProperty("blockers")[0].GetProperty("captureIssue").GetString());
        Assert.True(missing.GetProperty("blockers")[0].GetProperty("isBlocked").GetBoolean());
        await timing.StopAsync();
    }

    [Fact]
    public async Task ForerunnerLettersAndUnmatchedBackupImpulsesAreNeverBibNumbers()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var runner = new TimingForerunner("A", "Synthetic", "TEST", "FIN");
        await ForerunnerTimingTests.SaveForerunnersAsync(workspace, list, runner);
        await timing.SetForerunnersAsync(list.Id, [runner]);
        await timing.FollowStartOrderAsync(true);
        var options = new CaptureOptions("Simulator", "Test", TimingRulesTests.Date, Simulation: true);
        var source = new SimulatorTimingSource();
        var backup = new SimulatorTimingSource();
        await timing.StartAsync(source, options, "Test");
        await workspace.Auxiliary!.StartAsync(list.Id, AuxiliaryTimingRole.B, backup, options, "Test");
        await using var host = Start(workspace);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
        await backup.PulseAsync(1, TimeSpan.FromHours(13).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.ArmedFinish == runner.Key &&
            workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets == 1);
        var finish = (await Read("timing.state")).GetProperty("positions")[1];
        Assert.Equal(JsonValueKind.Null, finish.GetProperty("expected").ValueKind);
        Assert.Equal("A", finish.GetProperty("expectedForerunner").GetString());
        var stamp = (await Read("timing.timestamps")).GetProperty("rows")[0];
        Assert.Equal(JsonValueKind.Null, stamp.GetProperty("bib").ValueKind);
        Assert.Equal("A", stamp.GetProperty("forerunnerLetter").GetString());
        var rows = (await Read("timing.clocks")).GetProperty("rows").EnumerateArray().ToArray();
        Assert.All(rows, x => Assert.Equal(JsonValueKind.Null, x.GetProperty("bib").ValueKind));
        Assert.Equal("finish", rows.Single(x => x.GetProperty("clock").GetString() == "B").GetProperty("position").GetString());
        Assert.Equal("A", rows.Single(x => x.GetProperty("clock").GetString() == "hand").GetProperty("forerunnerLetter").GetString());
        var auditRows = (await Read("audit.search")).GetProperty("rows").EnumerateArray();
        Assert.Contains(auditRows, x => x.GetProperty("isForerunner").GetBoolean() &&
            x.GetProperty("bib").ValueKind == JsonValueKind.Null);
        var key = stamp.GetProperty("key").GetString();
        await timing.CorrectAsync(new(DecisionKind.Assignment, key, Bib: 1), "Test", "Reassign start");
        var decisions = (await Read("timing.competitor", new { bib = 1 })).GetProperty("decisions").EnumerateArray();
        var before = decisions.Single(x => x.GetProperty("reason").GetString() == "Reassign start").GetProperty("before");
        Assert.Equal(JsonValueKind.Null, before.GetProperty("bib").ValueKind);
        Assert.Equal("A", before.GetProperty("forerunnerLetter").GetString());
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        await timing.StopAsync();
    }

    [Fact]
    public async Task LiveReadsKeepTheExactTicksAndNeverTreatRunningCaptureAsInterrupted()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), _decoders);
        var list = await TimingStorageTests.SeedAsync(workspace, FileName, 2);
        await using var host = Start(workspace);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Test");
        await timing.ArmAsync(1, null);
        var start = TimeSpan.FromHours(12).Ticks + 9999999;
        await source.PulseAsync(0, start);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.OnCourse);
        var state = await Read("timing.state");
        Assert.Equal(0, state.GetProperty("needsReview").GetInt32());
        Assert.Equal(1, state.GetProperty("onCourse")[0].GetProperty("athlete").GetProperty("bib").GetInt32());
        await CheckClientsOnCourseAsync(state);
        var stamps = await Read("timing.timestamps");
        var stamp = stamps.GetProperty("rows")[0];
        Assert.Equal(JsonValueKind.String, stamp.GetProperty("deviceTicks").ValueKind);
        Assert.Equal("12:00:00.9999999", stamp.GetProperty("time").GetString());
        var race = new { competition = "SL1" };
        Assert.DoesNotContain("Interrupted", (await Read("report.missing", race)).GetRawText(), StringComparison.Ordinal);
        Assert.True((await Read("results.show", race)).GetProperty("context").GetProperty("provisional").GetBoolean());
        await timing.ArmAsync(null, 1);
        await source.PulseAsync(1, start + 63 * TimeSpan.TicksPerSecond - 1);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[0].Status == TimingStatus.Finished);
        var row = (await Read("timing.ranking")).GetProperty("rows")[0];
        Assert.Equal("6299", row.GetProperty("hundredths").GetString());
        Assert.Equal(1, row.GetProperty("rank").GetInt32());
        Assert.Equal(1, row.GetProperty("runRank").GetInt32());
        Assert.Equal("100 ns", stamps.GetProperty("context").GetProperty("tickUnit").GetString());
        var old = await Read("timing.timestamps", new { limit = 1 });
        var cursor = old.GetProperty("next").GetString();
        var revision = workspace.Session.Series!.Revision;
        await timing.ArmAsync(2, null);
        await source.PulseAsync(0, start + 80 * TimeSpan.TicksPerSecond);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results[1].Status == TimingStatus.OnCourse);
        Assert.Equal(revision, workspace.Session.Series!.Revision);
        Assert.Equal(ControlErrors.Conflict, (await Send("timing.timestamps", new { limit = 1, cursor })).Error!.Code);
        Assert.True(timing.IsActive);
        await timing.StopAsync();
        var replay = await Read("timing.ranking", new { competition = "SL1", run = 1 });
        Assert.Equal(row.GetRawText(), replay.GetProperty("rows")[0].GetRawText());
    }

    private async Task CheckClientsOnCourseAsync(JsonElement state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cli = ControlProcess.Start(_folder.FullName, "timing", "state", "--json");
        var output = await cli.StandardOutput.ReadToEndAsync(timeout.Token);
        await cli.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, cli.ExitCode);
        var expected = state.GetProperty("onCourse")[0].GetProperty("athlete");
        Assert.Equal(expected.GetRawText(), OnCourse(output).GetRawText());

        using var server = ControlProcess.Start(_folder.FullName, "mcp");
        try
        {
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"race","version":"1"}}}""");
            var ready = await server.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(ready);
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"read_timing","arguments":{}}}""");
            var response = await server.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(response);
            var text = JsonSerializer.Deserialize<JsonElement>(response).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
            Assert.Equal(expected.GetRawText(), OnCourse(text!).GetRawText());
            server.StandardInput.Close();
            await server.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, server.ExitCode);
        }
        finally { if (!server.HasExited) { server.Kill(); } }

        static JsonElement OnCourse(string json) =>
            JsonSerializer.Deserialize<JsonElement>(json).GetProperty("result").GetProperty("onCourse")[0].GetProperty("athlete");
    }
}
