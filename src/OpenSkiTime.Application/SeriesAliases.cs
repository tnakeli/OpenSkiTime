using System.Security.Cryptography;

namespace OpenSkiTime.Application;

/// <summary>Opaque references for a single opening of a series. A club is stored as text, without a club ID.</summary>
public sealed class SeriesAliases
{
    private readonly Names<Guid> _people = new("Competitor ");
    private readonly Names<string> _clubs = new("Club ");

    private readonly Names<string> _references = new("Record ");

    // Some local audit references contain a stored key. Keep even their encoded form out of client replies.
    public string Record(string reference) => _references.For(reference);
    public string? FindRecord(string alias) => _references.TryFind(alias, out var reference) ? reference : null;

    public string Competitor(Guid id) => _people.For(id);
    public string? Club(string? name) => string.IsNullOrWhiteSpace(name) ? null : _clubs.For(name);
    public Guid? FindCompetitor(string alias) => _people.TryFind(alias, out var id) ? id : null;
    public string? FindClub(string alias) => _clubs.TryFind(alias, out var name) ? name : null;

    private sealed class Names<T>(string prefix) where T : notnull
    {
        private readonly Dictionary<T, string> _forward = [];
        private readonly Dictionary<string, T> _reverse = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lock _gate = new();

        public string For(T value)
        {
            lock (_gate)
            {
                if (_forward.TryGetValue(value, out var alias)) { return alias; }
                do { alias = prefix + RandomNumberGenerator.GetHexString(16); }
                while (!_reverse.TryAdd(alias, value));
                _forward.Add(value, alias);
                return alias;
            }
        }

        public bool TryFind(string alias, out T value)
        {
            lock (_gate) { return _reverse.TryGetValue(alias, out value!); }
        }
    }
}
