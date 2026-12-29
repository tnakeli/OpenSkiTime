using System.Diagnostics;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // One draw, three independent event files. Each path creates Run 2 from its own Run 1 results.
    [AvaloniaFact]
    public async Task TwoRunRaceReplaysIdenticallyFromDesktopCliAndMcp()
    {
        var root = Directory.CreateTempSubdirectory("ost-two-runs-");
        try { await CompareTwoRunsAsync(root); }
        finally { root.Delete(true); }
    }

    private static async Task CompareTwoRunsAsync(DirectoryInfo root)
    {
        var (seed, vm) = await CreateTimingRunAsync(root.FullName, backupPreferencesStore: new(root.FullName));
        string[] channels = ["desktop", "cli", "mcp"];
        var paths = channels.ToDictionary(x => x, x => Path.Combine(root.FullName, x + ".ost"));
        await using (seed)
        using (vm)
        {
            try
            {
                await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
                await vm.Timing.TimingListeningTask;
                foreach (var path in paths.Values) { await seed.BackupAsync(path); }
            }
            finally { Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage); }
        }
        var expected = await TimeTwoRunsAsync(paths["desktop"], "desktop");
        foreach (var channel in channels.Skip(1))
        {
            var actual = await TimeTwoRunsAsync(paths[channel], channel);
            Assert.Equal(expected, actual);
        }
    }

    private static async Task<string[]> TimeTwoRunsAsync(string path, string channel)
    {
        var local = Path.Combine(Path.GetDirectoryName(path)!, channel);
        var preferences = new UiPreferencesStore(local);
        var settings = new TimingPreferencesStore(local);
        var simulator = new TimingConnection(TimingSourceType.Simulator);
        settings.Save(new([new(TimingRole.Start, simulator, 0), new(TimingRole.Finish, simulator, 1)]));
        if (channel != "desktop") { preferences.SaveAiControl(true, true); }
        if (channel == "mcp") { preferences.SaveAiPseudonyms(true); }
        var decoders = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(decoders), decoders);
        using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
            timingPreferencesStore: settings, recentSeriesStore: new(local), backupPreferencesStore: new(local),
            fisStore: new(Path.GetDirectoryName(path)!));
        vm.TimingSettings.LoadTimingPreferences();
        vm.AuditTrail.LoadUiPreferences();
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        // Closing the window waits for the automatic backup reader to release the file.
        // Disposing the view model alone only requests cancellation on a background thread.
        List<Guid> lists;
        try { lists = await RunRaceAsync(workspace, vm, local, channel); }
        finally { Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage); }
        return await ReplayRunsAsync(workspace, path, lists, decoders);
    }

    private static async Task<List<Guid>> RunRaceAsync(SeriesWorkspace workspace, DesktopViewModels vm, string local, string channel)
    {
        var desktop = channel == "desktop";
        vm.Timing.FollowTimingOrder = true;
        await using var client = new RaceClient(local, channel);
        await client.InitializeAsync();
        const string competition = "SL";
        var lists = new List<Guid>();
        for (var run = 1; run <= 2; run++)
        {
            var race = Assert.Single(vm.Series.Competitions);
            var destination = new DrawDestination(race, run);
            if (run == 2)
            {
                if (desktop)
                {
                    await vm.Draw.OpenDrawRunCommand.ExecuteAsync(destination);
                    await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
                    Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                }
                else
                {
                    var preview = await client.CallAsync("startlists.preview", new { competition, run });
                    if (channel == "mcp")
                    {
                        var rows = preview.Result!.Value.GetProperty("rows").EnumerateArray().ToArray();
                        Assert.Equal(6, rows.Length);
                        Assert.Equal(6, rows.Select(x => x.GetProperty("bib").GetInt32()).Distinct().Count());
                        Assert.Equal(Enumerable.Range(1, 6), rows.Select(x => x.GetProperty("position").GetInt32()));
                        Assert.All(rows, x => Assert.StartsWith("Competitor ", x.GetProperty("competitorId").GetString(), StringComparison.Ordinal));
                    }
                    await client.CallAsync("startlists.prepare", new { request_id = Guid.NewGuid(), basis = preview.Basis, competition, run });
                }
            }

            var list = Assert.Single((await workspace.ReadStartListsAsync(race.Id)).Revisions, x => x.Plan.RunNumber == run).Id;
            lists.Add(list);
            var timing = workspace.Timing!;
            async Task Change(string verb, object? fields = null)
            {
                var state = await client.CallAsync("timing.state", new { competition, run, list });
                var args = new Dictionary<string, object> { ["request_id"] = Guid.NewGuid(), ["basis"] = state.Basis!,
                    ["competition"] = competition, ["run"] = run, ["list"] = list };
                if (fields is not null)
                {
                    foreach (var field in JsonSerializer.SerializeToElement(fields).EnumerateObject()) { args[field.Name] = field.Value; }
                }
                await client.CallAsync("timing." + verb, args);
            }

            if (desktop) { await vm.Timing.OpenTimingRunCommand.ExecuteAsync(destination); }
            else { await Change("open"); }
            await vm.Timing.TimingListeningTask;
            Assert.True(timing.IsReceiving, vm.Timing.TimingProblem);
            Assert.True(timing.IsHeld(0));
            Assert.True(timing.IsHeld(1));
            foreach (var position in new[] { "start", "finish" })
            {
                if (desktop) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync(position); }
                else { await Change("resume", new { position }); }
            }
            var order = timing.Snapshot!.StartOrder.ToArray();
            Assert.Equal(6, order.Length);
            for (var i = 0; i < order.Length; i++)
            {
                var bib = order[i];
                Assert.Equal(bib, timing.ArmedStart);
                async Task Pulse(string position, string time)
                {
                    if (desktop)
                    {
                        vm.Timing.SimulationTime = time;
                        await vm.Timing.SimulatePulseCommand.ExecuteAsync(position);
                    }
                    else { await Change("pulse", new { position, role = "A", time }); }
                    var status = position == "start" ? TimingStatus.OnCourse : TimingStatus.Finished;
                    await WaitTimingAsync(vm, () => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == status);
                }
                await Pulse("start", FormattableString.Invariant($"1{run}:{i:D2}:00.1234567"));
                await Pulse("finish", FormattableString.Invariant($"1{run}:{i:D2}:{40 + i:D2}.9876543"));
            }
            var last = order[^1];
            const string reason = "Check the jury record";
            if (desktop)
            {
                vm.Timing.SelectTimingBibs([last], last);
                vm.Timing.TimingReason = reason;
                await vm.Timing.ClassifyTimingCommand.ExecuteAsync("DNF");
            }
            else { await Change("classify", new { bib = last, status = "DNF", reason }); }
            Assert.Equal(TimingStatus.DNF, timing.Snapshot!.Results.Single(x => x.Bib == last).Status);
            if (desktop)
            {
                vm.Timing.TimingReason = reason;
                await vm.Timing.UndoLastTimingChangeCommand.ExecuteAsync(null);
                await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            }
            else
            {
                var history = await client.CallAsync("timing.history", new { competition, run, list });
                var audit = history.Result!.Value.GetProperty("rows")[0].GetProperty("id").GetString();
                await Change("undo", new { audit, reason });
                var status = await client.CallAsync("app.status", new { });
                await client.CallAsync("app.navigate", new { request_id = Guid.NewGuid(), basis = status.Basis, view = "Competitors" });
            }
            await vm.Timing.TimingListeningTask;
            Assert.False(timing.IsActive);
        }

        return lists;
    }

    private static async Task<string[]> ReplayRunsAsync(SeriesWorkspace workspace, string path, List<Guid> lists, AlgeDecoderFactory decoders)
    {
        // Reconstruct from disk, including the original seven-decimal signals and the reverted jury decision.
        await workspace.OpenAsync(path);
        var facts = new List<string>();
        foreach (var list in lists)
        {
            var source = await workspace.ReadTimingAsync(list);
            var replay = TimingReplay.Restore(source, decoders);
            Assert.True(replay.Complete);
            Assert.Equal(12, source.Packets.Count);
            Assert.Equal(12, replay.Observations.Count);
            Assert.All(replay.Results, result => Assert.Equal(TimingStatus.Finished, result.Status));
            Assert.Single(replay.Audit, x => x.ReversesId.HasValue);
            facts.Add(JsonSerializer.Serialize(new
            {
                replay.StartOrder,
                results = replay.Results.Select(x => new { x.CompetitorId, x.Bib, x.Status, x.Rank, x.Hundredths }),
                impulses = replay.Observations.Select(x => new { x.Bib, x.Observation.DeviceTicks, x.Observation.Channel, x.Observation.Precision }),
                decisions = replay.Audit.Select(x => new { x.After.Kind, x.After.Status, x.After.Bib, x.After.CompetitorId, x.ReversesId, x.Reason }),
                packets = source.Packets.Select(x => Convert.ToBase64String(x.Bytes))
            }));
        }
        return facts.ToArray();
    }

    private sealed class RaceClient(string local, string channel) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(3));
        private Process? _server;
        private int _id;

        public async Task InitializeAsync()
        {
            if (channel != "mcp") { return; }
            _server = ControlProcess.Start(local, "mcp");
            await Rpc("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "Synthetic", version = "1" } });
            await _server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        private async Task<JsonElement> Rpc(string method, object parameters)
        {
            var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++_id, method, @params = parameters });
            await _server!.StandardInput.WriteLineAsync(payload);
            var response = await _server.StandardOutput.ReadLineAsync(_timeout.Token);
            return JsonSerializer.Deserialize<JsonElement>(response!).GetProperty("result");
        }

        public async Task<ControlReply> CallAsync(string command, object arguments, bool expectApproval = false, string? expectedError = null)
        {
            if (expectApproval) { expectedError = ControlErrors.ApprovalRequired; }
            string body;
            if (_server is not null)
            {
                var definition = CommandCatalogue.Find(command)!;
                var name = definition.Risk == RiskClass.Read ? "run_read" :
                    definition.Risk is RiskClass.Approval or RiskClass.ApprovalAlways ? "run_with_approval" :
                    command == "timing.undo" ? "undo_change" :
                    CommandCatalogue.IsTimingCorrection(command) ? "correct_timing" : definition.Area == "timing" ? "control_timing" : "run_change";
                var result = await Rpc("tools/call", new { name, arguments = name == "undo_change" ? arguments : new { command, arguments } });
                body = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            }
            else
            {
                Assert.Equal("cli", channel);
                var options = new List<string> { command };
                foreach (var item in JsonSerializer.SerializeToElement(arguments).EnumerateObject())
                {
                    options.Add("--" + item.Name.Replace('_', '-'));
                    options.Add(item.Value.ToString());
                }
                using var process = ControlProcess.Start(local, options.ToArray());
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync(_timeout.Token);
                    var errors = process.StandardError.ReadToEndAsync(_timeout.Token);
                    await process.WaitForExitAsync(_timeout.Token);
                    body = await output;
                    Assert.True(process.ExitCode == (expectedError is null ? 0 : ControlErrors.ExitCode(expectedError)),
                        command + " " + await errors + body);
                }
                finally { if (!process.HasExited) { process.Kill(); } }
            }
            var reply = JsonSerializer.Deserialize(body, ControlJson.Default.ControlReply)!;
            if (expectedError is not null) { Assert.True(reply.Error?.Code == expectedError, command + " " + body); }
            else { Assert.True(reply.Error is null && reply.Result is not null, command + " " + body); }
            return reply;
        }

        public async ValueTask DisposeAsync()
        {
            using (_timeout)
            using (_server)
            {
                if (_server is null) { return; }
                try
                {
                    _server.StandardInput.Close();
                    await _server.WaitForExitAsync(_timeout.Token);
                    Assert.Equal(0, _server.ExitCode);
                }
                finally { if (!_server.HasExited) { _server.Kill(); } }
            }
        }
    }
}
