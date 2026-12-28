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
            ["competitions.list"] = null, ["competitions.show"] = race, ["competitions.checklist"] = race,
            ["competitors.find"] = null, ["competitors.show"] = new { id }, ["categories.list"] = null, ["points.lists"] = null,
            ["startlists.list"] = race, ["startlists.show"] = run, ["startlists.evidence"] = run,
            ["timing.state"] = null, ["timing.ranking"] = run, ["timing.competitor"] = new { bib = 1 },
            ["timing.timestamps"] = run, ["timing.clocks"] = null, ["devices.list"] = null,
            ["raceinfo.show"] = race, ["results.show"] = race, ["results.penalty"] = race, ["results.files"] = race,
            ["report.show"] = race, ["report.missing"] = race, ["report.files"] = race,
            ["pdf.status"] = race, ["live.status"] = null, ["announcements.list"] = race,
            ["audit.search"] = new { changed_by = "desktop" }, ["audit.show"] = new { record }
        };
        Assert.Equal(CommandCatalogue.All.Where(x => x.Risk == RiskClass.Read).Select(x => x.Name).Order(), fixtures.Keys.Order());
        foreach (var (name, args) in fixtures)
        {
            if (name == "results.penalty")
            { Assert.Equal(ControlErrors.Blocked, (await Send(name, args)).Error!.Code); continue; }
            var result = await Read(name, args);
            Assert.True(result.ValueKind is JsonValueKind.Array or JsonValueKind.Object);
        }
        var competitor = await Read("competitors.show", new { id });
        Assert.Equal(1, competitor.GetProperty("races")[0].GetProperty("places")[0].GetProperty("bib").GetInt32());
        Assert.Equal(3, (await Read("pdf.status")).GetProperty("reports").GetArrayLength());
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
        using var cli = ControlPipeTests.StartClient(_folder.FullName, "timing", "state", "--json");
        var output = await cli.StandardOutput.ReadToEndAsync(timeout.Token);
        await cli.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, cli.ExitCode);
        var expected = state.GetProperty("onCourse")[0].GetProperty("athlete");
        Assert.Equal(expected.GetRawText(), OnCourse(output).GetRawText());

        using var server = ControlPipeTests.StartClient(_folder.FullName, "mcp");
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
