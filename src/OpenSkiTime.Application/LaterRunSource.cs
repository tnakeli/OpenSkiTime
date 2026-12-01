using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum LaterRunSourceState { Valid, OrderChanged, Incomplete }

/// <summary>
/// The outcome of checking a later-run start list against the committed results of the run before. Messages name bibs only,
/// never competitors, because messages can end up in diagnostic logs.
/// </summary>
public sealed record LaterRunSourceDecision(LaterRunSourceState State, string Message, IReadOnlyList<int> Bibs)
{
    public static LaterRunSourceDecision Valid { get; } = new(LaterRunSourceState.Valid, string.Empty, []);
    public bool Blocks => State != LaterRunSourceState.Valid;
}

/// <summary>A later-run list recalculated from current results with the manual moves of the old list replayed where they still apply.</summary>
public sealed record LaterRunMoveReplay(StartListPlan Plan, IReadOnlyList<StartListChange> Replayed, IReadOnlyList<string> Unreplayable)
{
    public bool HasUnreplayable => Unreplayable.Count > 0;
}

/// <summary>
/// One deterministic rule for every place that decides whether a later-run start list still fits the results of the run
/// before it (Start lists view, save, mark started, capture start): the order is recalculated from the current results with
/// the saved changes replayed, and only a different order (competitors, positions, bibs) or an incomplete run blocks.
/// </summary>
public static class LaterRunSource
{
    private const int MaxListed = 10;

    /// <param name="later">The later-run plan to check.</param>
    /// <param name="source">The start list revision of the run before.</param>
    /// <param name="sourceTiming">The current committed timing of that run, or null when it has no captured input
    /// (the list then rests on external or pasted results).</param>
    public static LaterRunSourceDecision Evaluate(StartListPlan later, StartListRevision source, TimingSnapshot? sourceTiming)
    {
        ArgumentNullException.ThrowIfNull(later); ArgumentNullException.ThrowIfNull(source);
        // A flexible list ordered without results (reverse or same order) does not depend on the run before.
        if (sourceTiming is null || later.SourceListId is null || (later.Setup is not null && later.SourceResults.Count == 0))
        { return LaterRunSourceDecision.Valid; }
        var prior = source.Plan.RunNumber;
        var bibs = source.Plan.Entries.ToDictionary(x => x.Entrant.CompetitorId, x => x.Bib);
        foreach (var result in sourceTiming.Results) { bibs.TryAdd(result.CompetitorId, result.Bib); }
        if (!sourceTiming.Complete) { return Incomplete(sourceTiming, prior, later.RunNumber); }
        var current = sourceTiming.ToRunFinishes();
        StartListPlan? expected;
        try
        {
            var fresh = later.Setup is { } setup
                ? FlexStartOrder.LaterRun(source, current, setup)
                : FisStartOrder.SecondRun(source, current, later.Options.ReverseCount);
            expected = FisStartOrder.WithChanges(fresh, later.Changes);
        }
        catch (DomainValidationException) { expected = null; }
        var saved = later.SourceResults.ToDictionary(x => x.CompetitorId);
        // An identical recalculated order passes, whatever else changed in a complete prior run ...
        if (expected is not null && SameOrder(expected.Entries, later.Entries))
        {
            // ... except that official FIS results accept an audited reclassification only of a prior-run finisher, once the
            // later run has been timed. A changed classification of a non-finisher (for example DNF to DSQ) leaves the order
            // intact but could not be assembled afterwards, when the list can no longer be redrawn; it is refused here, while
            // the list can still be recreated. (The result assembly lives outside this change.)
            if (later.Setup is null)
            {
                var reclassified = current.Where(now => saved.TryGetValue(now.CompetitorId, out var was) && was != now
                    && was.Status != FinishStatus.Finished && bibs.ContainsKey(now.CompetitorId))
                    .Select(now => (Bib: bibs[now.CompetitorId], Previous: Describe(saved[now.CompetitorId]), Now: Describe(now))).ToArray();
                if (reclassified.Length > 0) { return Changed(reclassified, prior, later.RunNumber, orderDiffers: false); }
            }
            return LaterRunSourceDecision.Valid;
        }
        var differences = new List<(int Bib, string Previous, string Now)>();
        foreach (var now in current)
        {
            if (!bibs.TryGetValue(now.CompetitorId, out var bib)) { continue; }
            if (!saved.TryGetValue(now.CompetitorId, out var was)) { differences.Add((bib, "no result", Describe(now))); }
            else if (was != now) { differences.Add((bib, Describe(was), Describe(now))); }
        }
        if (differences.Count > 0) { return Changed(differences, prior, later.RunNumber); }
        var moved = expected is null ? [] : expected.Entries.Where(e => !later.Entries.Any(x => x.Entrant.CompetitorId == e.Entrant.CompetitorId
            && x.Position == e.Position && x.Bib == e.Bib)).Select(x => x.Bib).Distinct().Order().ToArray();
        return new(LaterRunSourceState.OrderChanged,
            $"The Run {later.RunNumber} start order no longer matches the Run {prior} results"
            + (moved.Length > 0 ? $" ({BibList(moved)} differ)" : string.Empty) + $". Recreate the Run {later.RunNumber} start list in Start lists.", moved);
    }
    /// <summary>The bibs of a prior run that still need a time or classification, and the message that names them (bibs only).</summary>
    public static LaterRunSourceDecision Incomplete(TimingSnapshot sourceTiming, int priorRun, int laterRun)
    {
        ArgumentNullException.ThrowIfNull(sourceTiming);
        var open = sourceTiming.Results.Where(x => x.Status is not (TimingStatus.Finished or TimingStatus.DNS or TimingStatus.DNF
            or TimingStatus.DSQ or TimingStatus.NPS)).Select(x => x.Bib).Distinct().Order().ToArray();
        var what = open.Length == 0 ? $"Run {priorRun} has no results" : $"Run {priorRun} is incomplete: {BibList(open)} without a result";
        return new(LaterRunSourceState.Incomplete,
            $"{what}. Finish or classify every starter in Timing, then recreate the Run {laterRun} start list.", open);
    }


