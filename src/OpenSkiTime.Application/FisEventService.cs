using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public interface IFisEventService
{
    Task<FisCalendar> CalendarAsync(int season, CancellationToken ct);
    Task ValidateAsync(FisCalendarEvent selected, CancellationToken ct);
    Task<FisCompetitionData> RaceAsync(int season, string codex, DateOnly today, CancellationToken ct);
    Task<IReadOnlyList<FisCourseHomologation>> CoursesAsync(FisCourseFilter filter, CancellationToken ct);
}

public sealed record FisCourseFilter(string Nation, Discipline Discipline, string Gender, DateOnly Date)
{
    public static FisCourseFilter For(CompetitionValues race, SeriesValues series)
    {
        ArgumentNullException.ThrowIfNull(race);
        ArgumentNullException.ThrowIfNull(series);
        return new(race.Calendar?.Nation ?? series.Nation, race.Discipline, race.Calendar?.Gender ?? "", race.Date);
    }

    public static CompetitionValues Apply(CompetitionValues race, FisCourseHomologation course)
    {
        ArgumentNullException.ThrowIfNull(race);
        ArgumentNullException.ThrowIfNull(course);
        return (race with
        {
            CourseName = course.CourseName, HomologationNumber = course.HomologationCode,
            StartAltitudeMeters = course.StartAltitude, FinishAltitudeMeters = course.FinishAltitude,
            VerticalDropMeters = course.VerticalDrop, CourseLengthMeters = course.CourseLength
        }).Validated();
    }
}

public sealed record FisEventPreview(SeriesValues Event, IReadOnlyList<CompetitionValues> Races, long? ExistingRevision)
{
    public static FisEventPreview Prepare(FisCalendarEvent selected, SeriesDetails? series,
        string location, string organizer, string nation)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var existing = series?.Values;
        var values = FisEventPreparation.Series(selected, series is null, existing?.Name ?? "",
            existing?.Location ?? location, existing?.Organizer ?? organizer, existing?.Nation ?? nation).Validated();
        var preview = FisEventPreparation.Preview(selected, series?.Competitions.Select(x => x.Values).ToArray() ?? [], out var ambiguous);
        if (ambiguous) { throw new DomainValidationException("Several competitions match. Check the FIS codices and race IDs first."); }
        return new(values, preview, series?.Revision);
    }
}
