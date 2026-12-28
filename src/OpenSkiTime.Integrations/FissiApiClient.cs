using System.Globalization;
using System.Net;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Integrations;

/// <summary>
/// A registration service with the regs.fissi.fi public API: regs.fissi.fi for FIS races (four-digit FIS codex) and
/// regs-youth.fissi.fi for national youth races (a codex of 1–10 letters or digits). Each has its own API key.
/// </summary>
public sealed record FissiService(string Host, bool FisCodex)
{
    public static FissiService Fis { get; } = new("regs.fissi.fi", true);
    public static FissiService Youth { get; } = new("regs-youth.fissi.fi", false);
    /// <summary>A FIS competition is looked up from regs.fissi.fi, any other from regs-youth.fissi.fi.</summary>
    public static FissiService For(CompetitionValues competition)
    {
        ArgumentNullException.ThrowIfNull(competition);
        return competition.RaceType == RaceType.Fis ? Fis : Youth;
    }
    public string Endpoint => $"https://{Host}/public/api/race_athletes.php";
    /// <summary>The codex in the service's form (a FIS codex padded to four digits), or null when it is not one.</summary>
    public string? Codex(string? value)
    {
        var text = value?.Trim();
        if (FisCodex) { return text is { Length: > 0 and <= 4 } && text.All(char.IsAsciiDigit) ? text.PadLeft(4, '0') : null; }
        return text is { Length: > 0 and <= 10 } && text.All(char.IsAsciiLetterOrDigit) ? text : null;
    }

    /// <summary>
    /// True when the competition is looked for by the codexes of its date: a competition of this service (not FIS) with a blank
    /// codex that tells its discipline and gender, so that a race can be identified as its own.
    /// </summary>
    public bool LooksUpByDay(CompetitionValues competition)
    {
        ArgumentNullException.ThrowIfNull(competition);
        return !FisCodex && string.IsNullOrWhiteSpace(competition.FisCode) && FissiApiClient.Identifiable(competition);
    }

    /// <summary>
    /// <see cref="LooksUpByDay(CompetitionValues)"/> within its series: a day where any competition of the series, of either
    /// service, gives a codex is not guessed, as the others of that day are expected to give theirs too.
    /// </summary>
    public bool LooksUpByDay(CompetitionValues competition, IEnumerable<CompetitionValues> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        return LooksUpByDay(competition) && !series.Any(x => x.Date == competition.Date && !string.IsNullOrWhiteSpace(x.FisCode));
    }

    /// <summary>
    /// The regs-youth.fissi.fi codexes tried for a competition without one: the organizer numbers the races of a day
    /// YYYYMMDDXX, from 00 or 01 depending on the organizer, so at least one more index than the races of that day is tried.
    /// </summary>
    public static IReadOnlyList<string> DayCodexes(DateOnly date, int racesOfTheDay)
        => Enumerable.Range(0, Math.Clamp(racesOfTheDay, 1, 99) + 1)
            .Select(x => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + x.ToString("D2", CultureInfo.InvariantCulture)).ToArray();
}

/// <summary>
/// Reads the JSON of the public API. A response that is not completely understood is refused: a missing athlete would be
/// proposed for removal from the race.
/// </summary>
public static class FissiApiJson
{
    private const int MaximumAthletes = 1000;
    public static FissiRegistrations ReadRace(ReadOnlyMemory<byte> json) => ReadRace(json, FissiService.Fis);

