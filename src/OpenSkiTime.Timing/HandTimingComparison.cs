namespace OpenSkiTime.Timing;

// Not paired because a choice would be a guess. Ambiguous: several hand times are near the A time of this row (or of
// the hand time's only A time). NearSeveralA: the hand time is near several A times.
public enum HandTimingState { Matched, Check, Ambiguous, Missing, Unmatched, NearSeveralA }

// One line of the read-only hand clock check: an A start/finish with its hand time, or a hand time that matches no A.
public sealed record HandTimingRow(int? Bib, int Position, long? ATicks, long? HandTicks, int HandPrecision,
    long? DifferenceTicks, HandTimingState State)
{
    // The forerunner letter when the A time belongs to a forerunner (its Bib is then an internal key, not a bib).
    public string? ForerunnerLetter { get; init; }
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
            // Every assigned A passage at this position competes for a hand time, also a second impulse under review that
            // is not its competitor's selected time, so a hand time is never taken as unique when another A is near it.
            var letters = a.Participants.Where(x => x.IsForerunner).GroupBy(x => x.Bib).ToDictionary(g => g.Key, g => g.First().ForerunnerLetter);
            var targets = a.Observations.Where(x => x.Bib is not null && !x.Ignored && x.DuplicateOf is null
                    && x.Observation.Channel == position && x.Observation.DeviceTicks is not null)
                .Select(x => new EvidenceTarget(x.Observation.Key, x.Bib!.Value, position, x.Observation.DeviceTicks!.Value))
                .Concat(a.Participants.Select(r => (Result: r, Key: position == 0 ? r.StartKey : r.FinishKey))
                    .Where(x => x.Key is not null && observations.TryGetValue(x.Key, out var o) && o.DeviceTicks is not null)
                    .Select(x => new EvidenceTarget(x.Key!, x.Result.Bib, position, observations[x.Key!].DeviceTicks!.Value)))
                .GroupBy(x => x.Key, StringComparer.Ordinal).Select(g => g.First()).ToArray();
            var impulses = hand.Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null && x.Channel == position).ToArray();
            var evidence = impulses.Select(x => new EvidenceTimestamp(x.Key, x.DeviceTicks!.Value, x.Precision, position, "")).ToArray();
            var matches = TimingEvidenceMatching.Match(targets, evidence, PairingToleranceTicks, allowAdjacentDay: true);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var match in matches)
            {
                if (match.Evidence is { } found)
                {
                    used.Add(found.Key);
                    var state = Math.Abs(match.DifferenceTicks!.Value) > CheckTicks ? HandTimingState.Check : HandTimingState.Matched;
                    rows.Add(new(match.Target.Bib, position, match.Target.Ticks, found.Ticks, found.Precision, match.DifferenceTicks, state)
                    { ForerunnerLetter = letters.GetValueOrDefault(match.Target.Bib) });
                }
                else
                {
                    // No hand time near; several hand times near this A time; or its only hand time is also near another A time.
                    var near = evidence.Where(x => Math.Abs(TimingEvidenceMatching.Difference(x.Ticks, match.Target.Ticks, adjacent: true)) <= PairingToleranceTicks).Select(x => x.Ticks).Distinct().Count();
                    var state = near switch { 0 => HandTimingState.Missing, 1 => HandTimingState.NearSeveralA, _ => HandTimingState.Ambiguous };
                    rows.Add(new(match.Target.Bib, position, match.Target.Ticks, null, 0, null, state)
                    { ForerunnerLetter = letters.GetValueOrDefault(match.Target.Bib) });
                }
            }
            // The same printed time sent twice is one hand time.
            foreach (var impulse in impulses.Where(x => !used.Contains(x.Key)).GroupBy(x => x.DeviceTicks).Select(g => g.First()))
            {
                if (evidence.Any(x => x.Ticks == impulse.DeviceTicks && used.Contains(x.Key))) { continue; }
                // Unpaired: no A time near; near several A times; or its only A time has other hand times near it too.
                var nearA = targets.Count(x => Math.Abs(TimingEvidenceMatching.Difference(x.Ticks, impulse.DeviceTicks!.Value, adjacent: true)) <= PairingToleranceTicks);
                rows.Add(new(null, position, null, impulse.DeviceTicks, impulse.Precision, null,
                    nearA switch { 0 => HandTimingState.Unmatched, 1 => HandTimingState.Ambiguous, _ => HandTimingState.NearSeveralA }));
            }
        }
        return rows.OrderByDescending(x => x.SortTicks).ThenBy(x => x.Position).ToArray();
    }

    // Distinct hand times per timing position: the same time delivered twice (for example an ALGE Results push and its
    // history read) is one hand time. Every original packet stays in the journal.
    public static int CountHandTimes(IEnumerable<TimingObservation> hand, int position)
    {
        ArgumentNullException.ThrowIfNull(hand);
        return hand.Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null && x.Channel == position)
            .Select(x => x.DeviceTicks).Distinct().Count();
    }
}
