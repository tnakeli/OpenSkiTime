using System.Net.Http.Json;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Desktop;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Client;
using OpenSkiTime.LiveTiming.ControlPanel;
using OpenSkiTime.LiveTiming.Tests;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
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
        vm.LaunchLivePanel = name =>
        {
            connection = new(name, session);
            running = Task.Run(connection.RunAsync);
        };
        try
        {
            vm.LoadUiPreferences();
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Competitions.Single(), 1));
            vm.LiveLocalEndpoint = $"http://localhost:{ProcessFixture.Port()}";
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            var competition = f.CompetitionId;
            async Task<string?> Basis() => (await client.CallAsync("live.status", new { })).Basis;
            await client.CallAsync("live.open", new { request_id = Guid.NewGuid(), basis = await Basis(), competition });
            var start = new { request_id = Guid.NewGuid(), basis = await Basis(), competition, channel = "Local" };
            await client.CallAsync("live.start", start, expectApproval: true);
            vm.RefreshApproval();
            Assert.Contains(vm.LiveLocalEndpoint, vm.Approval!.Preview, StringComparison.Ordinal);
            Assert.Null(session.ReadState().Channels[0].ProcessId);
            await vm.ApproveRequestCommand.ExecuteAsync(vm.Approval);
            await client.CallAsync("requests.wait", new { start.request_id, seconds = 10 });
            await ProcessFixture.Until(() => vm.CanManageAnnouncements && session.ReadState().Channels[0].Health is
                { State: PublisherState.Running, PublicUrl: not null });
            var before = await client.CallAsync("announcements.list", new { competition });
            var post = new { request_id = Guid.NewGuid(), basis = before.Basis, competition, text = "Inspection starts at noon" };
            await client.CallAsync("announcements.post", post, expectApproval: true);
            vm.RefreshApproval();
            Assert.Contains(post.text, vm.Approval!.Preview, StringComparison.Ordinal);
            await vm.ApproveRequestCommand.ExecuteAsync(vm.Approval);
            await client.CallAsync("requests.wait", new { post.request_id, seconds = 10 });
            var url = new Uri(session.ReadState().Channels[0].Health.PublicUrl!);
            using var localHttp = new HttpClient();
            var stateUrl = vm.LiveLocalEndpoint + "/api/sessions/" + url.Segments[^1] + "/state";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while ((await localHttp.GetFromJsonAsync<LiveSnapshot>(stateUrl, LiveJson.Options, timeout.Token))?.Announcements
                is not [{ Text: "Inspection starts at noon" }])
            { await Task.Delay(50, timeout.Token); }
            await client.CallAsync("live.stop", new { request_id = Guid.NewGuid(), basis = await Basis(), competition, channel = "Local" });
            Assert.False(session.ReadState().Review!.Local.Publishing);
            Assert.All(session.ReadState().Channels.Skip(1), other => Assert.Null(other.ProcessId));
            Assert.Empty(handler.Calls);
        }
        finally
        {
            await vm.PrepareWindowCloseAsync();
            vm.Dispose();
            if (running is not null) { await running.WaitAsync(TimeSpan.FromSeconds(12)); }
            if (connection is not null) { await connection.DisposeAsync(); }
            await f.Workspace.DisposeAsync();
            Directory.Delete(f.Folder, true);
        }
    }
}
