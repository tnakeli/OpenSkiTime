using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>A competitor of a run among those of the same category. Times and gaps are hundredths, a gap to the fastest one.</summary>
public sealed record RunPlacing(TimingResult Result, string Category, long? Total, int? TotalRank)
{
    public TimingResult? Previous { get; init; }
    public long? PreviousHundredths { get; init; }
    public int? PreviousRank { get; init; }
    public long? PreviousGap { get; init; }
    public int? Rank { get; init; }
    public long? Gap { get; init; }
    public long? TotalGap { get; init; }
    /// <summary>To the athlete before in the start order, from the total time of the previous runs (<see cref="StartGaps"/>).</summary>
    public long? StartGap { get; init; }
    public IReadOnlyList<int?> IntermediateRanks { get; init; } = [];
}

/// <summary>The ranking of a run, also while it goes on.</summary>
public static class RunRanking
{
    /// <summary>Only a race that is not a FIS race is ranked by category.</summary>
    public static bool HasCategories(IReadOnlyList<CategoryRuleDetails>? categories, RaceType? race) => categories is { Count: > 0 } && race != RaceType.Fis;

    /// <summary>Two runs make a total time. In a race of more runs each run is shown by itself.</summary>
    public static bool HasTotals(int runNumber, int? runCount) => runNumber > 1 && runCount == 2;

    /// <summary>Every competitor of the run in its order, each ranked within the category that <paramref name="categoryOf"/> gives.</summary>
    public static IReadOnlyList<RunPlacing> Places(TimingSnapshot snapshot, PreviousRuns previous, bool totals, Func<TimingResult, string> categoryOf)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(previous); ArgumentNullException.ThrowIfNull(categoryOf);
        var previousResults = previous.Latest?.Results.ToDictionary(x => x.CompetitorId);
        // The previous run is ranked among its finishers and each intermediate among every valid split time of this run,
        // ex aequo sharing a rank.
        var previousFields = (previous.Latest?.Results ?? []).GroupBy(categoryOf)
            .ToDictionary(x => x.Key, x => x.Select(FinishedTime).ToArray());
        var splitFields = snapshot.Results.GroupBy(categoryOf).ToDictionary(x => x.Key, x => x.SelectMany(r => r.Splits)
            .GroupBy(split => split.Number).ToDictionary(split => split.Key, split => split.Select(y => y.Hundredths).ToArray()));
        var runFields = snapshot.Results.GroupBy(categoryOf).ToDictionary(x => x.Key, x => x.Select(FinishedTime).ToArray());
        var combined = TimingEngine.Combined(snapshot, totals ? previous.Latest : null);
        var bestTotals = combined.Where(x => x.Result.Status == TimingStatus.Finished && x.Total is not null)
            .GroupBy(x => categoryOf(x.Result)).ToDictionary(x => x.Key, x => x.Min(r => r.Total!.Value));
        var startGaps = StartGaps.ToPreceding(snapshot, previous.ForStartGaps);
        return combined.Select(x =>
        {
            var category = categoryOf(x.Result);
            var earlier = previousResults?.GetValueOrDefault(x.Result.CompetitorId);
            var previousField = previousFields.GetValueOrDefault(category);
            var runField = runFields.GetValueOrDefault(category);
            return new RunPlacing(x.Result, category, x.Total, x.Rank)
            {
                Previous = earlier,
                PreviousHundredths = FinishedTime(earlier),
                PreviousRank = ResultOrder.Rank(FinishedTime(earlier), previousField ?? []),
                PreviousGap = GapTo(FinishedTime(earlier), Best(previousField)),
                Rank = ResultOrder.Rank(FinishedTime(x.Result), runField ?? []),
                Gap = GapTo(FinishedTime(x.Result), Best(runField)),
                TotalGap = x.Result.Status == TimingStatus.Finished ? GapTo(x.Total, bestTotals.TryGetValue(category, out var best) ? best : null) : null,
                StartGap = startGaps.TryGetValue(x.Result.Bib, out var startGap) ? startGap : null,
                IntermediateRanks = x.Result.Splits.Select(split => ResultOrder.Rank(split.Hundredths,
                    splitFields[category].GetValueOrDefault(split.Number) ?? [])).ToArray(),
            };
        }).ToArray();
    }

    /// <summary>
    /// Those who have finished or have a status, in the order of the result list with the rank shown for each: by the total
    /// time, or by the time of this run. Categories follow in their own order, the <paramref name="first"/> one before others.
    /// </summary>
    public static IReadOnlyList<(RunPlacing Place, int? Rank)> List(IReadOnlyList<RunPlacing> places, bool byTotal,
        IReadOnlyList<CategoryRuleDetails>? categories, string? first = null)
    {
        ArgumentNullException.ThrowIfNull(places);
        long? RankedTime(RunPlacing x) => x.Result.Status == TimingStatus.Finished ? byTotal ? x.Total : x.Result.Hundredths : null;
        var ranked = places.Where(x => x.Result.Status is not (TimingStatus.Ready or TimingStatus.OnCourse))
            .Where(x => x.Result.Status != TimingStatus.Review || x.Result.FinishKey is not null).ToArray();
        var fields = ranked.GroupBy(x => x.Category).ToDictionary(x => x.Key, x => x.Select(RankedTime).ToArray());
        var order = categories?.GroupBy(x => x.Values.Label).ToDictionary(x => x.Key, x => x.Min(r => r.Values.DisplayOrder)) ?? [];
        // Ex aequo competitors share a rank and are listed with the higher bib first (ICR 617.3.3), as in official results.
        return ranked.OrderBy(x => first is not null && x.Category == first ? 0 : 1)
            .ThenBy(x => order.GetValueOrDefault(x.Category, int.MaxValue))
            .ThenBy(x => x.Category, StringComparer.Ordinal).ThenByOfficialResult(RankedTime, x => x.Result.Bib).ThenBy(x => x.Result.Entry.Position)
            .Select(x => (x, ResultOrder.Rank(RankedTime(x), fields[x.Category]))).ToArray();
    }

    private static long? FinishedTime(TimingResult? result) => result?.Status == TimingStatus.Finished ? result.Hundredths : null;
    private static long? Best(long?[]? field) => field?.Where(x => x is not null).DefaultIfEmpty().Min();
    private static long? GapTo(long? time, long? best) => time is { } value && best is { } fastest ? value - fastest : null;
}
