using System.Globalization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>What the update found and proposes for one competition.</summary>
public sealed record FissiRaceOutcome(Guid CompetitionId, string ShortLabel, string? Codex, DateOnly? Date, int? Registered,
    int New, int Added, int Removed, FissiRaceStatus Status)
{
    public string StatusText => Status switch
    {
        FissiRaceStatus.Ready => Added + Removed > 0 ? "Review and save" : "Up to date",
        FissiRaceStatus.DateDiffers => "Date differs from the competition, check the race",
        FissiRaceStatus.NoneRegistered => "None registered",
        FissiRaceStatus.NoCodex => "No codex",
        FissiRaceStatus.NotFound => "Not found",
        FissiRaceStatus.RaceDiffers => "Gender or discipline differs",
        FissiRaceStatus.SeveralMatches => "Several matches",
        FissiRaceStatus.StartListSaved => "Start list saved, not updated",
        _ => Status.ToString(),
    };
}

/// <summary>
/// The changes the registrations propose to a series: new competitors, changed details, entries and removed entries.
/// They are staged for the operator's review; nothing here writes.
/// </summary>
public sealed record FissiRegistrationPlan(IReadOnlyList<ImportReviewItem> Rows, IReadOnlyList<FissiRaceOutcome> Races,
    IReadOnlyList<string> Warnings)
{
    // As in the registration grid, only a new or changed code takes points from the loaded list.
    // An unchanged code keeps all of its saved points, including a manually entered general value.
    public DeskBatch ToBatch(CompetitorDeskDetails desk, FisPointsList? list)
    {
        ArgumentNullException.ThrowIfNull(desk);
        var rows = Rows.Select(row =>
        {
            if (list is null || row.Values.FederationCode is not { } code || !row.IsNew && !row.ChangedFields.Contains("Code"))
            { return new DeskBatchRow(row.CompetitorId, row.Values, row.Entries); }
            list.Athletes.TryGetValue(code, out var athlete);
            return new DeskBatchRow(row.CompetitorId, row.Values, row.Entries, CompetitorFisPoints.FromList(list.ListCode, athlete?.Points), true);
        }).ToArray();
        return new(desk.SeriesId, desk.Revision, rows, [], list is not null && rows.Any(x => x.FisPointsSpecified) ? [list.Info] : []);
    }

    /// <param name="series">The open series with its competitions.</param>
    /// <param name="desk">The saved competitors and entries of the series.</param>
    /// <param name="registrations">The registrations found for the competitions.</param>
    /// <param name="lockedCompetitions">Competitions with a saved start list: their entries stay as they are.</param>
    /// <param name="lockedCompetitors">Competitors on a saved start list: their details stay as they are, because a
    /// later run requires the details of Run 1.</param>
    /// <param name="fisAthletes">The loaded FIS points list, used only to split a name written in capitals.</param>
    public static FissiRegistrationPlan Build(SeriesDetails series, CompetitorDeskDetails desk,
        IReadOnlyList<FissiCompetition> registrations, IReadOnlySet<Guid> lockedCompetitions, IReadOnlySet<Guid> lockedCompetitors,
        IReadOnlyDictionary<string, FisAthlete>? fisAthletes = null)
    {
        ArgumentNullException.ThrowIfNull(series); ArgumentNullException.ThrowIfNull(desk); ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(lockedCompetitions); ArgumentNullException.ThrowIfNull(lockedCompetitors);
        var competitions = series.Competitions.ToDictionary(x => x.Id);
        if (series.Id != desk.SeriesId || registrations.Any(x => !competitions.ContainsKey(x.CompetitionId))) { throw new SeriesConflictException(); }
        // A start list may have been saved while the registrations were read.
        var current = registrations.Select(x => x.Status != FissiRaceStatus.NoCodex && lockedCompetitions.Contains(x.CompetitionId)
            ? x with { Status = FissiRaceStatus.StartListSaved, Registrations = null } : x).ToArray();
        // A competition without registrations removes nobody: its registration may not be open yet.
        var active = current.Where(x => x.Status is FissiRaceStatus.Ready or FissiRaceStatus.DateDiffers && x.Registrations is { Athletes.Count: > 0 }).ToArray();
        var warnings = new List<string>();
        var keepEntries = new HashSet<Guid>();
        // Registrations of competitions identified by their codex come first, so their details are the ones used.
        var people = Resolve(Collect(active.OrderBy(x => x.FoundByDay).ToArray(), competitions), desk, warnings, keepEntries);

        var rows = new List<ImportReviewItem>();
        var updates = new Dictionary<Guid, Update>();
        var counts = current.ToDictionary(x => x.CompetitionId, _ => new Counts());
        var entered = desk.Participations.Where(x => x.Participates).Select(x => (x.CompetitorId, x.CompetitionId)).ToHashSet();
        var registered = new HashSet<(Guid CompetitorId, Guid CompetitionId)>();
        foreach (var person in people)
        {
            var before = person.Match?.Values;
            var notes = new List<string>(); // values to check; they never block Save
            var confirm = new List<string>(); // an uncertain match, confirmed with Match checked before Save
            var values = person.Match is { } known && lockedCompetitors.Contains(known.Id) ? known.Values : Values(person, before, fisAthletes, notes);
            // A gender taken from the race must fit the entries the competitor already has, or Save would refuse everything.
            if (person.Match is { } ungendered && before!.Gender is null && values.Gender is { } inferred
                && series.Competitions.FirstOrDefault(x => entered.Contains((ungendered.Id, x.Id))
                    && !CompetitionGenderRule.Allows(x.Values.Calendar?.Gender, inferred)) is { } other)
            {
                values = values with { Gender = null };
                warnings.Add($"{Describe(person.Athlete)} is also entered in {other.Values.ShortLabel}, a competition of the other gender. The gender was not filled in.");
            }
            try { if (!ReferenceEquals(values, before)) { values = values.Validated(series.Values.EndDate.Year); } }
            catch (DomainValidationException ex)
            {
                warnings.Add($"{Describe(person.Athlete)}: {ex.Message} Not updated.");
                if (person.Match is { } kept) { keepEntries.Add(kept.Id); }
                continue;
            }
            // Compared with the site's Code: a competitor whose details are locked keeps the saved one.
            if (before?.FederationCode is { } oldCode && person.Athlete.Code is { } newCode
                && !oldCode.Equals(newCode, StringComparison.OrdinalIgnoreCase))
            { confirm.Add($"Code is {oldCode} here and {newCode} on fissi.fi; confirm this match."); }
            var entries = new List<ImportEntryPatch>();
            foreach (var id in person.Competitions)
            {
                if (person.Match is { } match)
                {
                    registered.Add((match.Id, id));
                    if (entered.Contains((match.Id, id))) { continue; }
                }
                var competition = competitions[id].Values;
                var gender = competition.Calendar?.Gender;
                if (!CompetitionGenderRule.Allows(gender, values.Gender))
                {
                    warnings.Add(CompetitionGenderRule.Violation($"{values.Surname} {values.FirstName}".Trim(), values.Gender!.Value,
                        competition.ShortLabel, CompetitionGenderRule.Required(gender)!.Value) + " The entry was not added.");
                    continue;
                }
                entries.Add(new ImportEntryPatch(id, true, false, null));
                counts[id].Added++;
                if (person.Match is null) { counts[id].New++; }
            }
            if (person.Match is { } existing) { updates.Add(existing.Id, new Update(values, Changes(existing.Values, values), entries, confirm, notes)); }
            else { rows.Add(new ImportReviewItem(rows.Count + 1, null, values, entries, ["NEW"], confirm, true, Notes: notes)); }
        }
        // Entered in the series but no longer registered: the entry is proposed for removal, but never when the code or
        // the name is on the registration list.
        // A race found by its date removes nobody: another race of that day may be the competition's.
        var keptByDay = new HashSet<Guid>();
        foreach (var competitor in desk.Competitors.Where(x => !keepEntries.Contains(x.Id)))
        {
            foreach (var registration in active)
            {
                var id = registration.CompetitionId;
                if (!entered.Contains((competitor.Id, id)) || registered.Contains((competitor.Id, id))) { continue; }
                if (registration.Registrations!.Athletes.Any(x => IsListed(x, competitor.Values)))
                {
                    warnings.Add($"{competitor.Values.Surname} {competitor.Values.FirstName}".Trim()
                        + $": an athlete with the same name or code is registered in {competitions[id].Values.ShortLabel}. The entry was kept; check it.");
                    continue;
                }
                if (registration.FoundByDay) { keptByDay.Add(id); continue; }
                if (!updates.TryGetValue(competitor.Id, out var update)) { updates.Add(competitor.Id, update = new Update(competitor.Values, [], [], [], [])); }
                update.Entries.Add(new ImportEntryPatch(id, false, false, null));
                counts[id].Removed++;
            }
        }
        foreach (var registration in active.Where(x => x.FoundByDay))
        {
            var id = registration.CompetitionId;
            warnings.Add($"{competitions[id].Values.ShortLabel}: race {registration.Codex} was found by its date; check that it is this competition's race."
                + (keptByDay.Contains(id) ? " Entries that are not on it were kept; enter its codex in the competition to remove them." : ""));
        }
        foreach (var competitor in desk.Competitors)
        {
            if (!updates.TryGetValue(competitor.Id, out var update) || update.Changed.Count + update.Entries.Count == 0) { continue; }
            rows.Add(new ImportReviewItem(rows.Count + 1, competitor.Id, update.Values, update.Entries,
                update.Entries.Count > 0 ? [.. update.Changed, "Entry"] : update.Changed, update.Confirm, false, Notes: update.Notes));
        }
        return new FissiRegistrationPlan(rows, current.Select(x => new FissiRaceOutcome(x.CompetitionId, competitions[x.CompetitionId].Values.ShortLabel,
            x.Codex, x.Registrations?.Race.Date, x.Registrations?.Athletes.Count, counts[x.CompetitionId].New, counts[x.CompetitionId].Added,
            counts[x.CompetitionId].Removed, x.Status)).ToArray(), warnings);
    }

    // Repeated: the registrations have this code, or this name and birth year without a code, for different athletes.
    private sealed record Person(FissiAthlete Athlete, List<Guid> Competitions, HashSet<Gender> Genders, CompetitorDetails? Match = null)
    {
        public bool Repeated { get; set; }
        // The athlete's own gender differs from the gender of a men's or women's race they are registered in.
        public bool GenderDiffersFromRace { get; set; }
        public HashSet<Gender> RaceGenders { get; } = [];
        // Every record of the athlete, by competition, and every different identity the registrations gave the code.
        public Dictionary<Guid, FissiAthlete> Seen { get; } = [];
        public List<FissiAthlete> Variants { get; } = [];
    }
    private sealed record Update(CompetitorValues Values, List<string> Changed, List<ImportEntryPatch> Entries, List<string> Confirm,
        List<string> Notes);
    private sealed class Counts { public int New { get; set; } public int Added { get; set; } public int Removed { get; set; } }

    // One person per FIS code, or per name and birth year without a code.
    private static List<Person> Collect(IReadOnlyList<FissiCompetition> active, Dictionary<Guid, CompetitionDetails> competitions)
    {
        var people = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<Person>();
        foreach (var registration in active)
        {
            var gender = CompetitionGenderRule.Required(registration.Registrations!.Race.Gender)
                ?? CompetitionGenderRule.Required(competitions[registration.CompetitionId].Values.Calendar?.Gender);
            foreach (var athlete in registration.Registrations!.Athletes)
            {
                var key = athlete.Code is { } code ? "code:" + code : "name:" + NameKey(athlete.FullName, athlete.BirthYear);
                if (!people.TryGetValue(key, out var person))
                {
                    people.Add(key, person = new Person(athlete, [], []));
                    ordered.Add(person);
                }
                // Listed twice in one race: only the same coded record again is harmless.
                if (!person.Competitions.Contains(registration.CompetitionId))
                { person.Competitions.Add(registration.CompetitionId); person.Seen[registration.CompetitionId] = athlete; }
                else if (athlete.Code is null || athlete != person.Seen[registration.CompetitionId]) { person.Repeated = true; }
                if (!person.Variants.Any(x => x.FullName.Equals(athlete.FullName, StringComparison.OrdinalIgnoreCase) && x.BirthYear == athlete.BirthYear))
                { person.Variants.Add(athlete); }
                // Another race may show the same athlete with another club, never with another name or birth year.
                if (!athlete.FullName.Equals(person.Athlete.FullName, StringComparison.OrdinalIgnoreCase) || athlete.BirthYear != person.Athlete.BirthYear)
                { person.Repeated = true; }
                // Both the gender of a men's or women's race and the athlete's own gender (a mixed race has men and women) count,
                // so a registration that disagrees with another leaves the athlete uncertain.
                if (gender is { } value) { person.Genders.Add(value); person.RaceGenders.Add(value); }
                if (CompetitionGenderRule.Required(athlete.Gender) is { } own)
                {
                    person.Genders.Add(own);
                    if (gender is { } race && race != own) { person.GenderDiffersFromRace = true; }
                }
            }
        }
        return ordered;
    }

    // A person whose match is not certain is left out with a warning, and nobody involved loses an entry.
    private static List<Person> Resolve(List<Person> people, CompetitorDeskDetails desk, List<string> warnings, HashSet<Guid> keepEntries)
    {
        var byCode = desk.Competitors.Where(x => x.Values.FederationCode is not null)
            .ToLookup(x => x.Values.FederationCode!, StringComparer.OrdinalIgnoreCase);
        var byName = desk.Competitors.SelectMany(x => new[]
            {
                (Name: $"{x.Values.FirstName} {x.Values.Surname}".Trim(), Competitor: x),
                (Name: $"{x.Values.Surname} {x.Values.FirstName}".Trim(), Competitor: x),
            }).ToLookup(x => x.Name, x => x.Competitor, StringComparer.OrdinalIgnoreCase);
        // Two people with the same name, by any name a registration gave them, are uncertain unless their birth years differ
        // (a missing year may be either), the same rule as for matching a saved competitor.
        var sameName = new HashSet<Person>(ReferenceEqualityComparer.Instance);
        foreach (var group in people.SelectMany(person => person.Variants.Select(x => (Person: person, Athlete: x)))
            .GroupBy(x => x.Athlete.FullName.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var one in group)
            {
                if (group.Any(other => !ReferenceEquals(other.Person, one.Person)
                    && (one.Athlete.BirthYear is null || other.Athlete.BirthYear is null || one.Athlete.BirthYear == other.Athlete.BirthYear)))
                { sameName.Add(one.Person); }
            }
        }
        var resolved = new List<Person>();
        // Competitors that a person left out could be: they are still claimed by that registration.
        var leftOutClaims = new HashSet<Guid>();
        foreach (var person in people)
        {
            var coded = person.Athlete.Code is { } code ? byCode[code] : [];
            var namesakes = byName[person.Athlete.FullName].DistinctBy(x => x.Id).ToArray();
            var named = person.Athlete.BirthYear is { } year ? namesakes.Where(x => x.Values.BirthYear == year) : [];
            var involved = coded.Concat(named).DistinctBy(x => x.Id).ToArray();
            // The same name with a birth year missing on either side may or may not be the same person.
            var unclear = coded.Any() ? [] : namesakes.Where(x => person.Athlete.BirthYear is null || x.Values.BirthYear is null).ToArray();
            var problem = involved.Length > 1 ? "matches several competitors"
                : person.Repeated || sameName.Contains(person) ? "is registered more than once or with different details"
                : person.GenderDiffersFromRace ? "has a gender on the site that differs from the gender of a race they are registered in"
                : person.RaceGenders.Count > 1 ? "is registered in men's and women's competitions"
                : person.Genders.Count > 1 ? "has different genders on the site in the races they are registered in"
                // A match by name alone to a saved competitor of the other gender may be another person.
                : !coded.Any() && person.Genders.Count == 1 && involved.Length == 1 && involved[0].Values.Gender is { } saved
                    && saved != person.Genders.Single() ? "matches a saved competitor of the other gender by name only"
                : unclear.Length > 0 ? "cannot be matched without the birth year"
                : involved.Length == 0 && person.Athlete is { Code: null, BirthYear: null } ? "has neither a FIS code nor a birth year" : null;
            involved = [.. involved, .. unclear];
            if (problem is null)
            {
                resolved.Add(person with { Match = involved.FirstOrDefault() });
                continue;
            }
            // Every identity the registrations gave this person counts, not only the first one read, and the warning names
            // the saved competitors it keeps.
            var claimed = Claimed(person, involved);
            var also = person.Variants.Skip(1).Select(x => x.FullName).ToArray();
            var others = claimed.Where(x => !involved.Any(y => y.Id == x.Id)).Select(x => $"{x.Values.Surname} {x.Values.FirstName}".Trim()).ToArray();
            warnings.Add($"{Describe(person.Athlete)}{(also.Length > 0 ? $" (also registered as {string.Join(", ", also)})" : "")} {problem}. Not updated."
                + (others.Length > 0 ? $" Kept unchanged: {string.Join(", ", others)}." : ""));
            var claims = claimed.Select(x => x.Id).ToArray();
            keepEntries.UnionWith(claims);
            leftOutClaims.UnionWith(claims);
        }
        // Two registered athletes for one competitor, one of them left out included: neither is certain. A person left out
        // here claims every competitor they could be too, which may leave out others in turn.
        while (resolved.Where(x => x.Match is not null).GroupBy(x => x.Match!.Id)
            .Where(x => x.Count() > 1 || leftOutClaims.Contains(x.Key)).ToArray() is { Length: > 0 } groups)
        {
            foreach (var group in groups)
            {
                foreach (var person in group)
                {
                    warnings.Add($"{Describe(person.Athlete)} matches a competitor that another registered athlete matches too. Not updated.");
                    resolved.Remove(person);
                    var claims = Claimed(person, [person.Match!]).Select(x => x.Id).ToArray();
                    keepEntries.UnionWith(claims);
                    leftOutClaims.UnionWith(claims);
                }
                keepEntries.Add(group.Key);
                leftOutClaims.Add(group.Key);
            }
        }
        return resolved;

        CompetitorDetails[] Claimed(Person person, IEnumerable<CompetitorDetails> involved)
            => involved.Concat(person.Variants.SelectMany(variant => byName[variant.FullName]
                .Where(x => variant.BirthYear is null || x.Values.BirthYear is null || x.Values.BirthYear == variant.BirthYear)))
                .Concat(person.Variants.Where(x => x.Code is not null).SelectMany(x => byCode[x.Code!])).DistinctBy(x => x.Id).ToArray();
    }

    private static CompetitorValues Values(Person person, CompetitorValues? before, IReadOnlyDictionary<string, FisAthlete>? fisAthletes, List<string> notes)
    {
        var athlete = person.Athlete;
        var surname = before?.Surname ?? string.Empty;
        var firstName = before?.FirstName ?? string.Empty;
        // The same name in other capitals or order keeps the saved one.
        if (before is null || !SameName(athlete.FullName, firstName, surname))
        {
            var split = Split(athlete.FullName);
            if (!split.Certain && athlete.Code is { } code && fisAthletes is not null && fisAthletes.TryGetValue(code, out var fis)
                && SameName(athlete.FullName, fis.FirstName, fis.Surname))
            { split = (fis.FirstName, fis.Surname, true); }
            (firstName, surname) = (split.FirstName, split.Surname);
            if (!split.Certain) { notes.Add($"Check the first name and surname of {athlete.FullName}."); }
        }
        return new CompetitorValues(surname, firstName, athlete.BirthYear ?? before?.BirthYear, athlete.Code ?? before?.FederationCode,
            athlete.Nation ?? before?.Nation, athlete.Club ?? before?.Club,
            before?.Gender ?? (person.Genders.Count == 1 ? person.Genders.Single() : null));
    }

    // The site writes "First name SURNAME". Lower-case particles directly before the capitals belong to the surname.
    private static (string FirstName, string Surname, bool Certain) Split(string fullName)
    {
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var start = parts.Length;
        while (start > 0 && IsUpper(parts[start - 1])) { start--; }
        if (start == 0 || start == parts.Length) { return (string.Join(' ', parts[..^1]), parts[^1], false); }
        while (start > 1 && char.IsLower(parts[start - 1][0])) { start--; }
        return (string.Join(' ', parts[..start]), string.Join(' ', parts[start..]), true);
    }

    private static bool IsUpper(string value) => value.Any(char.IsLetter)
        && value.Where(char.IsLetter).All(c => char.ToUpperInvariant(c) == c);

    private static bool IsListed(FissiAthlete athlete, CompetitorValues competitor)
        => (athlete.Code is { } code && code.Equals(competitor.FederationCode, StringComparison.OrdinalIgnoreCase))
            || SameName(athlete.FullName, competitor.FirstName, competitor.Surname);

    private static bool SameName(string fullName, string firstName, string surname)
        => fullName.Equals($"{firstName} {surname}".Trim(), StringComparison.OrdinalIgnoreCase)
            || fullName.Equals($"{surname} {firstName}".Trim(), StringComparison.OrdinalIgnoreCase);

    private static string NameKey(string fullName, int? year) => $"{fullName.Trim()}|{year?.ToString(CultureInfo.InvariantCulture)}";

    private static string Describe(FissiAthlete athlete) => athlete.Code is { } code ? $"{athlete.FullName} ({code})" : athlete.FullName;

    private static List<string> Changes(CompetitorValues before, CompetitorValues next)
    {
        var changed = new List<string>();
        if (before.Surname != next.Surname) { changed.Add("Surname"); }
        if (before.FirstName != next.FirstName) { changed.Add("First name"); }
        if (before.BirthYear != next.BirthYear) { changed.Add("Year"); }
        if (before.Gender != next.Gender) { changed.Add("Gender"); }
        if (before.Nation != next.Nation) { changed.Add("Nation"); }
        if (before.Club != next.Club) { changed.Add("Club"); }
        if (before.FederationCode != next.FederationCode) { changed.Add("Code"); }
        return changed;
    }
}