    /// <summary>
    /// Replays the manual moves of the replaced list onto the recreated one, in their recorded order. A move that no longer
    /// applies is reported by bib (never by name) so the operator can review it; nothing is dropped silently.
    /// </summary>
    public static LaterRunMoveReplay ReplayMoves(StartListPlan recreated, StartListPlan previous)
    {
        ArgumentNullException.ThrowIfNull(recreated); ArgumentNullException.ThrowIfNull(previous);
        var bibs = previous.Entries.ToDictionary(x => x.Entrant.CompetitorId, x => x.Bib);
        var plan = recreated with { Changes = null };
        var replayed = new List<StartListChange>();
        var lost = new List<string>();
        foreach (var move in (previous.Changes ?? []).Where(x => x.Kind == StartListChangeKind.Move))
        {
            try { plan = FisStartOrder.Apply(plan, move); replayed.Add(move); }
            catch (DomainValidationException)
            {
                var bib = move.CompetitorId is { } id && bibs.TryGetValue(id, out var b) ? $"Bib {b}" : "A competitor";
                lost.Add($"{bib} to position {move.ToPosition?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}");
            }
        }
        return new(plan, replayed, lost);
    }

    private static LaterRunSourceDecision Changed(IEnumerable<(int Bib, string Previous, string Now)> differences, int prior, int laterRun,
        bool orderDiffers = true)
    {
        var changed = differences.OrderBy(x => x.Bib).ToArray();
        var shown = string.Join("; ", changed.Take(MaxListed).Select(x => $"Bib {x.Bib} {x.Previous} → {x.Now}"));
        if (changed.Length > MaxListed) { shown += $"; and {changed.Length - MaxListed} more"; }
        var what = orderDiffers
            ? $"Run {prior} results changed after the Run {laterRun} start list was created and its start order no longer matches"
            : $"Run {prior} classification changed after the Run {laterRun} start list was created";
        return new(LaterRunSourceState.OrderChanged, $"{what}: {shown}. Recreate the Run {laterRun} start list in Start lists.",
            changed.Select(x => x.Bib).ToArray());
    }

    public static bool SameOrder(IReadOnlyList<StartListEntry> expected, IReadOnlyList<StartListEntry> saved)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(saved);
        return expected.Count == saved.Count && expected.Zip(saved).All(x => x.First.Entrant.CompetitorId == x.Second.Entrant.CompetitorId
            && x.First.Position == x.Second.Position && x.First.Bib == x.Second.Bib);
    }

    private static string Describe(RunFinish finish)
        => finish.Status == FinishStatus.Finished ? RunResultInput.FormatTime(finish.Hundredths) : finish.Status.ToString();

    private static string BibList(int[] bibs)
        => "Bib " + string.Join(", ", bibs.Take(MaxListed)) + (bibs.Length > MaxListed ? $" and {bibs.Length - MaxListed} more" : string.Empty);
}
