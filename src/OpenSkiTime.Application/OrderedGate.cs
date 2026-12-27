namespace OpenSkiTime.Application;

/// <summary>The gates of an open event file, in the only order in which code may take them.</summary>
public enum GateLevel
{
    /// <summary>The open file: opening, closing and every use of it.</summary>
    Series = 1,
    /// <summary>The state of System A, or the lifecycle of the supporting clocks.</summary>
    Timing = 2,
    /// <summary>Which device sessions this window owns in the file.</summary>
    CaptureOwnership = 3,
    /// <summary>One write transaction at a time.</summary>
    StoreWrite = 4
}

/// <summary>
/// A lock for asynchronous code that knows its place in the lock order (<see cref="GateLevel"/>). Two pieces of code that
/// take the same gates in different orders can wait for each other for ever, which would stop timing; the tests switch
/// <see cref="CheckOrderSwitch"/> on, and then taking a gate out of order fails at once.
/// </summary>
public sealed class OrderedGate(GateLevel level) : IDisposable
{
    public const string CheckOrderSwitch = "OpenSkiTime.CheckLockOrder";
    private static readonly bool s_checked = AppContext.TryGetSwitch(CheckOrderSwitch, out var on) && on;
    // The gates taken on the way here; a released entry counts no more. Work started while a gate is held inherits the list,
    // which is why a loop that outlives its start calls StartOwnWork.
    private static readonly AsyncLocal<Entry?> s_taken = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private Entry? _holder;

    private sealed class Entry(OrderedGate gate, Entry? before)
    {
        public OrderedGate Gate { get; } = gate;
        public Entry? Before { get; } = before;
        public volatile bool Released;
    }

    private GateLevel Level => level;

    /// <summary>
    /// Called first in work that goes on by itself after the code that started it: it holds none of the gates the starter
    /// held, and may wait for them.
    /// </summary>
    public static void StartOwnWork() => s_taken.Value = null;

    // Not an async method: what it notes must stay with the caller.
    public Task WaitAsync(CancellationToken ct = default)
    {
        if (!s_checked) { return _semaphore.WaitAsync(ct); }
        var taken = s_taken.Value;
        while (taken is { Released: true }) { taken = taken.Before; }
        for (var held = taken; held is not null; held = held.Before)
        {
            // The gate itself too: asked for again by the code that holds it, it would never open.
            if (!held.Released && held.Gate.Level >= level)
            { throw new InvalidOperationException($"Lock order: the {level} gate was asked for while the {held.Gate.Level} gate is held."); }
        }
        var entry = new Entry(this, taken);
        s_taken.Value = entry;
        return TakeAsync(entry, ct);
    }

    private async Task TakeAsync(Entry entry, CancellationToken ct)
    {
        try { await _semaphore.WaitAsync(ct); }
        catch { entry.Released = true; throw; }
        _holder = entry;
    }

    public void Release()
    {
        if (_holder is { } entry) { _holder = null; entry.Released = true; }
        _semaphore.Release();
    }

    public void Dispose() => _semaphore.Dispose();
}
