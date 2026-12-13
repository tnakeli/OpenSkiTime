namespace OpenSkiTime.Timing;

public enum HandTimingState { Matched, Check, Ambiguous, Missing, Unmatched }

// One line of the read-only hand clock check: an A start/finish with its hand time, or a hand time that matches no A.
public sealed record HandTimingRow(int? Bib, int Position, long? ATicks, long? HandTicks, int HandPrecision,
    long? DifferenceTicks, HandTimingState State)
{
    // Newest first in the view: the A time, or the hand time when no A matched.
    public long SortTicks => ATicks ?? HandTicks ?? 0;
}

// Pairs hand clock impulses with A start and finish times. The comparison is read-only: it reads a snapshot and the hand
// observations and has no path back to A timing. It uses the pairing rule and tolerance of the timing report's hand
// samples (unique in both directions within the tolerance).
public static class HandTimingComparison
{
    public const long PairingToleranceTicks = 2 * TimeSpan.TicksPerSecond;
    // A hand time normally differs from A by a fraction of a second. The same limit warns in the timing report.
    public const long CheckTicks = TimeSpan.TicksPerSecond / 2;

    // positions: the timing positions with a hand clock (0 start, 1 finish). Hand impulses on other channels are ignored.
    public static IReadOnlyList<HandTimingRow> Compare(TimingSnapshot a, IReadOnlyList<TimingObservation> hand,
        IReadOnlyCollection<int> positions)
    {
        ArgumentNullException.ThrowIfNull(a); ArgumentNullException.ThrowIfNull(hand); ArgumentNullException.ThrowIfNull(positions);
        var observations = a.Observations.Select(x => x.Observation).GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
        var rows = new List<HandTimingRow>();
        foreach (var position in positions.Where(x => x is 0 or 1).Distinct().Order())
        {
            var targets = a.Participants.Select(result => (Result: result, Key: position == 0 ? result.StartKey : result.FinishKey))
                .Where(x => x.Key is not null && observations.TryGetValue(x.Key, out var o) && o.DeviceTicks is not null)
                .Select(x => new EvidenceTarget(x.Key!, x.Result.Bib, position, observations[x.Key!].DeviceTicks!.Value)).ToArray();
            var impulses = hand.Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null && x.Channel == position).ToArray();
            var evidence = impulses.Select(x => new EvidenceTimestamp(x.Key, x.DeviceTicks!.Value, x.Precision, position, "")).ToArray();
            var matches = TimingEvidenceMatching.Match(targets, evidence, PairingToleranceTicks);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var match in matches)
            {
                if (match.Evidence is { } found)
                {
                    used.Add(found.Key);
                    var state = Math.Abs(match.DifferenceTicks!.Value) > CheckTicks ? HandTimingState.Check : HandTimingState.Matched;
                    rows.Add(new(match.Target.Bib, position, match.Target.Ticks, found.Ticks, found.Precision, match.DifferenceTicks, state));
                }
                else
                {
                    var state = match.State.StartsWith("Ambiguous", StringComparison.Ordinal) ? HandTimingState.Ambiguous : HandTimingState.Missing;
                    rows.Add(new(match.Target.Bib, position, match.Target.Ticks, null, 0, null, state));
                }
            }
            // The same printed time sent twice is one hand time.
            foreach (var impulse in impulses.Where(x => !used.Contains(x.Key)).GroupBy(x => x.DeviceTicks).Select(g => g.First()))
            {
                if (evidence.Any(x => x.Ticks == impulse.DeviceTicks && used.Contains(x.Key))) { continue; }
                rows.Add(new(null, position, null, impulse.DeviceTicks, impulse.Precision, null, HandTimingState.Unmatched));
            }
        }
        return rows.OrderByDescending(x => x.SortTicks).ThenBy(x => x.Position).ToArray();
    }
}
