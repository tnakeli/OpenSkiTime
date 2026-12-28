using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

// Both the desk and control use only an exact identity match and prefer points on the draw edition.
public static class LateEntryPoints
{
    public static FisAthlete? VerifiedMatch(CompetitorValues saved, FisPointsList? list)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (saved.FederationCode is not { } code || list?.Athletes.GetValueOrDefault(code) is not { } fis) { return null; }
        return string.Equals(fis.Surname, saved.Surname, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fis.FirstName, saved.FirstName, StringComparison.OrdinalIgnoreCase)
            && fis.BirthYear == saved.BirthYear && fis.Gender == saved.Gender
            && string.Equals(fis.Nation, saved.Nation, StringComparison.OrdinalIgnoreCase) ? fis : null;
    }

    public static (CompetitorFisPoints? Points, FisPointsListInfo? Info, bool FromOffline) Resolve(
        StartListRevision start, CompetitorDeskDetails desk, FisPointsList? list, Guid? competitorId, FisAthlete? athlete)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(desk);
        var isFis = start.Plan.Competition.RaceType == RaceType.Fis;
        decimal? DisciplinePoints(CompetitorFisPoints? points)
            => points?.For(CompetitorFisPoints.DisciplineCode(start.Plan.Competition.Discipline));
        var saved = competitorId is { } id ? desk.FisPointsOf(id) : null;
        var savedInfo = saved is null ? null : desk.PointsList(saved.ListCode);
        if (savedInfo is null || (isFis && saved?.ListCode == CompetitorFisPoints.GeneralListCode))
        { saved = null; savedInfo = null; }
        if (list is not null && athlete is { } fis)
        {
            var points = CompetitorFisPoints.FromList(list.ListCode, fis.Points);
            var info = new FisPointsListInfo(list.ListCode, list.Name, list.ValidFrom, list.ValidTo, list.PenaltyRules);
            if (saved is null || (isFis && DisciplinePoints(points) is not null
                && (DisciplinePoints(saved) is null || (start.Plan.PointsList.IsSameEdition(info.ToSource())
                    && !start.Plan.PointsList.IsSameEdition(savedInfo?.ToSource())))))
            { return (points, info, true); }
        }
        return (saved, savedInfo, false);
    }
}
