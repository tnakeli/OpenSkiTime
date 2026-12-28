using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>The larger parts of a race, read only when they are asked for.</summary>
[Flags]
public enum RaceParts
{
    None = 0,
    /// <summary>The received input and the operator's decisions of the current start list of every run.</summary>
    Timing = 1,
    /// <summary>The input of the B clock and the hand clocks for the same runs. Needs <see cref="Timing"/>.</summary>
    SupportingClocks = 2,
    /// <summary>Saved result files, the timing report and its files, and the PDF settings.</summary>
    Reports = 4,
    Announcements = 8
}

public sealed record TimingReportFile(ApprovedTimingReport File, TimingReportSubmission? Submission);

public sealed record ListedRun(Guid CompetitionId, int Number, Guid ListId, int Revision);
public sealed record StartPlace(Guid ListId, int Position, int Bib);

/// <summary>One consistent view of the desk, current lists and, when requested, one competitor's places.</summary>
public sealed record SeriesOverview(SeriesDetails Series, CompetitorDeskDetails Desk, IReadOnlyList<ListedRun> Runs,
    IReadOnlyList<StartPlace> Places, PdfFactorySettings? PdfSettings);

/// <summary>
/// What is saved about one race, read from the event file at one moment. Timing decisions leave the series revision as it
/// is, so parts read one after another could belong to different moments without anybody noticing.
/// </summary>
public sealed record RaceSnapshot(string FilePath, SeriesDetails Series, CompetitionDetails Competition, CompetitorDeskDetails Desk,
    StartListDesk StartLists, SavedRaceInformation? SavedInformation)
{
    /// <summary>The timing of the current start list of each run, in the order of <see cref="CurrentLists"/>.</summary>
    public IReadOnlyList<TimingReplayData> Timing { get; init; } = [];
    public IReadOnlyList<AuxiliaryTimingData> SupportingClocks { get; init; } = [];
    public IReadOnlyList<ApprovedResult> ResultFiles { get; init; } = [];
    public SavedTimingReport? TimingReport { get; init; }
    public IReadOnlyList<TimingReportFile> TimingReportFiles { get; init; } = [];
    public IReadOnlyList<CompetitionAnnouncement> Announcements { get; init; } = [];
    public IReadOnlySet<Guid> ActiveCaptureIds { get; init; } = new HashSet<Guid>();
    public PdfFactorySettings PdfSettings { get; init; } = new(new(), []);

    /// <summary>The race information as it is used: with the present course of the race, and empty when none is saved.</summary>
    public RaceInformation Information => SavedInformation?.Values.WithCompetitionCourse(Competition.Values) ?? RaceInformation.Empty(Competition.Values);

    /// <summary>The latest revision of every start list, by gender and run.</summary>
    public IReadOnlyList<StartListRevision> CurrentLists => Current(StartLists);

    public static IReadOnlyList<StartListRevision> Current(StartListDesk desk)
    {
        ArgumentNullException.ThrowIfNull(desk);
        return desk.Revisions.GroupBy(x => (x.Plan.Gender, x.Plan.RunNumber)).Select(x => x.MaxBy(y => y.Revision)!)
            .OrderBy(x => x.Plan.Gender).ThenBy(x => x.Plan.RunNumber).ToArray();
    }
}

public interface IRaceSnapshotStore
{
    Task<SeriesDetails> ReadRaceIndexAsync(CancellationToken ct);
    Task<SeriesOverview> ReadOverviewAsync(Guid? competitorId, bool includePdfSettings, CancellationToken ct);
    /// <summary>Changes nothing. Fails when the race no longer exists.</summary>
    Task<RaceSnapshot> ReadRaceAsync(Guid competitionId, RaceParts parts, CancellationToken ct = default);
}

public sealed partial class SeriesWorkspace
{
    public Task<SeriesDetails> ReadRaceIndexAsync(CancellationToken ct = default)
        => WithSessionAsync(s => (s as IRaceSnapshotStore ?? throw new SeriesFileException("Reading the race index is unavailable."))
            .ReadRaceIndexAsync(ct), ct);

    public Task<SeriesOverview> ReadOverviewAsync(Guid? competitorId = null, bool includePdfSettings = false, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IRaceSnapshotStore ?? throw new SeriesFileException("Reading the event overview is unavailable."))
            .ReadOverviewAsync(competitorId, includePdfSettings, ct), ct);

    public Task<RaceSnapshot> ReadRaceAsync(Guid competitionId, RaceParts parts, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IRaceSnapshotStore ?? throw new SeriesFileException("Reading a whole race is unavailable."))
            .ReadRaceAsync(competitionId, parts, ct), ct);
}
