using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>Build the immutable XML revision from the reviewed results and current race information.</summary>
public static class ResultPreparation
{
    private static FisRaceResult WithCompetition(FisRaceResult race, CompetitionValues competition) =>
        race with { FirstList = race.FirstList with { Plan = race.FirstList.Plan with { Competition = competition } } };

    public static (FisPenaltyListRules Tables, FisPenaltyProfile Profile) Rules(FisRaceResult race,
        CompetitionValues competition, string category, FisPointsList? loaded)
    {
        ArgumentNullException.ThrowIfNull(race);
        ArgumentNullException.ThrowIfNull(competition);
        var pointsSource = race.FirstList.Plan.PointsList;
        var tables = pointsSource.PenaltyRules;
        if (tables is null && loaded is { } list && list.ListCode == pointsSource.Code
            && list.ValidFrom == pointsSource.ValidFrom && list.ValidTo == pointsSource.ValidTo)
        { tables = list.PenaltyRules; }
        if (tables is null)
        { throw new DomainValidationException("Penalty rules are missing from the drawn list. Download that same FIS points list in Competitors and refresh Results."); }
        if (competition.Date < pointsSource.ValidFrom || competition.Date > pointsSource.ValidTo)
        { throw new DomainValidationException("The drawn FIS points list is not valid on race day. Review the draw and points list."); }
        // This calculation algorithm has been reviewed against the 2026/27 edition and also applies to 2025/26.
        if (!tables.IsSupportedSeason) { throw new DomainValidationException(tables.UnsupportedSeasonMessage); }
        var profile = tables.Resolve(competition.Calendar?.Category ?? category,
            competition.Discipline, race.FirstList.Plan.Gender!.Value);
        return (tables, profile);
    }

    public static FisPenaltyResult Calculate(FisRaceResult race, FisPenaltyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(race);
        return FisPenalty.Calculate(profile, race.PenaltyCompetitors);
    }

    public static string FileName(FisRaceResult race, CompetitionValues competition, SeriesValues series)
    {
        ArgumentNullException.ThrowIfNull(race);
        return FisResultXml.FileName(WithCompetition(race, competition), series);
    }

    public static ApproveResultRequest Prepare(SeriesDetails series, CompetitionDetails competition, FisRaceResult race,
        string fingerprint, FisPenaltyResult penalty, RaceInformation information, string approvedBy)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(race);
        ArgumentNullException.ThrowIfNull(penalty);
        ArgumentNullException.ThrowIfNull(information);
        var td = information.Jury.Single(x => x.Function == "TechnicalDelegate").Person;
        var chief = information.Jury.Single(x => x.Function == "ChiefRace").Person;
        var metadata = new FisXmlDetails(information.Category, td, chief,
            information.Runs.Select(x => new FisRunXmlDetails(x.Gates ?? 0, x.TurningGates ?? 0, x.StartTime, x.CourseSetter)).ToArray(), information);
        var xmlRace = WithCompetition(race, competition.Values);
        var xml = FisResultXml.Create(xmlRace, series.Values, penalty, metadata);
        return new(competition.Id, race.FirstList.Id, race.SecondList?.Id, fingerprint, series.Revision, approvedBy,
            FisResultXml.FileName(xmlRace, series.Values), xml, penalty.Calculated, penalty.Applied, information);
    }
}

public sealed partial class SeriesWorkspace
{
    public async Task<string> CommittedResultFingerprintAsync(Guid competitionId, int runCount, CancellationToken ct = default)
    {
        var desk = await ReadStartListsAsync(competitionId, ct);
        var first = desk.Revisions.Where(x => x.Plan.RunNumber == 1).OrderByDescending(x => x.Revision).FirstOrDefault()
            ?? throw new DomainValidationException("Draw Run 1 before preparing results.");
        var second = runCount == 2 ? desk.Revisions.Where(x => x.Plan.RunNumber == 2).OrderByDescending(x => x.Revision).FirstOrDefault() : null;
        return ResultSourceFingerprint.Create(await ReadTimingAsync(first.Id, ct), second is null ? null : await ReadTimingAsync(second.Id, ct));
    }
}
