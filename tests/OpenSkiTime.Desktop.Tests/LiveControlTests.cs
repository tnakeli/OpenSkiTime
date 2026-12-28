using System.Net.Http.Json;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Client;
using OpenSkiTime.LiveTiming.ControlPanel;
using OpenSkiTime.LiveTiming.Tests;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ReopeningPreDrawLiveRequiresFreshPermissionToShowNames()
    {
        var folder = Directory.CreateTempSubdirectory("openskitime-live-reopen-");
        var file = Path.Combine(folder.FullName, "race.ost");
        var local = Path.Combine(folder.FullName, "local");
        var preferences = new UiPreferencesStore(local);
        preferences.SaveAiControl(true, true);
        var panels = new List<(PanelConnection Connection, Task Run)>();
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 12, 1);
            var series = await workspace.CreateAsync(file, new("Synthetic series", "Slope", "Test club", date, date, "FIN", "2026/27"),
                [new("Synthetic SL", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0)]);
            var competition = Assert.Single(series.Competitions).Id;
            await workspace.SaveDeskRowAsync(null, new("TEST", "Synthetic", 2000, null, "FIN", "Test Club", Gender.Female),
                competition, true, null, series.Revision);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                recentSeriesStore: new RecentSeriesStore(folder.FullName), uiPreferencesStore: preferences);
            LiveControlSession? session = null;
            vm.Live.LaunchLivePanel = name =>
            {
                session = new(new RadioSettingsStore(Path.Combine(local, "radio.json")));
                var connection = new PanelConnection(name, session);
                panels.Add((connection, Task.Run(connection.RunAsync)));
            };
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await using var client = new RaceClient(local, "mcp");
            await client.InitializeAsync();
            async Task<string?> Basis() => (await client.CallAsync("live.status", new { })).Basis;
            async Task Open() => await client.CallAsync("live.open", new { request_id = Guid.NewGuid(), basis = await Basis(), competition });
            await Open();
            var entries = new { request_id = Guid.NewGuid(), basis = await Basis(), competition };
            await client.CallAsync("live.entries", entries, expectApproval: true);
            vm.Control.RefreshApproval();
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { entries.request_id, seconds = 10 });
            Assert.Single(session!.PreDraw!.Entries);
            await Open();
            Assert.Single(session.PreDraw.Entries);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            // A timer tick can already be closing the previous panel. Live rejects commands
            // until its pipe has shut down, even after the panel reference is cleared.
            vm.Live.PollLiveTiming();
            await ProcessFixture.Until(() => !vm.Live.LiveControlBusy);
            Assert.Null(vm.Live.LivePanel);
            await panels[0].Run.WaitAsync(TimeSpan.FromSeconds(12));
            await Open();
            Assert.Equal(2, panels.Count);
            Assert.False(session.PreDraw!.EntriesPublished);
            Assert.Empty(session.PreDraw.Entries);
            await vm.Window.PrepareWindowCloseAsync();
        }
        finally
        {
            foreach (var panel in panels)
            {
                await panel.Connection.DisposeAsync();
                await panel.Run.WaitAsync(TimeSpan.FromSeconds(12));
            }
            folder.Delete(true);
        }
    }

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task LiveClientsPublishOnlyToTheReviewedLocalWorker(string channel)
    {
        var f = await BuildExtraImpulseFixtureAsync();
        var local = Path.Combine(f.Folder, "local");
        var preferences = new UiPreferencesStore(local);
        preferences.SaveAiControl(true, true);
        using var handler = new FisHandler(_ => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var vm = NewExtraImpulseViewModel(f, http, preferences: preferences);
        await using var session = new LiveControlSession(new RadioSettingsStore(Path.Combine(local, "radio.json")));
        PanelConnection? connection = null;
        Task? running = null;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        vm.Live.LaunchLivePanel = name =>
        {
            var form = new PanelViewModel(session);
            form.Initialize(new(vm.Live.LiveLocalEndpoint, vm.Live.LiveCloudEndpoint, vm.Live.LiveFisHttpsEndpoint,
                vm.Live.LiveFisTcpHost, vm.Live.LiveFisTcpPort, "", false, "Asia/Tokyo"));
            connection = new(name, session);
            connection.Received += input =>
            {
                if (input.Instruction?.Action != LiveAction.Stop) { return; }
                stopped.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            running = Task.Run(connection.RunAsync);
        };
        try
        {
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            vm.Live.LiveLocalEndpoint = $"http://localhost:{ProcessFixture.Port()}";
            vm.Live.LiveTimeZone = "UTC";
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            var competition = f.CompetitionId;
            async Task<string?> Basis() => (await client.CallAsync("live.status", new { })).Basis;
            await client.CallAsync("live.open", new { request_id = Guid.NewGuid(), basis = await Basis(), competition });
            // A destination edit stops FIS. Reopening the run from the desktop restores the
            // reviewed destination for clients, but must never start the official feed.
            var detached = await session.ApplyAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, competition,
                Instruction: new(session.ReadState().Review!, LiveAction.DetachFis), DetachThrough: session.Snapshot!.Version));
            Assert.Null(detached.Review!.Fis.Codex);
            await vm.Live.OpenLiveTimingCommand.ExecuteAsync(null);
            var reopenedRun = await client.CallAsync("live.status", new { });
            Assert.Equal("9991", reopenedRun.Result!.Value.GetProperty("fisCodex").GetString());
            Assert.False(session.ReadState().Review!.Fis.Publishing);
            Assert.Null(session.ReadState().Channels[2].ProcessId);
            var start = new { request_id = Guid.NewGuid(), basis = await Basis(), competition, channel = "Local" };
            await client.CallAsync("live.start", start, expectApproval: true);
            vm.Control.RefreshApproval();
            Assert.Contains(vm.Live.LiveLocalEndpoint, vm.Control.Approval!.Preview, StringComparison.Ordinal);
            Assert.Contains("Asia/Tokyo", vm.Control.Approval.Preview, StringComparison.Ordinal);
            Assert.Null(session.ReadState().Channels[0].ProcessId);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { start.request_id, seconds = 10 });
            Assert.Equal("Asia/Tokyo", vm.Live.LiveTimeZone);
            Assert.Equal(TimeSpan.FromHours(9), Assert.Single(Assert.Single(session.Snapshot!.Runs).Results).StartedAt!.Value.Offset);
            await ProcessFixture.Until(() => vm.Live.CanManageAnnouncements && session.ReadState().Channels[0].Health is
                { State: PublisherState.Running, PublicUrl: not null });
            var before = await client.CallAsync("announcements.list", new { competition });
            var post = new { request_id = Guid.NewGuid(), basis = before.Basis, competition, text = "Inspection starts at noon" };
            await client.CallAsync("announcements.post", post, expectApproval: true);
            vm.Control.RefreshApproval();
            Assert.Contains(post.text, vm.Control.Approval!.Preview, StringComparison.Ordinal);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { post.request_id, seconds = 10 });
            var url = new Uri(session.ReadState().Channels[0].Health.PublicUrl!);
            using var localHttp = new HttpClient();
            var stateUrl = vm.Live.LiveLocalEndpoint + "/api/sessions/" + url.Segments[^1] + "/state";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while ((await localHttp.GetFromJsonAsync<LiveSnapshot>(stateUrl, LiveJson.Options, timeout.Token))?.Announcements
                is not [{ Text: "Inspection starts at noon" }])
            { await Task.Delay(50, timeout.Token); }
            var stop = client.CallAsync("live.stop", new { request_id = Guid.NewGuid(), basis = await Basis(), competition, channel = "Local" });
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(session.ReadState().Review!.Local.Publishing);
            Assert.All(session.ReadState().Channels.Skip(1), other => Assert.Null(other.ProcessId));
            // Opening the file must wait for the panel reply and leave the successful Stop committed.
            var reopen = vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            Assert.False(reopen.IsCompleted);
            release.Set();
            await stop;
            await reopen;
            var reopened = (await client.CallAsync("live.status", new { })).Result!.Value;
            Assert.False(reopened.GetProperty("ready").GetBoolean());
            Assert.Empty(reopened.GetProperty("channels").EnumerateArray());
            await running!.WaitAsync(TimeSpan.FromSeconds(12));
            Assert.All(session.ReadState().Channels, worker => Assert.Null(worker.ProcessId));
            Assert.Empty(handler.Calls);
        }
        finally
        {
            release.Set();
            await vm.Window.PrepareWindowCloseAsync();
            vm.Dispose();
            if (running is not null) { await running.WaitAsync(TimeSpan.FromSeconds(12)); }
            if (connection is not null) { await connection.DisposeAsync(); }
            await f.Workspace.DisposeAsync();
            Directory.Delete(f.Folder, true);
        }
    }
}
