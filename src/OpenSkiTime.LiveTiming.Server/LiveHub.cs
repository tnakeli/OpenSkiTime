using Microsoft.AspNetCore.SignalR;

namespace OpenSkiTime.LiveTiming.Server;

public sealed class LiveHub(LiveFeed feed, SessionStore store, ServerStats stats, TimeProvider time) : Hub
{
    // A viewer resyncs only after a gap; more often than this is ignored, and the viewer asks again after its timeout.
    private static readonly TimeSpan s_resyncInterval = TimeSpan.FromSeconds(2);
    public override Task OnConnectedAsync() { stats.Connected(Context.ConnectionId); return base.OnConnectedAsync(); }
    public override Task OnDisconnectedAsync(Exception? exception) { stats.Disconnected(Context.ConnectionId); return base.OnDisconnectedAsync(exception); }
    /// <summary>Subscription of a page without viewer synchronization (opened before it existed): a full "State" after every change.</summary>
    public Task Watch(string sessionId) => Subscribe(sessionId, version: 0);
    /// <summary>Subscription with viewer synchronization version <paramref name="version"/>: "Sync", "Delta" and "Beacon".</summary>
    public Task WatchSync(string sessionId, int version)
    {
        if (version is not (LiveSync.Version or LiveSync.Version2)) { throw new HubException("Unsupported sync version."); }
        return Subscribe(sessionId, version);
    }
    /// <summary>The complete state (or status) of the watched session for a synchronizing viewer that found a gap.</summary>
    public async Task Resync()
    {
        if (Item("session") is not Guid id || Item("version") is not int version || version == 0) { return; }
        var now = time.GetTimestamp();
        if (Item("resync") is long last && time.GetElapsedTime(last, now) < s_resyncInterval)
        {
            if (version == LiveSync.Version2) { throw new HubException("Resync requested too soon."); }
            return;
        }
        Context.Items["resync"] = now;
        await feed.ResyncAsync(Context.ConnectionId, id, version);
    }
    internal static string DocumentGroup(Guid id) => "documents:" + id;

    public async Task WatchDocuments()
    {
        if (Item("session") is not Guid id || Item("documents") is true) { return; }
        Context.Items["documents"] = true;
        await Groups.AddToGroupAsync(Context.ConnectionId, DocumentGroup(id));
        await Clients.Caller.SendAsync("DocumentsChanged", true);
    }

    private object? Item(string key) => Context.Items.TryGetValue(key, out var value) ? value : null;
    private async Task Subscribe(string sessionId, int version)
    {
        if (!Guid.TryParse(sessionId, out var id)) { throw new HubException("Invalid session."); }
        // One public session subscription per connection, preventing unbounded group membership.
        var previous = Item("session") as Guid?;
        // Every subscription answers with the full state, so subscriptions are paced like Resync: subscribing again to the
        // watched session within the interval is ignored like a throttled Resync, and switching sessions within it is refused.
        var now = time.GetTimestamp();
        if (previous is not null && Item("subscribed") is long last && time.GetElapsedTime(last, now) < s_resyncInterval)
        {
            if (previous == id) { return; }
            throw new HubException("Too many subscription changes.");
        }
        if (previous is { } left && left != id && Item("documents") is true)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, DocumentGroup(left));
            Context.Items.Remove("documents");
        }
        Context.Items["subscribed"] = now;
        Context.Items["session"] = id; Context.Items["version"] = version;
        stats.Watching(Context.ConnectionId, id);
        await feed.WatchVersionAsync(Context.ConnectionId, id, previous, version);
        await Clients.Caller.SendAsync("Radio", store.Announce(id));
        // The public viewer count of the race page, this viewer included; the sampler sends later changes to the group.
        await Clients.Caller.SendAsync("Viewers", stats.Viewers(id));
    }
}