    public static FissiRegistrations ReadRace(ReadOnlyMemory<byte> json, FissiService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var unreadable = Unreadable(service);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var race = Member(root, "race", JsonValueKind.Object);
            var athletes = Member(root, "athletes", JsonValueKind.Array);
            var codex = service.Codex(Text(race, "codex"));
            if (codex is null
                || !DateOnly.TryParseExact(Text(race, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || athletes.GetArrayLength() > MaximumAthletes
                // The stated count protects against a shortened list.
                || !Member(root, "count", JsonValueKind.Number).TryGetInt32(out var count) || count != athletes.GetArrayLength())
            { throw new DomainValidationException(unreadable); }
            // The location is used only to tell races found without a codex apart; a response without it is still read.
            var location = race.TryGetProperty("location", out _) ? Text(race, "location") ?? string.Empty : string.Empty;
            return new(new FissiRace(codex, date, Discipline(Text(race, "discipline")), Gender(Text(race, "gender")), location),
                athletes.EnumerateArray().Select(ReadAthlete).ToArray());
        }
        // FormatException: a value the reader below refused.
        catch (Exception ex) when (ex is JsonException or FormatException) { throw new DomainValidationException(unreadable); }
    }

    private static string Unreadable(FissiService service)
        => $"The {service.Host} API returned a response that cannot be read completely. Nothing was changed.";

    /// <summary>The error code of an error response, or null when it is not one of the API.</summary>
    public static string? ReadErrorCode(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static FissiAthlete ReadAthlete(JsonElement athlete)
    {
        if (athlete.ValueKind != JsonValueKind.Object) { throw new FormatException(); }
        var name = Text(athlete, "name");
        var code = Text(athlete, "fis_code");
        var yearText = Text(athlete, "birth_year");
        var nation = Text(athlete, "nation")?.ToUpperInvariant();
        int? year = null;
        if (yearText is not null)
        {
            if (yearText.Length != 4 || !int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            { throw new FormatException(); }
            year = value;
        }
        if (name is not { Length: <= 200 } || !name.Any(char.IsLetter) || (code is not null && (code.Length > 20 || !code.All(char.IsAsciiLetterOrDigit)))
            || (nation is not null && (nation.Length != 3 || !nation.All(char.IsAsciiLetterUpper))))
        { throw new FormatException(); }
        // The club came later to the API: a response without it, or a blank club, keeps the saved one.
        var club = athlete.TryGetProperty("club", out _) ? Text(athlete, "club") : null;
        if (club is { Length: > 160 }) { throw new FormatException(); }
        // The athlete's own gender came later to the API (a mixed youth race has men and women); without it the race's is used.
        var gender = athlete.TryGetProperty("gender", out _) ? Gender(Text(athlete, "gender")) : string.Empty;
        return new FissiAthlete(code, name, year, nation, club, gender is "M" or "W" ? gender : string.Empty);
    }

    private static JsonElement Member(JsonElement parent, string name, JsonValueKind kind)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value : throw new FormatException();

    // Every documented field must be there; null and blank mean that the value is not known.
    private static string? Text(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) { throw new FormatException(); }
        var text = value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => throw new FormatException(),
        };
        text = text is null ? null : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string Gender(string? value) => value?.ToUpperInvariant() switch
    {
        "M" or "MEN" or "MALE" or "MIEHET" => "M",
        "W" or "L" or "F" or "WOMEN" or "LADIES" or "FEMALE" or "NAISET" => "W",
        // Mixed is told apart from an unknown gender: a race found without a codex must tell it.
        "A" or "X" or "MIXED" or "MIX" or "SEKA" => "A",
        _ => string.Empty,
    };

    private static string Discipline(string? value) => value?.ToUpperInvariant() switch
    {
        "SL" or "SLALOM" => "SL",
        "GS" or "GIANT SLALOM" => "GS",
        "SG" or "SUPER G" or "SUPER-G" => "SG",
        "DH" or "DOWNHILL" => "DH",
        "AC" or "ALPINE COMBINED" => "AC",
        _ => string.Empty,
    };
}

/// <summary>
/// Reads the registrations of a series' competitions from the public API of a fissi.fi registration service (regs.fissi.fi
/// unless another service is given). The client must not follow redirects: the API key is sent in a header.
/// </summary>
public sealed class FissiApiClient(HttpClient client, string apiKey, FissiService? service = null)
{
    private readonly FissiService _service = service ?? FissiService.Fis;
    private string Host => _service.Host;
    private const int MaximumBytes = 5_000_000;
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Reads the race of every competition by codex and date. Competitions in <paramref name="locked"/> are not looked up.
    /// A youth competition with a blank codex is looked for by the codexes of its date (<see cref="FissiService.DayCodexes"/>);
    /// <paramref name="series"/> gives all competitions of the series, other services included: they count the races of a
    /// day, a codex given by any of them keeps its day from being guessed and its race from being taken by another
    /// competition. Fails as a whole when a race cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<FissiCompetition>> GetAsync(IReadOnlyList<CompetitionDetails> competitions,
        IReadOnlySet<Guid> locked, IReadOnlyList<CompetitionValues>? series = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(competitions); ArgumentNullException.ThrowIfNull(locked);
        // Only a blank codex is looked for by date: a codex that is not valid is reported, not replaced by a guess. A competition
        // that does not tell its discipline and gender cannot be identified and is not looked for.
        var seriesValues = series ?? competitions.Select(x => x.Values).ToArray();
        var dayCompetitions = competitions.Where(x => _service.LooksUpByDay(x.Values, seriesValues)).ToArray();
        // A codex given in the series is that competition's race, wherever its date is now: it is never another's guess.
        var typed = seriesValues.Where(x => !string.IsNullOrWhiteSpace(x.FisCode)).Select(x => x.FisCode!.Trim().ToUpperInvariant()).ToHashSet();
        // Without a key a competition without a codex is skipped; a key that cannot be sent is reported.
        var byDay = !string.IsNullOrWhiteSpace(apiKey) && dayCompetitions.Any(x => !locked.Contains(x.Id));
        // A series whose competitions have no codex of this service needs no key.
        if (byDay || competitions.Any(x => !locked.Contains(x.Id) && _service.Codex(x.Values.FisCode) is not null))
        {
            if (string.IsNullOrWhiteSpace(apiKey)) { throw new DomainValidationException($"Save the {Host} API key in Settings → API keys first."); }
            if (!apiKey.All(x => x is > ' ' and <= '~'))
            { throw new DomainValidationException($"The {Host} API key has characters that cannot be sent. Check Settings → API keys."); }
        }
        var found = new List<FissiCompetition?>();
        foreach (var competition in competitions)
        {
            var codex = _service.Codex(competition.Values.FisCode);
            found.Add(codex is null
                ? byDay && !locked.Contains(competition.Id) && dayCompetitions.Contains(competition) ? null
                    : new(competition.Id, competition.Values.FisCode, locked.Contains(competition.Id) ? FissiRaceStatus.StartListSaved : FissiRaceStatus.NoCodex)
                : locked.Contains(competition.Id) ? new(competition.Id, codex, FissiRaceStatus.StartListSaved)
                : await FindAsync(competition, codex, ct));
        }
        foreach (var day in competitions.Where((_, i) => found[i] is null).Select(x => x.Values.Date).Distinct().ToArray())
        {
            var races = new List<FissiRegistrations>();
            var count = Math.Max(seriesValues.Count(x => x.Date == day), competitions.Count(x => x.Values.Date == day));
            // The service may have more races that day than the series: the numbering is followed on while it goes on, so a
            // race beyond the series' count is seen too (and makes a match uncertain) rather than missed. A race hidden behind a
            // longer gap may still be missed, so a race found this way removes no entries.
            var codexes = FissiService.DayCodexes(day, 99);
            var minimum = FissiService.DayCodexes(day, count).Count;
            // One missing number (a race moved to another day) does not end the search; two in a row do.
            var misses = 0;
            for (var index = 0; index < codexes.Count && (index < minimum || misses < 2); index++)
            {
                var codex = codexes[index];
                if (typed.Contains(codex.ToUpperInvariant())) { misses = 0; continue; }
                var race = await GetRaceAsync(codex, day, ct);
                misses = race is null ? misses + 1 : 0;
                if (race is not null && race.Race.Date == day) { races.Add(race); }
            }
            // A race is used only when it is the one race of the day that could be the competition's, it is identified (its
            // discipline, gender and place are the competition's), and no other competition of the day, a locked one or one
            // without a gender included, could be the same race.
            // The rivals come from the whole series: one that was not asked for (a saved start list) could be the race too.
            var rivals = seriesValues.Where(x => x.Date == day && FissiService.For(x) == _service).ToArray();
            for (var i = 0; i < competitions.Count; i++)
            {
                if (found[i] is not null || competitions[i].Values.Date != day) { continue; }
                var possible = races.Where(x => PossibleRace(competitions[i].Values, x.Race)).ToArray();
                var race = possible.Length == 1 && IdentifiedRace(competitions[i].Values, possible[0].Race)
                    && rivals.Count(x => PossibleRace(x, possible[0].Race)) == 1 ? possible[0] : null;
                found[i] = race is not null
                    ? new(competitions[i].Id, race.Race.Codex, race.Athletes.Count == 0 ? FissiRaceStatus.NoneRegistered : FissiRaceStatus.Ready, race, FoundByDay: true)
                    : new(competitions[i].Id, null, possible.Length == 0 ? FissiRaceStatus.NotFound : FissiRaceStatus.SeveralMatches);
            }
        }
        // One registration list cannot belong to two competitions.
        // A youth codex may be written in another case; the service matches it either way.
        var all = found.Select(x => x!).ToArray();
        var shared = all.Where(x => x.Registrations is not null)
            .GroupBy(x => (Codex: x.Registrations!.Race.Codex.ToUpperInvariant(), x.Registrations.Race.Date)).Where(x => x.Count() > 1)
            .SelectMany(x => x).Select(x => x.CompetitionId).ToHashSet();
        return all.Select(x => shared.Contains(x.CompetitionId) ? x with { Status = FissiRaceStatus.SeveralMatches, Registrations = null } : x).ToArray();
    }

    private async Task<FissiCompetition> FindAsync(CompetitionDetails competition, string codex, CancellationToken ct)
    {
        var values = competition.Values;
        // Without a date the API gives the newest race of the codex: a race moved to another day is found too.
        var found = await GetRaceAsync(codex, values.Date, ct) ?? await GetRaceAsync(codex, null, ct);
        // FIS uses the same codexes again every season.
        if (found is null || FisSeason.FromDate(found.Race.Date) != FisSeason.FromDate(values.Date))
        { return new(competition.Id, codex, FissiRaceStatus.NotFound); }
        if (!SameRace(values, found.Race)) { return new(competition.Id, codex, FissiRaceStatus.RaceDiffers); }
        return new(competition.Id, codex, found.Athletes.Count == 0 ? FissiRaceStatus.NoneRegistered
            : found.Race.Date == values.Date ? FissiRaceStatus.Ready : FissiRaceStatus.DateDiffers, found);
    }

    // A race found without a codex must tell its discipline and gender, and both must be told by the competition and be
    // its own: a mixed race is the race only of a mixed competition, and a competition of another discipline has none.
    // A race at another place is not the competition's race when both tell the place.
    private static bool IdentifiedRace(CompetitionValues competition, FissiRace race)
    {
        return Identifiable(competition) && race.Discipline == DisciplineCode(competition.Discipline) && race.Gender == GenderCode(competition)
            && SamePlace(competition, race);
    }

    // A competition could be the race when nothing it tells disagrees: an unknown gender or discipline does not rule it out.
    private static bool PossibleRace(CompetitionValues competition, FissiRace race)
        => (DisciplineCode(competition.Discipline) is not { Length: > 0 } discipline || race.Discipline.Length == 0 || race.Discipline == discipline)
            && SamePlace(competition, race) && (GenderCode(competition) is not { } gender || race.Gender.Length == 0 || gender == race.Gender);

    // Places are compared whole, ignoring case and spacing (Lahti is not Lapinlahti), and only when both tell them.
    private static bool SamePlace(CompetitionValues competition, FissiRace race)
    {
        static string Normal(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        var place = Normal(competition.Calendar?.Location);
        var other = Normal(race.Location);
        return place.Length == 0 || other.Length == 0 || place == other;
    }

    internal static bool Identifiable(CompetitionValues competition)
        => DisciplineCode(competition.Discipline).Length > 0 && GenderCode(competition) is not null;

    private static string? GenderCode(CompetitionValues competition) => competition.Calendar?.Gender?.Trim().ToUpperInvariant() switch
    {
        "M" => "M", "W" or "L" => "W", "A" => "A", _ => null,
    };

    private static string DisciplineCode(Discipline discipline) => discipline switch
    {
        Discipline.Slalom => "SL", Discipline.GiantSlalom => "GS", Discipline.SuperG => "SG",
        Discipline.Downhill => "DH", Discipline.AlpineCombined => "AC", _ => string.Empty,
    };

    // Compared only when both sides tell it.
    private static bool SameRace(CompetitionValues competition, FissiRace race)
    {
        // A mixed race is not a men's or women's competition's race, nor the other way round.
        var gender = GenderCode(competition);
        var discipline = DisciplineCode(competition.Discipline);
        return (gender is null || race.Gender.Length == 0 || gender == race.Gender)
            && (discipline.Length == 0 || race.Discipline.Length == 0 || race.Discipline == discipline);
    }

    // Null: the API knows no such race.
    private async Task<FissiRegistrations?> GetRaceAsync(string codex, DateOnly? date, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(s_requestTimeout);
        var query = date is { } day ? $"?codex={codex}&date={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : $"?codex={codex}";
        using var request = new HttpRequestMessage(HttpMethod.Get, _service.Endpoint + query); // a codex is letters and digits only
        request.Headers.Accept.ParseAdd("application/json");
        if (!request.Headers.TryAddWithoutValidation("X-API-Key", apiKey))
        { throw new DomainValidationException($"The {Host} API key cannot be sent. Check Settings → API keys."); }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new DomainValidationException($"{Host} rejected the API key. Check Settings → API keys. Nothing was changed.");
            case HttpStatusCode.TooManyRequests:
                var wait = response.Headers.RetryAfter?.Delta is { } delta
                    ? $" Try again in {Math.Max(1, (long)Math.Ceiling(delta.TotalSeconds)).ToString(CultureInfo.InvariantCulture)} s." : " Try again later.";
                throw new DomainValidationException($"The {Host} request limit is reached. Nothing was changed." + wait);
            case HttpStatusCode.OK or HttpStatusCode.NotFound: break;
            default: throw new DomainValidationException($"{Host} lookup failed (HTTP {(int)response.StatusCode}). Nothing was changed.");
        }
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream(); var buffer = new byte[81920]; int count;
        while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (output.Length + count > MaximumBytes) { throw new DomainValidationException($"The {Host} response is unexpectedly large. Nothing was changed."); }
            await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
        }
        var json = output.GetBuffer().AsMemory(0, (int)output.Length);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Only the API's own answer means an unknown race; a missing page is a failure.
            return FissiApiJson.ReadErrorCode(json) == "race_not_found" ? null
                : throw new DomainValidationException($"The {Host} API was not found (HTTP 404). Nothing was changed.");
        }
        var found = FissiApiJson.ReadRace(json, _service);
        return string.Equals(found.Race.Codex, codex, StringComparison.OrdinalIgnoreCase) ? found
            : throw new DomainValidationException($"{Host} returned another codex than {codex}. Nothing was changed.");
    }
}
