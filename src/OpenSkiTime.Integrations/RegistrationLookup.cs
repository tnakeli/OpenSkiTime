using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Integrations;

public sealed class RegistrationLookup(HttpClient http, Func<FissiService, string> readKey) : IRegistrationLookup
{
    // FIS competitions are registered in regs.fissi.fi, other competitions in regs-youth.fissi.fi; each service is read
    // with its own key, and only when one of its competitions has a codex to look up.
    public async Task<IReadOnlyList<FissiCompetition>> ReadAsync(IReadOnlyList<CompetitionDetails> competitions, IReadOnlySet<Guid> locked,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(competitions);
        ArgumentNullException.ThrowIfNull(locked);
        var found = new Dictionary<Guid, FissiCompetition>();
        foreach (var service in new[] { FissiService.Fis, FissiService.Youth })
        {
            var own = competitions.Where(x => FissiService.For(x.Values) == service).ToArray();
            if (own.Length == 0) { continue; }
            // A youth competition without a codex that can be identified is looked for by its date, so the key is read for it too.
            var series = competitions.Select(x => x.Values).ToArray();
            var key = own.Any(x => !locked.Contains(x.Id) && (service.Codex(x.Values.FisCode) is not null || service.LooksUpByDay(x.Values, series)))
                ? readKey(service) : string.Empty;
            foreach (var race in await new FissiApiClient(http, key, service).GetAsync(own, locked, series, ct)) { found[race.CompetitionId] = race; }
        }
        return competitions.Select(x => found[x.Id]).ToArray();
    }
}
