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
    // These tests set the session directly. The pipe server can accept the connection before
    // the panel has created its writer. Its first status proves it can send a snapshot request.
    private static async Task WaitForInitialStatusAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(line);
        var status = JsonSerializer.Deserialize<ControlPanelOutput>(line, LiveJson.Options);
        Assert.NotNull(status);
        Assert.Null(status.SnapshotRequestId);
    }

    [Fact]
    public async Task ReviewedStartChecksTheActualFormAndAnOldStartCannotUndoADetach()
    {
        await using var fis = new FakeFisServer();
        await using var session = new LiveControlSession();
        var race = Guid.NewGuid();
        var settings = FisSettings(fis.Port);
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, race, FisRace(1, "1234"),
            SeriesId: Guid.NewGuid()));
        var vm = new PanelViewModel(session);
        vm.Initialize(settings);
        vm.Update();
        var first = session.ReadState().Review!;
        Assert.Equal("1234", first.Fis.Codex);
        Task<ControlPanelOutput> Start(LiveReview expected) => session.ApplyAsync(new(Guid.NewGuid(),
            ControlPanelAction.Reviewed, race, Instruction: new(expected, LiveAction.Start, PublisherKind.FisHttps)));
        vm.FisCodex = "9999";
        Assert.True((await Start(first)).ReviewChanged);
        var reviewed = session.ReadState().Review!;
        Assert.DoesNotContain(settings.FisPassword, JsonSerializer.Serialize(reviewed, LiveJson.Options), StringComparison.Ordinal);
        Assert.Equal("9999", reviewed.Fis.Codex);
        vm.FisTcpHost = "localhost";
        Assert.True((await Start(reviewed)).ReviewChanged);
        vm.FisTcpHost = settings.FisTcpHost;
        Assert.True((await Start(reviewed with { Series = Guid.NewGuid() })).ReviewChanged);
        Assert.Null(session.ReadState().Channels[2].ProcessId);
        Assert.Empty(fis.Codexes);
        var started = await Start(reviewed);
        Assert.Empty(started.Error);
        Assert.Equal("9999", started.Review!.Fis.ActiveCodex);
        await ProcessFixture.Until(() => !fis.Codexes.IsEmpty && session.ReadState().Channels[2].Health.LastSuccessfulPublish is not null);
        // A live.open prepared while the channels were still stopped arrives just after Start.
        var switchRace = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, Guid.NewGuid(), FisRace(2, "4321")));
        Assert.True(switchRace.ReviewChanged);
        Assert.Equal(race, session.CompetitionId);
        Assert.True(switchRace.Review!.Fis.Publishing);
        Assert.Equal(started.Channels[2].ProcessId, switchRace.Channels[2].ProcessId);
        var staleStart = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, race, FisRace(2, "4321"),
            Instruction: new(switchRace.Review, LiveAction.Start, PublisherKind.FisHttps)));
        Assert.True(staleStart.ReviewChanged);
        Assert.Equal("1234", session.Snapshot!.Competition.Codex);
        var detached = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, race,
            Instruction: new(session.ReadState().Review!, LiveAction.DetachFis), DetachThrough: 2));
        Assert.Null(detached.Review!.Fis.Codex);
        Assert.False(detached.Review.Fis.Publishing);
        Assert.True((await Start(reviewed)).ReviewChanged);
        var stale = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Start, race, FisRace(2, "1234"),
            PublisherKind.FisHttps, settings));
        Assert.NotEmpty(stale.Error);
        Assert.Null(stale.Channels[2].ProcessId);
        Assert.All(fis.Codexes, codex => Assert.Equal("9999", codex));
        vm.FisCodex = "";
        var reopened = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, race, FisRace(3, "4321")));
        Assert.Equal("4321", reopened.Review!.Fis.Codex);
        var again = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, race,
            Instruction: new(reopened.Review, LiveAction.DetachFis), DetachThrough: 3));
        Assert.Null(again.Review!.Fis.Codex);
        var updated = FisRace(4, "5678");
        var offered = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, race, updated));
        Assert.Null(offered.Review!.Fis.Codex);
        var bare = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate));
        Assert.Null(bare.Review!.Fis.Codex);
        var old = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, race, FisRace(3, "4321")));
        Assert.True(old.ReviewChanged);
        Assert.Null(old.Review!.Fis.Codex);
        var activated = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, race, updated));
        Assert.False(activated.ReviewChanged);
        Assert.Equal("5678", activated.Review!.Fis.Codex);
        Assert.False(activated.Review.Fis.Publishing);
        Assert.Null(activated.Channels[2].ProcessId);
    }

    [Fact]
    public async Task StaleEntryAndRadioRequestsCannotChangeThePublicationOrReplaceAnotherWindowsEdits()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new LiveTiming.Client.RadioSettingsStore(Path.Combine(folder.FullName, "radio.json"));
            await using var session = new LiveControlSession(store);
            var race = Guid.NewGuid();
            var before = new LivePreDraw(1, FisRace(1, "1234").Competition, [], DateTimeOffset.UnixEpoch);
            var state = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, race, Settings: FisSettings(12345),
                PreDraw: before, SeriesId: Guid.NewGuid()));
            var expected = state.Review!;
            var published = before with { Version = 2, EntriesPublished = true };
            foreach (var target in new[] { race, Guid.NewGuid() })
            {
                var open = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, target, PreDraw: published));
                Assert.True(open.ReviewChanged);
                Assert.Same(before, session.PreDraw);
            }
            var request = new ControlPanelInput(Guid.NewGuid(), ControlPanelAction.Reviewed, race, PreDraw: published,
                Instruction: new(expected, LiveAction.Entries, Entries: true));
            var vm = new PanelViewModel(session);
            vm.Initialize(FisSettings(12345));
            vm.Update();
            vm.LocalEndpoint = "http://localhost:5046";
            Assert.True((await session.ApplyAsync(request)).ReviewChanged);
            Assert.Same(before, session.PreDraw);
            vm.LocalEndpoint = FisSettings(12345).LocalEndpoint;
            var shown = await session.ApplyAsync(request);
            Assert.True(shown.Review!.Entries);
            var radio = new ControlPanelInput(Guid.NewGuid(), ControlPanelAction.Reviewed, race,
                Instruction: new(shown.Review, LiveAction.Radio, Radio: expected.Radio with { BudgetUsd = 2m }));
            vm.RadioBudget = 10m;
            Assert.True((await session.ApplyAsync(radio)).ReviewChanged);
            Assert.False(File.Exists(store.Path));
            var other = new PanelViewModel(session);
            other.Initialize(FisSettings(12345));
            other.Update();
            store.Save(race, expected.Radio with { BudgetUsd = 12m });
            Assert.NotEmpty((await session.ApplyAsync(radio)).Error);
            Assert.Equal(12m, store.Read(race).Configuration.BudgetUsd);
        }
        finally { folder.Delete(true); }
    }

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
        await WaitForInitialStatusAsync(reader);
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
        await using var fis = new FakeFisServer();
        await using var session = new LiveControlSession();
        var competitionId = Guid.NewGuid();
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, FisRace(1, "1234")));
        var vm = new PanelViewModel(session);
        vm.Initialize(FisSettings(fis.Port));
        vm.Update();
        Assert.Equal("1234", vm.FisCodex);
        Assert.Equal("", vm.FisCodexNote);
        // A corrected competition codex is followed while the operator has not typed another one.
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, FisRace(2, "1235")));
        vm.Update();
        Assert.Equal("1235", vm.FisCodex);

        vm.FisCodex = "12x";
        await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
        Assert.Equal("Enter the FIS codex as a positive whole number.", vm.Error);
        Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[2].Health.State);

        vm.FisCodex = "9999";
        Assert.Equal("Test codex: publishes to 9999, not to the competition's codex 1235.", vm.FisCodexNote);
        // The typed codex stays while the same competition changes.
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, competitionId, FisRace(3, "1236")));
        vm.Update();
        Assert.Equal("9999", vm.FisCodex);
        Assert.Contains("1236", vm.FisCodexNote, StringComparison.Ordinal);
        await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
        Assert.Equal("", vm.Error);
        await ProcessFixture.Until(() => !fis.Codexes.IsEmpty && session.ReadState().Channels[2].Health.LastSuccessfulPublish is not null);
        Assert.All(fis.Codexes, codex => Assert.Equal("9999", codex));

        // Another competition starts from its own codex: a test codex never carries over to the next race.
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, Guid.NewGuid(), FisRace(4, "4321")));
        vm.Update();
        Assert.Equal("4321", vm.FisCodex);
        Assert.Equal("", vm.FisCodexNote);
    }

    [Fact]
    public async Task PanelStartPublishesToTheFreshCodexAndRefusesATestCodexForAnotherRace()
    {
        // Start asks OpenSkiTime for a fresh snapshot, which may carry a corrected codex or another race than the panel shows.
        await using var fis = new FakeFisServer();
        var name = "OpenSkiTime-panel-test-" + Guid.NewGuid().ToString("N");
        await using var parent = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var session = new LiveControlSession();
        await using var connection = new PanelConnection(name, session);
        var connectionTask = connection.RunAsync();
        await parent.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(parent, leaveOpen: true);
        await WaitForInitialStatusAsync(reader);
        var writer = new StreamWriter(parent, leaveOpen: true) { AutoFlush = true };
        async Task<LiveConnectionSettings> ReplyAsync(Guid competition, LiveSnapshot fresh)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var output = JsonSerializer.Deserialize<ControlPanelOutput>(line!, LiveJson.Options)!;
                if (output.SnapshotRequestId is not { } id) { continue; }
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ControlPanelInput(id, ControlPanelAction.State, competition, fresh), LiveJson.Options));
                return output.RequestedSettings!;
            }
        }
        var first = Guid.NewGuid();
        await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, first, FisRace(1, "1234")));
        var vm = new PanelViewModel(session, connection);
        vm.Initialize(FisSettings(fis.Port));
        vm.Update();
        Assert.Equal("1234", vm.FisCodex);

        // The competition's codex was corrected after the panel last showed it: Start publishes to the corrected codex.
        var reply = ReplyAsync(first, FisRace(2, "1235"));
        await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
        var requested = await reply;
        Assert.Equal("", requested.FisCodex);
        Assert.Null(requested.FisCodexCompetitionId);
        Assert.Equal("", vm.Error);
        await ProcessFixture.Until(() => !fis.Codexes.IsEmpty && session.ReadState().Channels[2].Health.LastSuccessfulPublish is not null);
        Assert.All(fis.Codexes, codex => Assert.Equal("1235", codex));
        Assert.Equal("1235", vm.FisCodex);

        // A test codex typed for this race is refused when OpenSkiTime has switched to another race meanwhile.
        vm.FisCodex = "9999";
        reply = ReplyAsync(Guid.NewGuid(), FisRace(3, "5678"));
        await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
        requested = await reply;
        Assert.Equal("9999", requested.FisCodex);
        Assert.Equal(first, requested.FisCodexCompetitionId);
        Assert.Equal("The live competition changed. Check the FIS codex and press Start again.", vm.Error);
        var channel = session.ReadState().Channels[2];
        Assert.Equal(PublisherState.Stopped, channel.Health.State);
        Assert.Null(channel.ProcessId);
        Assert.DoesNotContain("9999", fis.Codexes);
        Assert.Equal("5678", vm.FisCodex);
        Assert.Equal("", vm.FisCodexNote);

        // Also when the next race's own codex is the one typed: it was typed as a test codex for the previous race.
        vm.FisCodex = "4321";
        reply = ReplyAsync(Guid.NewGuid(), FisRace(4, "4321"));
        await vm.ControlCommand.ExecuteAsync(vm.Channels[2].Start);
        await reply;
        Assert.Equal("The live competition changed. Check the FIS codex and press Start again.", vm.Error);
        Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[2].Health.State);
        Assert.DoesNotContain("4321", fis.Codexes);

        await writer.DisposeAsync(); parent.Dispose();
        await connectionTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static LiveSnapshot FisRace(long version, string codex) => new(version,
        new("Synthetic SL", "Test slope", "SL", new(2026, 10, 3), true, codex, "L", "FIS", 0),
        [new(1, "TEST", "Synthetic", "FIN", "Test club", "990001")], 1,
        [new(1, DateTimeOffset.UnixEpoch, [1], [new(1, LiveStatus.Ready, null, null, null, DateTimeOffset.UnixEpoch)])], DateTimeOffset.UnixEpoch);

    private static LiveConnectionSettings FisSettings(int port) => new("http://localhost:5078", "http://localhost:5079",
        "https://livedata.fis-ski.com/al/", "127.0.0.1", port, "synthetic-test-secret", true, "Europe/Helsinki");

    // A FIS TCP endpoint that records the codex of every message and acknowledges it.
    private sealed class FakeFisServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        private readonly Task _server;
        public System.Collections.Concurrent.ConcurrentQueue<string> Codexes { get; } = new();
        public int Port { get; }
        public FakeFisServer()
        {
            _listener.Start();
            Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            _server = Task.Run(ServeAsync);
        }
        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    try { await ServeConnectionAsync(tcp.GetStream()); }
                    // The channel may reset its connection when it stops or moves to another race; the next one is accepted.
                    catch (IOException) when (!_stop.IsCancellationRequested) { }
                }
            }
            catch (Exception ex) when (_stop.IsCancellationRequested && ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
        private async Task ServeConnectionAsync(System.Net.Sockets.NetworkStream stream)
        {
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            var buffer = new char[4096]; var pending = "";
            while (await reader.ReadAsync(buffer, _stop.Token) is var count and > 0)
            {
                pending += new string(buffer, 0, count);
                for (var end = pending.IndexOf("</livetiming>", StringComparison.Ordinal); end >= 0; end = pending.IndexOf("</livetiming>", StringComparison.Ordinal))
                {
                    end += "</livetiming>".Length;
                    var root = System.Xml.Linq.XDocument.Parse(pending[..end]).Root!;
                    pending = pending[end..];
                    Codexes.Enqueue((string)root.Attribute("codex")!);
                    var reply = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><livetiming sequence=\"{(string)root.Attribute("sequence")!}\"></livetiming>";
                    await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply), _stop.Token);
                }
            }
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel(); _listener.Stop();
            await _server;
            _stop.Dispose();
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
        await WaitForInitialStatusAsync(reader);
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
    public async Task ARaceSwitchKeepsRunningChannelsPublishingTheNewRaceAndOnlyResetStopsThem()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-race-switch-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var session = new LiveControlSession(new OpenSkiTime.LiveTiming.Client.RadioSettingsStore(Path.Combine(folder, "live-radio.json")));
            var time = DateTimeOffset.UnixEpoch;
            LiveSnapshot Race(long version, string name) => new(version, new(name, "Test slope", "SL", new(2026, 10, 3), false, "", "L", "", 0),
                [new(1, "TEST", "Synthetic", "FIN", "Test club", "")], 1, [new(1, time, [1], [new(1, LiveStatus.Ready, null, null, null, time)])], time);
            var first = Guid.NewGuid(); var second = Guid.NewGuid();
            var settings = new LiveConnectionSettings($"http://localhost:{ProcessFixture.Port()}", "http://localhost:5079", "https://livedata.fis-ski.com/al/", "live.fis-ski.com", 1550, "", false, "Europe/Helsinki");
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, first, Race(1, "Synthetic Women SL")));
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Start, first, Race(1, "Synthetic Women SL"), PublisherKind.Local, settings));
            await ProcessFixture.Until(() => session.ReadState().Channels[0].Health is { State: PublisherState.Running, PublicUrl: not null });

            // Timing switched to another race: the Local channel is not left stopped but publishes the new race.
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, second, Race(2, "Synthetic Men SL")));
            Assert.Equal(second, session.CompetitionId);
            Assert.NotEqual(PublisherState.Stopped, session.ReadState().Channels[0].Health.State);
            await ProcessFixture.Until(() => session.ReadState().Channels[0].Health is { State: PublisherState.Running, PublicUrl: not null });
            var url = new Uri(session.ReadState().Channels[0].Health.PublicUrl!);
            using var http = new HttpClient();
            LiveSnapshot? state = null;
            await ProcessFixture.Until(() =>
            {
                state = http.GetFromJsonAsync<LiveSnapshot>(settings.LocalEndpoint + "/api/sessions/" + url.Segments[^1] + "/state", LiveJson.Options).GetAwaiter().GetResult();
                return state?.Competition.Name == "Synthetic Men SL";
            });
            Assert.Equal("", session.ReadState().Error);

            // A channel the operator stopped stays stopped through a race switch, also one that follows Stop at once, before
            // the worker has reported Stopped. Closing the series (Reset) stops all.
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Stop, second, Channel: PublisherKind.Local));
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.State, first, Race(3, "Synthetic Women SL")));
            Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[0].Health.State);
            await Task.Delay(500);
            Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[0].Health.State);
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Start, first, Race(3, "Synthetic Women SL"), PublisherKind.Local, settings));
            await ProcessFixture.Until(() => session.ReadState().Channels[0].Health.State == PublisherState.Running);
            await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Reset));
            Assert.Equal(PublisherState.Stopped, session.ReadState().Channels[0].Health.State);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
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
