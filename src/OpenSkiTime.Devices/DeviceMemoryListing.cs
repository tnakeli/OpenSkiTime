namespace OpenSkiTime.Devices;

// Printing the memory of a Timy also sends every stored record over its connection, in the same form as a new impulse.
// Neither the manual nor the device announces it: the first record follows directly after a time-of-day line. A Timy3 sends
// about 30 records a second and no time of day until the listing ends. An older Timy sends about nine, pauses for up to
// three seconds and goes on sending its time of day in between. A record is told apart by the device's own running time of
// day: a new impulse is never far from it. While a listing runs, only a record that certainly continues the newest impulse
// is new (one given during the listing arrives in it); every other record is a stored one and never reaches timing by itself.
// All times are ticks on the decoder's running clock. The decision depends only on stored packets, so a replay repeats it.
internal sealed class DeviceMemoryListing
{
    // A new impulse is sent within a fraction of a second. The computer may hold lines back, but keeps their order.
    private const long Late = 2 * TimeSpan.TicksPerSecond, Ahead = 5 * TimeSpan.TicksPerSecond;
    // An impulse from a radio link can arrive later: new when its number is the next one. Beyond this no line is a new impulse.
    private const long Far = 60 * TimeSpan.TicksPerSecond;
    // Two time-of-day lines in a row must agree with the time that passed on the computer before the device's clock is relied
    // on: the USB library can first deliver one that it still held from an earlier visit. After that the lines come in
    // order, so its latest one is relied on, also when the clock stood still (12 s on a Timy V14.41 while it printed).
    private const long Agreement = 3 * TimeSpan.TicksPerSecond / 2;
    // The time of day ends a listing once the device's clock ran on for this long without a record: soon after a single
    // record, which may be no listing at all, and longer than any pause within a listing after more of them.
    private const long SingleEnds = TimeSpan.TicksPerSecond, ListingEnds = 5 * TimeSpan.TicksPerSecond;
    // Timing opened in the middle of a listing has no running time of day yet. Lines without a pause between them whose
    // times are further apart than any late impulse are a listing too; without a time of day it ends with a silence.
    private static readonly TimeSpan s_pause = TimeSpan.FromSeconds(1), s_silence = TimeSpan.FromSeconds(5);

    private readonly HashSet<(int Number, int Channel, long TimeOfDay)> _received = [];
    private (long Clock, DateTimeOffset At)? _running;
    private bool _confirmed;
    private (int Number, long Clock)? _newest;
    private long _began;
    private bool _known;
    // The records of this listing, and the device's time of day at the latest one (null when it was not known).
    private int _records;
    private long? _listed;
    // The lines received without a pause: the time of the first one, and when the first and the latest arrived.
    private (long TimeOfDay, DateTimeOffset First, DateTimeOffset Last)? _burst;

    public bool IsActive { get; private set; }

    /// <summary>The device sent its running time of day.</summary>
    /// <returns>Whether a listing ended with it.</returns>
    public bool Running(long clock, DateTimeOffset at, bool reset)
    {
        if (reset) { _newest = null; }
        _confirmed = !reset && (_confirmed || _running is { } last && Math.Abs(clock - last.Clock - (at - last.At).Ticks) <= Agreement);
        _running = (clock, at);
        return (reset || _listed is not { } listed || clock - listed > (_records > 1 ? ListingEnds : SingleEnds)) && End();
    }

    public bool End()
    {
        var ended = IsActive;
        IsActive = false;
        return ended;
    }

    /// <summary>A listing without a time of day ended before the line that arrives now.</summary>
    public bool Paused(DateTimeOffset at) => IsActive && !_confirmed && _burst is { } burst && at - burst.Last > s_silence && End();

    /// <summary>The place of a stored record on the running clock and its instant (UTC ticks, null when unknown), or null for a new impulse.</summary>
    public (long Clock, long? Instant)? Stored(int number, int channel, long timeOfDay, DateTimeOffset at, bool correction)
    {
        var key = (number, channel, timeOfDay);
        if (_running is not { } running || !_confirmed) { return StoredWithoutClock(key, at, correction); }
        var clock = running.Clock + Nearest(timeOfDay - running.Clock);
        var now = running.Clock + Math.Max(0, (at - running.At).Ticks);
        var stored = (clock, (long?)(running.At.UtcTicks + clock - running.Clock));
        // A correction repeats an earlier impulse, so its time says nothing.
        if (correction) { return IsActive ? stored : null; }
        var known = _received.Contains(key);
        if (!IsActive)
        {
            var onTime = clock >= running.Clock - Late && clock <= now + Ahead;
            var near = clock >= running.Clock - Far && clock <= now + Far;
            if (known && onTime) { return null; } // delivered twice at once: an ordinary duplicate
            // Late, and no newer impulse was received over this connection to continue from: it may as well be the first record
            // of a listing that holds nothing older. The run then offers it instead of timing it.
            if (onTime || !known && near && _newest is { } before && number == before.Number + 1)
            {
                _received.Add(key); _newest = (number, clock);
                return null;
            }
            IsActive = true; _began = now; _known = false; _records = 0;
        }
        // The memory is listed in the order it was recorded: whatever follows a received record is newer.
        _records++; _listed = running.Clock;
        if (known) { _known = true; return stored; }
        if (_known && _newest is { } newest && number == newest.Number + 1 && clock >= newest.Clock - Late && clock <= now + Ahead)
        {
            _newest = (number, clock);
            if (clock >= _began - Late) { _received.Add(key); return null; }
        }
        return stored;
    }

    private (long Clock, long? Instant)? StoredWithoutClock((int Number, int Channel, long TimeOfDay) key, DateTimeOffset at, bool correction)
    {
        if (_burst is not { } burst || !IsActive && at - burst.Last > s_pause) { burst = (key.TimeOfDay, at, at); }
        _burst = burst with { Last = at };
        if (!IsActive)
        {
            if (correction || Math.Abs(Nearest(key.TimeOfDay - burst.TimeOfDay - (at - burst.First).Ticks)) <= Far)
            {
                if (!correction) { _received.Add(key); _newest = (key.Number, _running?.Clock ?? key.TimeOfDay); }
                return null;
            }
            IsActive = true; _known = false;
        }
        _listed = null;
        return (burst.TimeOfDay + Nearest(key.TimeOfDay - burst.TimeOfDay), null);
    }

    // The difference between two times of day, at most half a day either way.
    private static long Nearest(long difference)
    {
        var within = (difference % TimeSpan.TicksPerDay + TimeSpan.TicksPerDay) % TimeSpan.TicksPerDay;
        return within > TimeSpan.TicksPerDay / 2 ? within - TimeSpan.TicksPerDay : within;
    }
}
