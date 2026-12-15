using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

// The order in which competitors of the shown run got their outcome: a finish or a DNS, DNF or DSQ set by the operator.
// Finishes come in impulse order; a classification has no impulse, so it is placed when a refresh first shows it. A run
// opened afresh starts from its finishes (latest first) followed by its classifications in start order. Display only:
// nothing here is saved or affects results.
public sealed class RecentOutcomes
{
    private Guid? _listId;
    private readonly Dictionary<int, string> _outcomes = [];
    private readonly List<int> _order = [];

    public void Reset() { _listId = null; _outcomes.Clear(); _order.Clear(); }

    // finishesLatestFirst: bibs with an assigned finish impulse, latest impulse first. Returns bibs, latest outcome first.
    public IReadOnlyList<int> Update(Guid listId, IEnumerable<TimingResult> results, IEnumerable<int> finishesLatestFirst)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(finishesLatestFirst);
        var finishRank = finishesLatestFirst.Select((bib, i) => (bib, i)).GroupBy(x => x.bib).ToDictionary(x => x.Key, x => x.First().i);
        var current = results.Select(x => (x.Bib, Outcome: Outcome(x))).Where(x => x.Outcome is not null)
            .GroupBy(x => x.Bib).ToDictionary(x => x.Key, x => x.First().Outcome!);
        if (_listId != listId)
        {
            Reset();
            _listId = listId;
            _order.AddRange(current.Keys.Where(finishRank.ContainsKey).OrderBy(x => finishRank[x]));
            _order.AddRange(results.Where(x => current.ContainsKey(x.Bib) && !finishRank.ContainsKey(x.Bib)).Select(x => x.Bib));
        }
        else
        {
            _order.RemoveAll(x => !current.TryGetValue(x, out var outcome) || outcome != _outcomes[x]);
            // New finishes keep their impulse order among themselves; new classifications go first.
            var added = current.Keys.Where(x => !_order.Contains(x))
                .OrderBy(x => finishRank.ContainsKey(x) ? 1 : 0).ThenBy(x => finishRank.GetValueOrDefault(x)).ToArray();
            _order.InsertRange(0, added);
        }
        _outcomes.Clear();
        foreach (var (bib, outcome) in current) { _outcomes[bib] = outcome; }
        return _order.ToArray();
    }

    // A DSQ of a finished competitor is a new outcome of its own, so the status is checked before the finish.
    private static string? Outcome(TimingResult result) => result.Status is TimingStatus.DNS or TimingStatus.DNF or TimingStatus.DSQ
        ? "S:" + result.Status : result.FinishKey is { } finish ? "F:" + finish : null;
}
