namespace OpenSkiTime.Timing;

/// <summary>
/// The time between consecutive starters of a later run, from the runs before it. For display only: it never affects the start
/// order or the results.
/// </summary>
public static class StartGaps
{
    /// <summary>
    /// Hundredths by bib: the starter's total of the previous runs minus that of the athlete before them in the start order of
    /// <paramref name="current"/>, negative for a faster starter. Absent for the first starter, in Run 1, and whenever either
    /// athlete has not finished every previous run.
    /// </summary>
    /// <param name="current">The run whose start order is used.</param>
    /// <param name="previousRuns">Every run before the current one, in any order; none in Run 1.</param>
    public static IReadOnlyDictionary<int, long> ToPreceding(TimingSnapshot current, IReadOnlyList<TimingSnapshot> previousRuns)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(previousRuns);
        var gaps = new Dictionary<int, long>();
        if (previousRuns.Count == 0) { return gaps; }
        var runs = previousRuns.Select(run => run.Results.Where(x => x is { Status: TimingStatus.Finished, Hundredths: not null })
            .ToDictionary(x => x.CompetitorId, x => x.Hundredths!.Value)).ToArray();
        var competitors = current.Results.ToDictionary(x => x.Bib, x => x.CompetitorId);
        long? Total(int bib)
        {
            if (!competitors.TryGetValue(bib, out var id)) { return null; }
            var total = 0L;
            foreach (var run in runs)
            {
                if (!run.TryGetValue(id, out var time)) { return null; }
                total += time;
            }
            return total;
        }
        for (var i = 1; i < current.StartOrder.Count; i++)
        {
            if (Total(current.StartOrder[i]) is { } own && Total(current.StartOrder[i - 1]) is { } preceding)
            { gaps[current.StartOrder[i]] = own - preceding; }
        }
        return gaps;
    }
}
