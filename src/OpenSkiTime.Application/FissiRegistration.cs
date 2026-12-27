namespace OpenSkiTime.Application;

public enum FissiRaceStatus
{
    Ready, DateDiffers, NoneRegistered, NoCodex, NotFound, RaceDiffers, SeveralMatches, StartListSaved,
}

/// <summary>A race of regs.fissi.fi. Gender is M, W or A (mixed, as in the FIS calendar); discipline and gender are empty when the service does not tell them.</summary>
/// The location is empty when it is not told.
public sealed record FissiRace(string Codex, DateOnly Date, string Discipline, string Gender, string Location = "");

/// <summary>A registered athlete; the name is one text ("First name SURNAME"). Gender is M or W, or empty when not told.</summary>
public sealed record FissiAthlete(string? Code, string FullName, int? BirthYear, string? Nation, string? Club, string Gender = "");

public sealed record FissiRegistrations(FissiRace Race, IReadOnlyList<FissiAthlete> Athletes);

/// <summary>The registrations found for a competition; they are present only when the race is the one of the competition.</summary>
// FoundByDay: the race was found by the codexes of its date, not by a codex of the competition. It adds entries but removes
// none, because another race of the day may have been missed.
public sealed record FissiCompetition(Guid CompetitionId, string? Codex, FissiRaceStatus Status, FissiRegistrations? Registrations = null,
    bool FoundByDay = false);
