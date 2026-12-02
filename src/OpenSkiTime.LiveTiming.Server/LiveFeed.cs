using Microsoft.AspNetCore.SignalR;

namespace OpenSkiTime.LiveTiming.Server;

/// <summary>
/// Sends every state message of a session in revision order. A mutation and its broadcast, a subscription reply, a resync
/// reply and a beacon of one session run one at a time under the session's gate, so each connection receives them in the
/// order of the revisions they carry. The store lock is held only for the mutation or read itself, never across network
/// I/O, and one session's gate never delays another session.
///
/// Every viewer joins the session group (Radio, Viewers). A synchronizing viewer (WatchSync) also joins the sync group and
/// gets "Sync" full states, "Delta" changes and "Beacon" revisions; an older page (Watch) joins the legacy group and gets
/// the full "State" after every change, exactly as before deltas existed.
/// </summary>
public sealed class LiveFeed(SessionStore store, IHubContext<LiveHub> hub)
{
    private readonly SessionGates _gates = new();
    public static string Group(Guid id) => id.ToString();
    public static string SyncGroup(Guid id) => "sync:" + id;
    public static string SyncGroupV2(Guid id) => "sync2:" + id;
    public static string LegacyGroup(Guid id) => "state:" + id;

    /// <summary>Gates currently held or awaited (bounded by concurrent work).</summary>
    public int Gates => _gates.Count;

    /// <summary>
    /// Runs one mutation under the session's gate and broadcasts its result before the next one may start. A mutation that
    /// throws sends nothing; one that returns null (nothing changed) sends nothing either.
    /// </summary>
    public async Task PublishAsync(Guid id, Func<LiveChange?> mutate, bool pausePreDraw = false)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        using var turn = await _gates.EnterAsync(id);
        if (pausePreDraw && store.PausePreDraw(id) is { } paused)
        {
            await SendV2(id, paused);
            return;
        }
        if (mutate() is not { } change) { return; }
        var delta = change.Before is { } before ? LiveSync.Delta(before, change.State, change.Generation, change.Revision - 1, change.Revision) : null;
        await (delta is not null
            ? hub.Clients.Group(SyncGroupV2(id)).SendAsync("Delta", delta)
            : SendV2(id, new(LiveSessionStatusV2.Live, change.Generation, change.Revision, change.State)));
        await Task.WhenAll(
            hub.Clients.Group(LegacyGroup(id)).SendAsync("State", change.State),
            delta is not null
                ? hub.Clients.Group(SyncGroup(id)).SendAsync("Delta", delta)
                : hub.Clients.Group(SyncGroup(id)).SendAsync("Sync", new LiveSyncState(LiveSessionStatus.Live, change.Generation, change.Revision, change.State)));
    }

    public async Task<LiveSyncStateV2> PublishPreDrawAsync(Guid id, Func<LiveSyncStateV2> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        using var turn = await _gates.EnterAsync(id);
        var state = mutate();
        await SendV2(id, state);
        return state;
    }

    private Task SendV2(Guid id, LiveSyncStateV2 state) => hub.Clients.Group(SyncGroupV2(id)).SendAsync("Sync", state);

    /// <summary>Deletes under the session's gate and tells every viewer: a legacy page gets null, a synchronizing one Deleted.</summary>
    public async Task DeleteAsync(Guid id, Action delete)
    {
        ArgumentNullException.ThrowIfNull(delete);
        using var turn = await _gates.EnterAsync(id);
        delete();
        await SendV2(id, new(LiveSessionStatusV2.Deleted, null, 0, null));
        await Task.WhenAll(
            hub.Clients.Group(LegacyGroup(id)).SendAsync("State", (LiveSnapshot?)null),
            hub.Clients.Group(SyncGroup(id)).SendAsync("Sync", new LiveSyncState(LiveSessionStatus.Deleted, null, 0, null)));
    }

    /// <summary>
    /// Subscribes a connection and sends it the session's state (or status) under the session's gate: a broadcast that ran
    /// before did not reach the connection, but the state read here includes it; every later one comes after this reply.
    /// </summary>
    public async Task WatchAsync(string connection, Guid id, Guid? previous, bool sync) =>
        await WatchVersionAsync(connection, id, previous, sync ? LiveSync.Version : 0);

    public async Task WatchVersionAsync(string connection, Guid id, Guid? previous, int version)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (previous is { } left)
        {
            await hub.Groups.RemoveFromGroupAsync(connection, Group(left));
            await hub.Groups.RemoveFromGroupAsync(connection, SyncGroup(left));
            await hub.Groups.RemoveFromGroupAsync(connection, SyncGroupV2(left));
            await hub.Groups.RemoveFromGroupAsync(connection, LegacyGroup(left));
        }
        using var turn = await _gates.EnterAsync(id);
        await hub.Groups.AddToGroupAsync(connection, Group(id));
        await hub.Groups.AddToGroupAsync(connection, version switch { LiveSync.Version2 => SyncGroupV2(id), LiveSync.Version => SyncGroup(id), _ => LegacyGroup(id) });
        if (version == LiveSync.Version2)
        {
            await hub.Clients.Client(connection).SendAsync("Sync", store.SyncV2(id));
            return;
        }

        var state = store.Sync(id);
        await (version == LiveSync.Version ? hub.Clients.Client(connection).SendAsync("Sync", state) : hub.Clients.Client(connection).SendAsync("State", state.State));
    }

    /// <summary>The full state (or status) for one synchronizing connection that found a gap, in the session's order.</summary>
    public async Task ResyncAsync(string connection, Guid id, int version = LiveSync.Version)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var turn = await _gates.EnterAsync(id);
        if (version == LiveSync.Version2) { await hub.Clients.Client(connection).SendAsync("Sync", store.SyncV2(id)); }
        else { await hub.Clients.Client(connection).SendAsync("Sync", store.Sync(id)); }
    }

    /// <summary>The session's generation and revision (or status without state) for its synchronizing viewers, in order.</summary>
    public async Task BeaconAsync(Guid id, CancellationToken ct)
    {
        using var turn = await _gates.EnterAsync(id);
        var state = store.Sync(id);
        var v2 = store.SyncV2(id);
        await Task.WhenAll(
            hub.Clients.Group(SyncGroup(id)).SendAsync("Beacon", new LiveSyncBeacon(state.Status, state.Generation, state.Revision), ct),
            hub.Clients.Group(SyncGroupV2(id)).SendAsync("Beacon", new LiveSyncBeaconV2(v2.Status, v2.Generation, v2.Revision), ct));
    }
}

/// <summary>
/// Sends a sync beacon to the viewers of every watched session about every 30 seconds (LiveTiming:SyncBeaconSeconds), so a
/// viewer that lost the last delta of a quiet race notices it without polling. Beacons of sessions run concurrently.
/// </summary>
public sealed class LiveBeacon(LiveFeed feed, ServerStats stats, IConfiguration config, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("LiveTiming:SyncBeaconSeconds", 30), 1, 300));
        using var timer = new PeriodicTimer(interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        { await Task.WhenAll(stats.Watched().Select(id => feed.BeaconAsync(id, stoppingToken))); }
    }
}
