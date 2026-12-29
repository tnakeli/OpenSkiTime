namespace OpenSkiTime.Application;

internal interface IQueuedTimingInput
{
    TransportPacket? Packet { get; }
    int Source { get; }
}

// The first two readings establish the clock used to distinguish printed device memory.
// The last before any other input dates that input (including late and repeated records).
// Keep both sides of any discontinuity and every packet while a decoder has pending
// input. Only the interior of a steady display sequence is dispensable for replay.
internal static class DisplayReadings
{
    public static async IAsyncEnumerable<T> ForJournal<T>(IAsyncEnumerable<T> queue, int sources,
        Func<int, bool> pending, Action<int> adjustPending, Action<T>? display = null) where T : class, IQueuedTimingInput
    {
        var previous = new TransportPacket?[sources];
        var checkpoint = new TransportPacket?[sources];
        var last = new T?[sources];

        IEnumerable<T> Flush()
        {
            for (var i = 0; i < sources; i++)
            {
                if (last[i] is not { } reading) { continue; }
                last[i] = null;
                adjustPending(1);
                yield return reading;
            }
        }

        await foreach (var input in queue)
        {
            var index = input.Source;
            if (input.Packet is { Protocol: "alge-timy-sdk/v1", TimyDisplay: not null, Processed: null } packet && !pending(index))
            {
                var steady = previous[index] is { } before && Follows(before, packet);
                previous[index] = packet;
                // Small adjacent deviations can add up. A sudden disconnect must still
                // leave a usable reconnect reference in the durable journal.
                if (steady && checkpoint[index] is { } saved && WithinTolerance(saved, packet))
                {
                    display?.Invoke(input);
                    last[index] = input;
                    adjustPending(-1);
                    continue;
                }
                checkpoint[index] = steady ? packet : null;
                if (last[index] is { } anchor)
                {
                    last[index] = null;
                    adjustPending(1);
                    yield return anchor;
                }
            }
            else
            {
                foreach (var anchor in Flush()) { yield return anchor; }
                Array.Clear(previous);
                Array.Clear(checkpoint);
            }
            yield return input;
        }
        foreach (var anchor in Flush()) { yield return anchor; }
    }

    private static bool Follows(TransportPacket before, TransportPacket next)
    {
        if (before.Source != next.Source || before.Stream != next.Stream
            || before.ReceivedAt is not { } start || next.ReceivedAt is not { } end || end <= start) { return false; }
        // The decoder places late packets using the 06:00 and 18:00 boundaries.
        // A long quiet session must never jump from early morning directly to evening.
        if (next.TimyDisplay!.Value.Hour != before.TimyDisplay!.Value.Hour) { return false; }
        var delta = next.TimyDisplay.Value.Ticks - before.TimyDisplay.Value.Ticks;
        return delta is > 0 and <= TimeSpan.TicksPerSecond && WithinTolerance(before, next);
    }

    private static bool WithinTolerance(TransportPacket before, TransportPacket next) =>
        Math.Abs(next.TimyDisplay!.Value.Ticks - before.TimyDisplay!.Value.Ticks
            - (next.ReceivedAt!.Value - before.ReceivedAt!.Value).Ticks) <= ClockContinuity.Tolerance.Ticks;
}
