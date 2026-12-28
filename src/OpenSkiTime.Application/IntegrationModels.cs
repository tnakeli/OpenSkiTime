using System.Globalization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public sealed record FisCalendarEvent(int Id, int Season, string Name, string Location, string Nation,
    string Organizer, DateOnly StartDate, DateOnly EndDate, IReadOnlyList<CompetitionValues> Competitions, bool HasEventName = true)
{
    public int CompetitionCount => Competitions.Count;
    /// <summary>Races FIS has not given a codex yet; the operator enters it in Competitions.</summary>
    public int MissingCodexCount => Competitions.Count(x => x.FisCode is null);
    public string Display => $"{StartDate:dd.MM.yyyy}–{EndDate:dd.MM.yyyy} · {Location} · {Nation} · {Name} · {Competitions.Count} races";
}

/// <summary>The alpine events of one season and the count of calendar races that could not form a competition.</summary>
public sealed record FisCalendar(IReadOnlyList<FisCalendarEvent> Events, int SkippedRaces);

public sealed record FisCompetitionData(FisCompetitionInformation Competition, string? EventName,
    CompetitionTechnicalDelegateInfo? TechnicalDelegate, string Source, string Note);

public sealed record FisCompetitionInformation(int Id, int Codex, int SeasonCode, DateOnly Date,
    string EventCode, string CategoryCode, string? PlaceNationCode, bool IsCancelled,
    string? PlaceName = null, string? GenderCode = null, int EventId = 0);
public sealed record RaceInformationSuggestion(int Run, string Field, string Value)
{
    public string Display => (Run == 0 ? "Race" : $"Run {Run}") + $" · {Field}: {Value}";
}
public sealed record FisInformationPreview(int CompetitionId, string Source,
    IReadOnlyList<RaceInformationSuggestion> Suggestions, string Note);

public sealed record FisCourseHomologation(int HomologationId, string HomologationCode, string CourseName,
    string Place, string OrganisationNationCode, string DisciplineCode, string EventCode, string GenderCode,
    int? StartAltitude, int? FinishAltitude, int? VerticalDrop, int? CourseLength, DateOnly? ValidFrom, DateOnly? ValidTo)
{
    public string Display => $"{Place} · {CourseName} · {HomologationCode} · {GenderLabel} · {StartAltitude}–{FinishAltitude} m · valid {ValidFrom:yyyy-MM-dd}–{ValidTo:yyyy-MM-dd}";
    private string GenderLabel => GenderCode switch { "M" => "Men", "W" or "L" => "Women", "A" => "Men & Women", _ => GenderCode };
}

public sealed record FisTimingDevice(int Id, string Name, string HomologationCode, int? ValidUntilSeason,
    int CompanyId, string CompanyName, int CategoryId, string CategoryName, int? Precision, string? Comment, bool Valid)
{
    public string Display => $"{CompanyName} {Name} · {HomologationCode}"
        + (ValidUntilSeason is { } season ? $" · through {season}" : "") + (Valid ? "" : " · expired");
}

public sealed record WeatherPlace(string Name, decimal Latitude, decimal Longitude, string? Country, string? Admin1, string Timezone)
{
    public string Display => $"{Name}, {Admin1}, {Country} ({Latitude}, {Longitude}) · {Timezone}";
}
public sealed record WeatherHour(DateTime LocalTime, string Timezone, decimal? Temperature, int? WeatherCode,
    string Source, DateTimeOffset RetrievedAt)
{
    public string Conditions => WeatherCode switch { 0 => "Clear", 1 => "Mainly clear", 2 => "Partly cloudy", 3 => "Overcast",
        45 or 48 => "Fog", >= 51 and <= 57 => "Drizzle", >= 61 and <= 67 => "Rain", >= 71 and <= 77 => "Snowfall",
        >= 80 and <= 82 => "Rain showers", 85 or 86 => "Snow showers", >= 95 and <= 99 => "Thunderstorm", _ => "" };
    public string Display => $"{LocalTime:yyyy-MM-dd HH:mm} {Timezone} · {Conditions} · {Temperature?.ToString("0.0", CultureInfo.InvariantCulture)} °C (forecast)";
}

public sealed record FisSubmissionSummary(int Total, int Accepted, int Processed, int Rejected, bool IsComplete);
public sealed record FisSubmissionFile(string FileName, string Status, string? Comments, string? DetectedType = null,
    string? SectorCode = null, int? SeasonCode = null, string? RaceCodex = null, DateTimeOffset? UpdatedAt = null);
// TestMode is true only for a submission created with testMode=true; FIS leaves the field out (or null) for a real one.
public sealed record FisSubmission(Guid Uuid, bool? TestMode, string Outcome, string? Message,
    FisSubmissionSummary Summary, FisSubmissionFile[] Files)
{
    public bool IsTest => TestMode == true;
}
public sealed record FisSubmissionResponse(FisSubmission Submission, string ResponseText);
public sealed record ApprovedFisXmlArtifact(Guid ApprovalId, string FileName, byte[] Xml);

/// <summary>What kind of failure FIS or the network reported; the desktop turns this into an actionable message.</summary>
public enum FisSubmissionFailure { Other, Unauthorized, Forbidden, Validation, NotFound, RateLimited, Duplicate, Server, Unsupported }

public sealed class FisSubmissionException(string message, string responseText, bool uploadMayHaveCompleted = false,
    FisSubmissionFailure kind = FisSubmissionFailure.Other, Guid? existingUuid = null, IReadOnlyList<string>? details = null)
    : IOException(message)
{
    public string ResponseText { get; } = responseText;
    public bool UploadMayHaveCompleted { get; } = uploadMayHaveCompleted;
    public FisSubmissionFailure Kind { get; } = kind;
    /// <summary>The submission FIS already holds when an identical upload was refused as a duplicate.</summary>
    public Guid? ExistingUuid { get; } = existingUuid;
    /// <summary>Validation messages FIS returned, one per problem.</summary>
    public IReadOnlyList<string> Details { get; } = details ?? [];
}
