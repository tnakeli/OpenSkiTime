using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public interface IRegistrationLookup
{
    Task<IReadOnlyList<FissiCompetition>> ReadAsync(IReadOnlyList<CompetitionDetails> competitions, IReadOnlySet<Guid> locked,
        CancellationToken ct = default);
}

public sealed partial class SeriesWorkspace
{
    // A competition with a saved start list keeps its entries, and its starters keep their details.
    public async Task<(HashSet<Guid> Competitions, HashSet<Guid> Competitors, HashSet<long> Revisions)> ReadStartListLocksAsync(
        IReadOnlyList<CompetitionDetails> competitions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(competitions);
        var revisions = new HashSet<long>();
        var locked = new HashSet<Guid>();
        var starters = new HashSet<Guid>();
        foreach (var competition in competitions)
        {
            var lists = await ReadStartListsAsync(competition.Id, ct);
            revisions.Add(lists.SeriesRevision);
            if (lists.Revisions.Count > 0) { locked.Add(competition.Id); }
            starters.UnionWith(lists.Revisions.SelectMany(x => x.Plan.Entries).Select(x => x.Entrant.CompetitorId));
        }
        return (locked, starters, revisions);
    }
}
