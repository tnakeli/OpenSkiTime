using System.IO.Pipes;
using System.Net.Http.Json;
using System.Text.Json;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.ControlPanel;
using OpenSkiTime.LiveTiming.Tests;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class LiveControlPanelConnectionTests
{
    [Fact]
    public async Task AnnouncementPressesAreCountedInEveryStatusLine()
    {
        await using var session = new LiveControlSession();
        Assert.Equal(0, session.ReadState().AnnouncementRequests);
        session.RequestAnnouncements();
        session.RequestAnnouncements();
        var line = JsonSerializer.Serialize(session.ReadState(), LiveJson.Options);
        Assert.Equal(2, JsonSerializer.Deserialize<ControlPanelOutput>(line, LiveJson.Options)!.AnnouncementRequests);
        // A status line from an older panel has no count: nothing is requested.
        Assert.Equal(0, JsonSerializer.Deserialize<ControlPanelOutput>("""{"requestId":"00000000-0000-0000-0000-000000000000","channels":[]}""", LiveJson.Options)!.AnnouncementRequests);
    }

    [Fact]
    public async Task PreDrawEntryToggleSerializesRapidChangesAndRestoresAfterFailedWithdrawal()
    {
        var name = "OpenSkiTime-panel-test-" + Guid.NewGuid().ToString("N");
        await using var parent = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var session = new LiveControlSession();
        await using var connection = new PanelConnection(name, session);
        var connectionTask = connection.RunAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await parent.WaitForConnectionAsync(timeout.Token);
        using var reader = new StreamReader(parent, leaveOpen: true);
        var writer = new StreamWriter(parent, leaveOpen: true) { AutoFlush = true };

        var competition = Guid.NewGuid();
        var preDraw = new LivePreDraw(1, new("Synthetic SL", "Test slope", "SL", new(2026, 10, 3), true, "1234", "L", "", 0),
            [], DateTimeOffset.UnixEpoch);
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competition, PreDraw: preDraw));
        var panel = new PanelViewModel(session, connection);
        panel.Update();

        Assert.True(panel.PreDrawActive);
        Assert.False(panel.EntriesPublished);
        Assert.True(panel.Channels[0].CanPublish);
        Assert.True(panel.Channels[1].CanPublish);
        Assert.False(panel.Channels[2].CanPublish);

        panel.EntriesPublished = true;
        var publish = await ReadPreparationAsync(true);
        panel.EntriesPublished = false;
        Assert.True(panel.Busy);
        await panel.ControlCommand.ExecuteAsync(panel.Channels[0].Refresh);
        await ReplyAsync(publish, 2, true);

        var withdrawal = await ReadPreparationAsync(false);
        Assert.Equal(2, session.PreDraw!.Version);
        await ReplyAsync(withdrawal, 3, false);
        await ProcessFixture.Until(() => !panel.Busy);
        Assert.False(panel.EntriesPublished);
        Assert.False(session.PreDraw!.EntriesPublished);
        Assert.Empty(session.PreDraw.Entries);

        panel.EntriesPublished = true;
        await ReplyAsync(await ReadPreparationAsync(true), 4, true);
        await ProcessFixture.Until(() => !panel.Busy);
        Assert.Single(session.PreDraw!.Entries);

        panel.EntriesPublished = false;
        var failed = await ReadPreparationAsync(false);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlPanelInput(failed, ControlPanelAction.State,
            PreparationError: "Synthetic preparation failure."), LiveJson.Options));
        await ProcessFixture.Until(() => !panel.Busy);
        Assert.True(panel.EntriesPublished);
        Assert.True(session.PreDraw!.EntriesPublished);
        Assert.Equal(4, session.PreDraw.Version);
        Assert.Contains("Could not update entry visibility", panel.Error, StringComparison.Ordinal);

        await writer.DisposeAsync();
        parent.Dispose();
        await connectionTask.WaitAsync(timeout.Token);

        async Task<Guid> ReadPreparationAsync(bool published)
        {
            ControlPanelOutput output;
            do
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                output = JsonSerializer.Deserialize<ControlPanelOutput>(line!, LiveJson.Options)!;
            }
            while (output.SnapshotRequestId is null);
            Assert.Equal(published, output.RequestedSettings!.EntriesPublished);
            return output.SnapshotRequestId.Value;
        }

        Task ReplyAsync(Guid request, long version, bool published)
        {
            var reply = new ControlPanelInput(request, ControlPanelAction.State, competition,
                PreDraw: preDraw with
                {
                    Version = version,
                    EntriesPublished = published,
                    Entries = published ? [new("entry-1", "TEST", "Synthetic", "FIN", "", "")] : []
                });
            return writer.WriteLineAsync(JsonSerializer.Serialize(reply, LiveJson.Options));
        }
    }

    [Fact]
    public async Task PanelCodexFollowsTheCompetitionAndATypedTestCodexReachesOnlyTheFisWire()
    {
        // A FIS TCP endpoint that records the codex of every message and acknowledges it.
        using var stop = new CancellationTokenSource();
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var codexes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                    var stream = tcp.GetStream();
                    using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                    var buffer = new char[4096]; var pending = "";
                    while (await reader.ReadAsync(buffer, stop.Token) is var count and > 0)
                    {
                        pending += new string(buffer, 0, count);
                        for (var end = pending.IndexOf("</livetiming>", StringComparison.Ordinal); end >= 0; end = pending.IndexOf("</livetiming>", StringComparison.Ordinal))
                        {
                            end += "</livetiming>".Length;
                            var root = System.Xml.Linq.XDocument.Parse(pending[..end]).Root!;
                            pending = pending[end..];
                            codexes.Enqueue((string)root.Attribute("codex")!);
                            var reply = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><livetiming sequence=\"{(string)root.Attribute("sequence")!}\"></livetiming>";
                            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply), stop.Token);
                        }
                    }
                }
            }
            catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        });
        try
        {
            await using var session = new LiveControlSession();
            var competitionId = Guid.NewGuid();
            var time = DateTimeOffset.UnixEpoch;
            LiveSnapshot Race(long version, string codex) => new(version, new("Synthetic SL", "Test slope", "SL", new(2026, 10, 3), true, codex, "L", "FIS", 0),
                [new(1, "TEST", "Synthetic", "FIN", "Test club", "990001")], 1, [new(1, time, [1], [new(1, LiveStatus.Ready, null, null, null, time)])], time);
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, Race(1, "1234")));
            var vm = new PanelViewModel(session);
            vm.Initialize(new("http://localhost:5078", "http://localhost:5079", "https://livedata.fis-ski.com/al/", "127.0.0.1", port,
                "synthetic-test-secret", true, "Europe/Helsinki"));
            vm.Update();
            Assert.Equal("1234", vm.FisCodex);
            Assert.Equal("", vm.FisCodexNote);
            // A corrected competition codex is followed while the operator has not typed another one.
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, Race(2, "1235")));
            vm.Update();
            Assert.Equal("1235", vm.FisCodex);

            vm.FisCodex = "12x";
            await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
            Assert.Equal("Enter the FIS codex as a positive whole number.", vm.Error);
            Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[2].Health.State);

            vm.FisCodex = "9999";
            Assert.Equal("Test codex: publishes to 9999, not to the competition's codex 1235.", vm.FisCodexNote);
            // The typed codex stays while the same competition changes.
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, Race(3, "1236")));
            vm.Update();
            Assert.Equal("9999", vm.FisCodex);
            Assert.Contains("1236", vm.FisCodexNote, StringComparison.Ordinal);
            await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
            Assert.Equal("", vm.Error);
            await ProcessFixture.Until(() => !codexes.IsEmpty && session.ReadState().Channels[2].Health.LastSuccessfulPublish is not null);
            Assert.All(codexes, codex => Assert.Equal("9999", codex));

            // Another competition starts from its own codex: a test codex never carries over to the next race.
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, Guid.NewGuid(), Race(4, "4321")));
            vm.Update();
            Assert.Equal("4321", vm.FisCodex);
            Assert.Equal("", vm.FisCodexNote);
        }
        finally
        {
            stop.Cancel(); listener.Stop();
            await server;
        }
    }

    [Fact]
    public async Task PanelStartObtainsFreshSnapshotAndSettingsBeforePublishingAndDisconnectStopsWorkers()
    {
        var name = "OpenSkiTime-panel-test-" + Guid.NewGuid().ToString("N");
        await using var parent = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var session = new LiveControlSession();
        await using var connection = new PanelConnection(name, session);
        var connectionTask = connection.RunAsync();
        await parent.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(parent, leaveOpen: true);
        var writer = new StreamWriter(parent, leaveOpen: true) { AutoFlush = true };
        var competitionId = Guid.NewGuid();
        var time = DateTimeOffset.UnixEpoch;
        var initial = new LiveSnapshot(1, new("Synthetic SL", "Test slope", "SL", new(2026, 10, 3), false, "", "L", "", 0),
            [new(1, "TEST", "Synthetic", "FIN", "Test club", "")], 1,
            [new(1, time, [1], [new(1, LiveStatus.Ready, null, null, null, time)])], time);
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, initial));
        var fresh = initial with { Version = 2, Runs = [new(1, time, [1], [new(1, LiveStatus.Finished, 1234, 1, 0, time)])] };
        var settings = new LiveConnectionSettings($"http://localhost:{ProcessFixture.Port()}", "http://localhost:5079", "https://livedata.fis-ski.com/al/", "live.fis-ski.com", 1550, "", false, "Europe/Helsinki");
        var vm = new PanelViewModel(session, connection); vm.Initialize(settings);
        var prepareReply = Task.Run(async () =>
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var output = JsonSerializer.Deserialize<ControlPanelOutput>(line!, LiveJson.Options)!;
                if (output.SnapshotRequestId is not { } id) { continue; }
                Assert.Equal(settings, output.RequestedSettings);
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlPanelInput(id, ControlPanelAction.State, competitionId, fresh), LiveJson.Options));
                return;
            }
        });
        await vm.ControlCommand.ExecuteAsync(vm.Channels[0].Start);
        await prepareReply;
        Assert.Equal("", vm.Error);
        Assert.Equal(2, session.Snapshot!.Version);
        await ProcessFixture.Until(() => session.ReadState().Channels[0].Health.State == PublisherState.Running);
        var local = session.ReadState().Channels[0];
        using var worker = System.Diagnostics.Process.GetProcessById(local.ProcessId!.Value);
        using var http = new HttpClient();
        var url = new Uri(local.Health.PublicUrl!);
        var state = await http.GetFromJsonAsync<LiveSnapshot>(settings.LocalEndpoint + "/api/sessions/" + url.Segments[^1] + "/state", LiveJson.Options);
        Assert.Equal(1234, state!.Runs[0].Results[0].Hundredths);
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, initial));
        Assert.Equal(2, session.Snapshot.Version);
        await writer.DisposeAsync(); parent.Dispose();
        await connectionTask.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RadioStartsOnlyForAnEnabledRunningChannelWithSavedKeysAndStopsWhenDisabled()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-radio-panel-" + Guid.NewGuid().ToString("N"));
        var keys = new Dictionary<string, string>();
        try
        {
            await using var session = new LiveControlSession(new OpenSkiTime.LiveTiming.Client.RadioSettingsStore(Path.Combine(folder, "live-radio.json")))
            { CredentialStore = target => new MemoryCredential(keys, target) };
            var competitionId = Guid.NewGuid();
            var time = DateTimeOffset.UnixEpoch;
            var snapshot = new LiveSnapshot(1, new("Synthetic SL", "Test slope", "SL", new(2026, 10, 3), false, "", "L", "", 0),
                [new(1, "TEST", "Synthetic", "FIN", "Test club", "")], 1, [new(1, time, [1], [new(1, LiveStatus.Ready, null, null, null, time)])], time);
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, snapshot));
            Assert.False(session.RadioConfiguration!.LocalEnabled || session.RadioConfiguration.CloudEnabled);
            var settings = new LiveConnectionSettings($"http://localhost:{ProcessFixture.Port()}", "http://localhost:5079", "https://livedata.fis-ski.com/al/", "live.fis-ski.com", 1550, "", false, "Europe/Helsinki");
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Start, competitionId, snapshot, PublisherKind.Local, settings));
            await ProcessFixture.Until(() => session.ReadState().Channels[0].Health.State == PublisherState.Running && session.ReadState().Channels[0].Health.PublicUrl is not null);
            await session.SyncRadioAsync();
            Assert.Equal(RadioState.Stopped, session.ReadState().Radio!.State); // Off by default.

            Assert.Contains("competition changed", await session.SaveRadioAsync(Guid.NewGuid(), new RadioConfiguration { LocalEnabled = true }), StringComparison.Ordinal);
            Assert.False(session.RadioConfiguration!.LocalEnabled);
            Assert.Equal("", await session.SaveRadioAsync(competitionId, new RadioConfiguration { LocalEnabled = true }));
            await session.SyncRadioAsync();
            Assert.Contains("Save the OpenAI key", session.ReadState().Radio!.Error, StringComparison.Ordinal);
            Assert.Null(session.ReadState().Radio!.LastClipAt);

            Assert.Equal("", await session.SaveRadioAsync(competitionId, new RadioConfiguration { LocalEnabled = true, LlmProvider = RadioProviders.Simulation, TtsProvider = RadioProviders.Simulation }));
            await session.SyncRadioAsync();
            await ProcessFixture.Until(() => session.ReadState().Radio!.State == RadioState.Running);
            Assert.Null(session.ReadState().Radio!.Error);
            // A second OpenSkiTime window cannot run the same competition's radio (and budget) at the same time.
            Assert.Null(new OpenSkiTime.LiveTiming.Client.RadioSettingsStore(Path.Combine(folder, "live-radio.json")).TryOwn(competitionId));
            // Cloud-only radio: the running Local channel no longer qualifies and the radio stops.
            Assert.Equal("", await session.SaveRadioAsync(competitionId, new RadioConfiguration { CloudEnabled = true, LlmProvider = RadioProviders.Simulation, TtsProvider = RadioProviders.Simulation }));
            await session.SyncRadioAsync();
            await ProcessFixture.Until(() => session.ReadState().Radio!.State == RadioState.Stopped);
            Assert.Equal(PublisherState.Running, session.ReadState().Channels[0].Health.State);
            Assert.True(new OpenSkiTime.LiveTiming.Client.RadioSettingsStore(Path.Combine(folder, "live-radio.json")).Read(competitionId).Configuration.CloudEnabled);
            // Disabling while a start is still connecting: the start completes first and is then stopped, never left generating.
            var simulation = new RadioConfiguration { LocalEnabled = true, LlmProvider = RadioProviders.Simulation, TtsProvider = RadioProviders.Simulation };
            Assert.Equal("", await session.SaveRadioAsync(competitionId, simulation));
            await session.SyncRadioAsync();
            Assert.Equal("", await session.SaveRadioAsync(competitionId, simulation with { LocalEnabled = false }));
            // The panel's status loop syncs about every second; the test does the same while it waits.
            async Task SyncUntil(Func<bool> condition)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true) { await session.SyncRadioAsync(); if (condition()) { return; } await Task.Delay(100, timeout.Token); }
            }
            async Task SyncFor(TimeSpan duration) { var until = DateTime.UtcNow + duration; while (DateTime.UtcNow < until) { await session.SyncRadioAsync(); await Task.Delay(100); } }
            await SyncUntil(() => !session.RadioStartPending);
            // The worker receives the start and then the stop; afterwards the radio is stopped and stays stopped.
            await SyncFor(TimeSpan.FromSeconds(3));
            await SyncUntil(() => session.ReadState().Radio!.State == RadioState.Stopped);
            await SyncFor(TimeSpan.FromSeconds(1.5));
            Assert.Equal(RadioState.Stopped, session.ReadState().Radio!.State);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }
    private sealed class MemoryCredential(Dictionary<string, string> keys, string target) : OpenSkiTime.LiveTiming.Client.ICredentialStore
    {
        public bool Exists() => keys.ContainsKey(target);
        public string? Read() => keys.GetValueOrDefault(target);
        public void Save(string key) => keys[target] = key;
        public void Remove() => keys.Remove(target);
    }
}
