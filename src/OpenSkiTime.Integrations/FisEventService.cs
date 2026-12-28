using OpenSkiTime.Application;

namespace OpenSkiTime.Integrations;

/// <summary>Use the desktop's saved credential only when a service call actually starts.</summary>
public sealed class FisEventService(HttpClient http, Func<string?> readKey) : IFisEventService
{
    public Task<FisCalendar> CalendarAsync(int season, CancellationToken ct) =>
        new FisRaceInformationClient(http).GetCalendarAsync(season, readKey() ?? "", ct);

    public Task ValidateAsync(FisCalendarEvent selected, CancellationToken ct) =>
        new FisRaceInformationClient(http).ValidateCalendarEventAsync(selected, readKey() ?? "", ct);

    public Task<FisCompetitionData> RaceAsync(int season, string codex, DateOnly today, CancellationToken ct) =>
        new FisRaceInformationClient(http).GetCompetitionAsync(season, codex, readKey() ?? "", today, ct);

    public Task<IReadOnlyList<FisCourseHomologation>> CoursesAsync(FisCourseFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return new FisCourseClient(http).FindAsync(filter.Nation, filter.Discipline, filter.Gender, filter.Date, readKey(), ct);
    }
}
