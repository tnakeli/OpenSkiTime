using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>Build the immutable XML revision from the reviewed results and current race information.</summary>
public static class ResultPreparation
{
    private static FisRaceResult WithCompetition(FisRaceResult race, CompetitionValues competition) =>
        race with { FirstList = race.FirstList with { Plan = race.FirstList.Plan with { Competition = competition } } };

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

    public async Task<bool> UsesSimulatedTimingAsync(ApprovedResult approval, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var listIds = approval.SecondListId is { } second ? new[] { approval.FirstListId, second } : [approval.FirstListId];
        foreach (var id in listIds)
        { if (TimingReplay.UsesTraining(await ReadTimingAsync(id, ct))) { return true; } }
        return false;
    }
}
