using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests;

/// <summary>
/// Most tests do not care who asked for a change. These overloads let them leave it out: the change is then asked for in the
/// application's own views, by the given operator. The application itself must always say it.
/// </summary>
internal static class TestCommand
{
    public static CommandContext New(string operatorName = "Tester", DateTimeOffset? at = null)
        => new(Guid.NewGuid(), ChangeOrigin.Desktop, operatorName, at ?? DateTimeOffset.UtcNow);

    /// <summary>Opens a file as an operator who accepts the upgrade of an earlier version.</summary>
    public static async Task<SeriesDetails> OpenUpgradedAsync(this SeriesWorkspace workspace, string path, CancellationToken ct = default)
    {
        await workspace.UpgradeAsync(path, ct);
        return await workspace.OpenAsync(path, ct);
    }

    public static Task<CompetitionAnnouncement[]> ChangeAnnouncementsAsync(this SeriesWorkspace workspace, Guid competitionId, AnnouncementChange change, CancellationToken ct = default)
        => workspace.ChangeAnnouncementsAsync(competitionId, change, workspace.NewCommand(), ct);
    public static Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(this SeriesWorkspace workspace, AddLateCompetitor request, CancellationToken ct = default)
        => workspace.AddLateCompetitorAsync(request, workspace.NewCommand(), ct);
    public static Task SavePrintProfileAsync(this SeriesWorkspace workspace, EventPrintProfile profile, CancellationToken ct = default)
        => workspace.SavePrintProfileAsync(profile, workspace.NewCommand(), ct);
    public static Task SaveGeneratedPdfAsync(this SeriesWorkspace workspace, GeneratedPdf report, CancellationToken ct = default)
        => workspace.SaveGeneratedPdfAsync(report, workspace.NewCommand(), ct);
    public static Task SetPdfLiveForFileAsync(this SeriesWorkspace workspace, string filePath, string reportId, bool enabled, string? expectedSha256 = null, CancellationToken ct = default)
        => workspace.SetPdfLiveForFileAsync(filePath, reportId, enabled, expectedSha256, workspace.NewCommand(), ct);
    public static Task<CustomPdfInfo> AddCustomPdfForFileAsync(this SeriesWorkspace workspace, string filePath, Guid id, string title, CustomPdfScope scope, Guid? competitionId, string originalFileName, byte[] bytes, DateTimeOffset now, CancellationToken ct = default)
        => workspace.AddCustomPdfForFileAsync(filePath, id, title, scope, competitionId, originalFileName, bytes, now, workspace.NewCommand(), ct);
    public static Task<CustomPdfInfo> RenameCustomPdfForFileAsync(this SeriesWorkspace workspace, string filePath, Guid id, string title, DateTimeOffset now, CancellationToken ct = default)
        => workspace.RenameCustomPdfForFileAsync(filePath, id, title, now, workspace.NewCommand(), ct);
    public static Task<CustomPdfInfo> ReplaceCustomPdfForFileAsync(this SeriesWorkspace workspace, string filePath, Guid id, string originalFileName, byte[] bytes, DateTimeOffset now, CancellationToken ct = default)
        => workspace.ReplaceCustomPdfForFileAsync(filePath, id, originalFileName, bytes, now, workspace.NewCommand(), ct);
    public static Task RemoveCustomPdfForFileAsync(this SeriesWorkspace workspace, string filePath, Guid id, CancellationToken ct = default)
        => workspace.RemoveCustomPdfForFileAsync(filePath, id, workspace.NewCommand(), ct);
    public static Task SaveGeneratedPdfForFileAsync(this SeriesWorkspace workspace, string filePath, GeneratedPdf report, CancellationToken ct = default)
        => workspace.SaveGeneratedPdfForFileAsync(filePath, report, workspace.NewCommand(), ct);
    public static Task SetTrainingAsideAsync(this SeriesWorkspace workspace, Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => workspace.SetTrainingAsideAsync(listId, expectedRevision, workspace.NewCommand() with { Operator = operatorName, At = at }, ct);
    public static Task<ApprovedResult> ApproveResultAsync(this SeriesWorkspace workspace, ApproveResultRequest request, CancellationToken ct = default)
        => workspace.ApproveResultAsync(request, workspace.NewCommand(), ct);
    public static Task<SkiAlpProImportResult> ApplySkiAlpProImportAsync(this SeriesWorkspace workspace, SkiAlpProCommit commit, CancellationToken ct = default)
        => workspace.ApplySkiAlpProImportAsync(commit, workspace.NewCommand(), ct);
    public static Task<long> SaveRaceInformationAsync(this SeriesWorkspace workspace, Guid competitionId, RaceInformation values, long expectedRevision, DateTimeOffset at, CancellationToken ct = default)
        => workspace.SaveRaceInformationAsync(competitionId, values, expectedRevision, workspace.NewCommand() with { At = at }, ct);
    public static Task<long> SaveRaceInformationAsync(this SeriesWorkspace workspace, Guid competitionId, RaceInformation values, long expectedRevision, DateTimeOffset at, bool shareJuryToAllRaces, CancellationToken ct = default)
        => workspace.SaveRaceInformationAsync(competitionId, values, expectedRevision, shareJuryToAllRaces, workspace.NewCommand() with { At = at }, ct);
    public static Task<long> SaveRaceInformationWithForerunnersAsync(this SeriesWorkspace workspace, Guid competitionId, RaceInformation values, long expectedRevision, DateTimeOffset at, Guid listId, IReadOnlyList<TimingForerunner> forerunners, CancellationToken ct = default)
        => workspace.SaveRaceInformationWithForerunnersAsync(competitionId, values, expectedRevision, listId, forerunners, workspace.NewCommand() with { At = at }, ct);
    public static Task<long> SaveRaceInformationWithForerunnersAsync(this SeriesWorkspace workspace, Guid competitionId, RaceInformation values, long expectedRevision, DateTimeOffset at, Guid listId, IReadOnlyList<TimingForerunner> forerunners, bool shareJuryToAllRaces, CancellationToken ct = default)
        => workspace.SaveRaceInformationWithForerunnersAsync(competitionId, values, expectedRevision, listId, forerunners, shareJuryToAllRaces, workspace.NewCommand() with { At = at }, ct);
    public static Task<SeriesDetails> CreateAsync(this SeriesWorkspace workspace, string path, SeriesValues values, IReadOnlyList<CompetitionValues>? competitions = null, CancellationToken ct = default)
        => workspace.CreateAsync(path, values, competitions, null, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> SaveSeriesAsync(this SeriesWorkspace workspace, SeriesValues values, long expectedRevision, CancellationToken ct = default)
        => workspace.SaveSeriesAsync(values, expectedRevision, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> ApplyCalendarAsync(this SeriesWorkspace workspace, SeriesValues values, IReadOnlyList<CompetitionValues> competitions, long expectedRevision, CancellationToken ct = default)
        => workspace.ApplyCalendarAsync(values, competitions, expectedRevision, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this SeriesWorkspace workspace, Guid? id, CompetitionValues values, long expectedRevision, CancellationToken ct = default)
        => workspace.SaveCompetitionAsync(id, values, expectedRevision, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this SeriesWorkspace workspace, Guid? id, CompetitionValues values, long expectedRevision, bool saveCourseToSameDisciplineRaces, CancellationToken ct = default)
        => workspace.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this SeriesWorkspace workspace, Guid? id, CompetitionValues values, long expectedRevision, bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CancellationToken ct = default)
        => workspace.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, saveTdToAllRaces, workspace.NewCommand(), ct);
    public static Task<SeriesDetails> RemoveCompetitionAsync(this SeriesWorkspace workspace, Guid id, long expectedRevision, CancellationToken ct = default)
        => workspace.RemoveCompetitionAsync(id, expectedRevision, workspace.NewCommand(), ct);
    public static Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(this SeriesWorkspace workspace, Guid? id, CompetitorValues values, Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CancellationToken ct = default)
        => workspace.SaveDeskRowAsync(id, values, competitionId, participates, importedBib, expectedRevision, workspace.NewCommand(), ct);
    public static Task<long> RemoveCompetitorAsync(this SeriesWorkspace workspace, Guid id, long expectedRevision, CancellationToken ct = default)
        => workspace.RemoveCompetitorAsync(id, expectedRevision, workspace.NewCommand(), ct);
    public static Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(this SeriesWorkspace workspace, Guid? id, CategoryRuleValues values, long expectedRevision, CancellationToken ct = default)
        => workspace.SaveCategoryRuleAsync(id, values, expectedRevision, workspace.NewCommand(), ct);
    public static Task<long> RemoveCategoryRuleAsync(this SeriesWorkspace workspace, Guid id, long expectedRevision, CancellationToken ct = default)
        => workspace.RemoveCategoryRuleAsync(id, expectedRevision, workspace.NewCommand(), ct);
    public static Task<long> ReplaceCategoryRulesAsync(this SeriesWorkspace workspace, IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CancellationToken ct = default)
        => workspace.ReplaceCategoryRulesAsync(rules, expectedRevision, workspace.NewCommand(), ct);
    public static Task<ImportCommitResult> ApplyImportAsync(this SeriesWorkspace workspace, ImportCommit commit, CancellationToken ct = default)
        => workspace.ApplyImportAsync(commit, workspace.NewCommand(), ct);
    public static Task<DeskBatchResult> ApplyDeskBatchAsync(this SeriesWorkspace workspace, DeskBatch batch, CancellationToken ct = default)
        => workspace.ApplyDeskBatchAsync(batch, workspace.NewCommand(), ct);
    public static Task<StartListDesk> SaveStartListAsync(this SeriesWorkspace workspace, SaveStartList request, CancellationToken ct = default)
        => workspace.SaveStartListAsync(request, workspace.NewCommand(), ct);
    public static Task<StartListDesk> MarkRunStartedAsync(this SeriesWorkspace workspace, Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => workspace.MarkRunStartedAsync(listId, expectedRevision, workspace.NewCommand() with { Operator = operatorName, At = at }, ct);
    public static Task<long> SaveTimingReportAsync(this SeriesWorkspace workspace, TimingReportDraft draft, long expectedSeriesRevision, string operatorName, string reason, DateTimeOffset at, CancellationToken ct = default)
        => workspace.SaveTimingReportAsync(draft, expectedSeriesRevision, reason, workspace.NewCommand() with { Operator = operatorName, At = at }, ct);
    public static Task<long> ApplyTimingReportImportAsync(this SeriesWorkspace workspace, TimingReportDraft draft, long expectedSeriesRevision, string operatorName, string reason, DateTimeOffset at, CancellationToken ct = default)
        => workspace.ApplyTimingReportImportAsync(draft, expectedSeriesRevision, reason, workspace.NewCommand() with { Operator = operatorName, At = at }, ct);
    public static Task<long> SaveTimingReportImagesAsync(this SeriesWorkspace workspace, IReadOnlyList<TimingReportImage> images, long expectedSeriesRevision, CancellationToken ct = default)
        => workspace.SaveTimingReportImagesAsync(images, expectedSeriesRevision, workspace.NewCommand(), ct);
    public static Task<ApprovedTimingReport> ApproveTimingReportAsync(this SeriesWorkspace workspace, ApproveTimingReportRequest request, CancellationToken ct = default)
        => workspace.ApproveTimingReportAsync(request, workspace.NewCommand(), ct);
    public static Task<long> SaveTimingReportSubmissionAsync(this SeriesWorkspace workspace, TimingReportSubmission submission, long expectedSeriesRevision, CancellationToken ct = default)
        => workspace.SaveTimingReportSubmissionAsync(submission, expectedSeriesRevision, workspace.NewCommand(), ct);

    public static Task<ISeriesFileSession> CreateAsync(this ISeriesFileStore files, string filePath, SeriesValues values, IReadOnlyList<CompetitionValues>? competitions = null, CancellationToken ct = default)
        => files.CreateAsync(filePath, values, competitions, null, New(), ct);

    public static Task<SeriesDetails> SaveSeriesAsync(this ISeriesFileSession store, SeriesValues values, long expectedRevision, CancellationToken ct = default)
        => store.SaveSeriesAsync(values, expectedRevision, New(), ct);
    public static Task<SeriesDetails> ApplyCalendarAsync(this ISeriesFileSession store, SeriesValues values, IReadOnlyList<CompetitionValues> competitions, long expectedRevision, CancellationToken ct = default)
        => store.ApplyCalendarAsync(values, competitions, expectedRevision, New(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this ISeriesFileSession store, Guid? id, CompetitionValues values, long expectedRevision, CancellationToken ct = default)
        => store.SaveCompetitionAsync(id, values, expectedRevision, New(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this ISeriesFileSession store, Guid? id, CompetitionValues values, long expectedRevision, bool saveCourseToSameDisciplineRaces, CancellationToken ct = default)
        => store.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, New(), ct);
    public static Task<SeriesDetails> SaveCompetitionAsync(this ISeriesFileSession store, Guid? id, CompetitionValues values, long expectedRevision, bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CancellationToken ct = default)
        => store.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, saveTdToAllRaces, New(), ct);
    public static Task<SeriesDetails> RemoveCompetitionAsync(this ISeriesFileSession store, Guid id, long expectedRevision, CancellationToken ct = default)
        => store.RemoveCompetitionAsync(id, expectedRevision, New(), ct);
    public static Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(this ISeriesFileSession store, Guid? id, CompetitorValues values, Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CancellationToken ct = default)
        => store.SaveDeskRowAsync(id, values, competitionId, participates, importedBib, expectedRevision, New(), ct);
    public static Task<long> RemoveCompetitorAsync(this ISeriesFileSession store, Guid id, long expectedRevision, CancellationToken ct = default)
        => store.RemoveCompetitorAsync(id, expectedRevision, New(), ct);
    public static Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(this ISeriesFileSession store, Guid? id, CategoryRuleValues values, long expectedRevision, CancellationToken ct = default)
        => store.SaveCategoryRuleAsync(id, values, expectedRevision, New(), ct);
    public static Task<long> RemoveCategoryRuleAsync(this ISeriesFileSession store, Guid id, long expectedRevision, CancellationToken ct = default)
        => store.RemoveCategoryRuleAsync(id, expectedRevision, New(), ct);
    public static Task<long> ReplaceCategoryRulesAsync(this ISeriesFileSession store, IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CancellationToken ct = default)
        => store.ReplaceCategoryRulesAsync(rules, expectedRevision, New(), ct);
    public static Task<ImportCommitResult> ApplyImportAsync(this ISeriesFileSession store, ImportCommit commit, CancellationToken ct = default)
        => store.ApplyImportAsync(commit, New(), ct);
    public static Task<DeskBatchResult> ApplyDeskBatchAsync(this ISeriesFileSession store, DeskBatch batch, CancellationToken ct = default)
        => store.ApplyDeskBatchAsync(batch, New(), ct);
    public static Task<StartListDesk> SaveStartListAsync(this ISeriesFileSession store, SaveStartList request, CancellationToken ct = default)
        => store.SaveStartListAsync(request, New(), ct);
    public static Task<StartListDesk> MarkRunStartedAsync(this ISeriesFileSession store, Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => store.MarkRunStartedAsync(listId, expectedRevision, New(operatorName, at), ct);

    public static Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(this ILateEntryStore store, AddLateCompetitor request, LateEntryTimingState? timing, CancellationToken ct = default)
        => store.AddLateCompetitorAsync(request, timing, New(), ct);

    public static Task<long> SaveRaceInformationAsync(this IRaceInformationStore store, Guid competitionId, RaceInformation values, long expectedSeriesRevision, DateTimeOffset at, CancellationToken ct = default)
        => store.SaveRaceInformationAsync(competitionId, values, expectedSeriesRevision, New(at: at), ct);
    public static Task<long> SaveRaceInformationAsync(this IRaceInformationStore store, Guid competitionId, RaceInformation values, long expectedSeriesRevision, DateTimeOffset at, bool shareJuryToAllRaces, CancellationToken ct = default)
        => store.SaveRaceInformationAsync(competitionId, values, expectedSeriesRevision, shareJuryToAllRaces, New(at: at), ct);

    public static Task<ApprovedResult> ApproveResultAsync(this IResultStore store, ApproveResultRequest request, CancellationToken ct = default)
        => store.ApproveResultAsync(request, New(), ct);

    public static Task<SkiAlpProImportResult> ApplySkiAlpProImportAsync(this ISkiAlpProImportStore store, SkiAlpProCommit commit, CancellationToken ct = default)
        => store.ApplySkiAlpProImportAsync(commit, New(), ct);

    public static Task<long> SaveTimingReportAsync(this ITimingReportStore store, TimingReportDraft draft, long expectedSeriesRevision, string operatorName, string reason, DateTimeOffset at, CancellationToken ct = default)
        => store.SaveTimingReportAsync(draft, expectedSeriesRevision, reason, New(operatorName, at), ct);
    public static Task<long> ApplyTimingReportImportAsync(this ITimingReportStore store, TimingReportDraft draft, long expectedSeriesRevision, string operatorName, string reason, DateTimeOffset at, CancellationToken ct = default)
        => store.ApplyTimingReportImportAsync(draft, expectedSeriesRevision, reason, New(operatorName, at), ct);
    public static Task<long> SaveTimingReportImagesAsync(this ITimingReportStore store, IReadOnlyList<TimingReportImage> images, long expectedSeriesRevision, CancellationToken ct = default)
        => store.SaveTimingReportImagesAsync(images, expectedSeriesRevision, New(), ct);
    public static Task<ApprovedTimingReport> ApproveTimingReportAsync(this ITimingReportStore store, ApproveTimingReportRequest request, ITimingDecoderFactory decoders, CancellationToken ct = default)
        => store.ApproveTimingReportAsync(request, decoders, New(), ct);
    public static Task<long> SaveTimingReportSubmissionAsync(this ITimingReportStore store, TimingReportSubmission submission, long expectedSeriesRevision, CancellationToken ct = default)
        => store.SaveTimingReportSubmissionAsync(submission, expectedSeriesRevision, New(), ct);

    public static Task<CompetitionAnnouncement[]> ChangeAnnouncementsAsync(this IAnnouncementStore store, Guid competitionId, AnnouncementChange change, CancellationToken ct)
        => store.ChangeAnnouncementsAsync(competitionId, change, New(), ct);

    public static Task<LiveLedgerState> UpdateLiveLedgerAsync(this ILiveLedgerStore store, LiveLedgerRequest request, CancellationToken ct)
        => store.UpdateLiveLedgerAsync(request, New(), ct);

    public static Task SavePrintProfileAsync(this IPdfFactoryStore store, EventPrintProfile profile, CancellationToken ct = default)
        => store.SavePrintProfileAsync(profile, New(), ct);
    public static Task SetPdfLiveAsync(this IPdfFactoryStore store, string reportId, bool enabled, string? expectedSha256 = null, CancellationToken ct = default)
        => store.SetPdfLiveAsync(reportId, enabled, expectedSha256, New(), ct);
    public static Task SaveGeneratedPdfAsync(this IPdfFactoryStore store, GeneratedPdf report, CancellationToken ct = default)
        => store.SaveGeneratedPdfAsync(report, New(), ct);
    public static Task AddCustomPdfAsync(this IPdfFactoryStore store, CustomPdfInfo info, byte[] bytes, CancellationToken ct = default)
        => store.AddCustomPdfAsync(info, bytes, New(), ct);
    public static Task<CustomPdfInfo> RenameCustomPdfAsync(this IPdfFactoryStore store, Guid id, string title, DateTimeOffset at, CancellationToken ct = default)
        => store.RenameCustomPdfAsync(id, title, at, New(at: at), ct);
    public static Task<CustomPdfInfo> ReplaceCustomPdfAsync(this IPdfFactoryStore store, Guid id, string originalFileName, byte[] bytes, DateTimeOffset at, CancellationToken ct = default)
        => store.ReplaceCustomPdfAsync(id, originalFileName, bytes, at, New(at: at), ct);
    public static Task RemoveCustomPdfAsync(this IPdfFactoryStore store, Guid id, CancellationToken ct = default)
        => store.RemoveCustomPdfAsync(id, New(), ct);

    public static Task SetTrainingAsideAsync(this ITimingStore store, Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => store.SetTrainingAsideAsync(listId, expectedRevision, New(operatorName, at), ct);
    public static Task<TimingAudit> AppendTimingAuditAsync(this ITimingStore store, Guid listId, long expectedVersion, TimingDecision before, TimingDecision after, string operatorName, string reason, DateTimeOffset at, long? reversesId = null, bool startsRun = false, CancellationToken ct = default)
        => store.AppendTimingAuditAsync(listId, expectedVersion, before, after, operatorName, reason, at, New(operatorName, at), reversesId, startsRun, ct);
    public static Task<IReadOnlyList<TimingAudit>> AppendTimingAuditBatchAsync(this ITimingStore store, Guid listId, long expectedVersion, IReadOnlyList<TimingAuditChange> changes, string operatorName, string reason, DateTimeOffset at, bool startsRun = false, CancellationToken ct = default)
        => store.AppendTimingAuditBatchAsync(listId, expectedVersion, changes, operatorName, reason, at, New(operatorName, at), startsRun, ct);

    public static Task CorrectAsync(this TimingWorkspace timing, TimingDecision decision, string operatorName, string reason, CancellationToken ct = default)
        => timing.CorrectAsync(decision, New(operatorName), reason, ct);
    public static Task CorrectAsync(this TimingWorkspace timing, TimingDecision decision, string operatorName, string reason, TimingDecision? expectedBefore, CancellationToken ct = default)
        => timing.CorrectAsync(decision, New(operatorName), reason, expectedBefore, ct);
    public static Task CorrectStatusesAsync(this TimingWorkspace timing, IReadOnlyList<int> bibs, TimingStatus? status, string operatorName, string reason, CancellationToken ct = default)
        => timing.CorrectStatusesAsync(bibs, status, New(operatorName), reason, ct);
    public static Task CorrectStatusesAsync(this TimingWorkspace timing, IReadOnlyList<int> bibs, TimingStatus? status, string operatorName, string reason, DisqualificationDetails? disqualification, CancellationToken ct = default)
        => timing.CorrectStatusesAsync(bibs, status, New(operatorName), reason, disqualification, ct);
    public static Task ClassifyExpectedStarterAsync(this TimingWorkspace timing, int bib, TimingStatus status, string operatorName, string reason, CancellationToken ct = default)
        => timing.ClassifyExpectedStarterAsync(bib, status, New(operatorName), reason, ct);
    public static Task ReturnToStartAsync(this TimingWorkspace timing, int bib, string startKey, string operatorName, CancellationToken ct = default)
        => timing.ReturnToStartAsync(bib, startKey, New(operatorName), ct);
    public static Task MoveToStartAsync(this TimingWorkspace timing, Guid listId, int bib, string? expectedStart, IReadOnlyList<string> expectedAssignedKeys, string operatorName, TimingResult? expectedResult = null, CancellationToken ct = default)
        => timing.MoveToStartAsync(listId, bib, expectedStart, expectedAssignedKeys, New(operatorName), expectedResult, ct);
    public static Task MoveTimestampAsync(this TimingWorkspace timing, Guid listId, int bib, string key, TimingDecision expectedTarget, IReadOnlyList<string> expectedSourceKeys, string operatorName, CancellationToken ct = default)
        => timing.MoveTimestampAsync(listId, bib, key, expectedTarget, expectedSourceKeys, New(operatorName), ct);
    public static Task<string> AddManualTimestampAsync(this TimingWorkspace timing, Guid listId, int channel, string timeOfDay, string operatorName, string reason, CancellationToken ct = default)
        => timing.AddManualTimestampAsync(listId, channel, timeOfDay, New(operatorName), reason, ct);
    public static Task<string> EnterCompetitorTimeAsync(this TimingWorkspace timing, Guid listId, CompetitorTimeEntry entry, string operatorName, string reason, CancellationToken ct = default)
        => timing.EnterCompetitorTimeAsync(listId, entry, New(operatorName), reason, ct);
    public static Task IgnoreTimestampsAsync(this TimingWorkspace timing, Guid listId, long runSelectionVersion, IReadOnlyList<TimestampIgnoreTarget> targets, string operatorName, string reason, CancellationToken ct = default)
        => timing.IgnoreTimestampsAsync(listId, runSelectionVersion, targets, New(operatorName), reason, ct);
    public static Task UndoAsync(this TimingWorkspace timing, long auditId, string operatorName, string reason, CancellationToken ct = default)
        => timing.UndoAsync(auditId, New(operatorName), reason, ct);
    public static Task MoveWaitingAsync(this TimingWorkspace timing, int bib, int direction, string operatorName, CancellationToken ct = default)
        => timing.MoveWaitingAsync(bib, direction, New(operatorName), ct);
    public static Task MoveWaitingToNextAsync(this TimingWorkspace timing, int bib, string operatorName, CancellationToken ct = default)
        => timing.MoveWaitingToNextAsync(bib, New(operatorName), ct);
    public static Task MoveWaitingRelativeAsync(this TimingWorkspace timing, int bib, int targetBib, bool visuallyAbove, string operatorName, CancellationToken ct = default)
        => timing.MoveWaitingRelativeAsync(bib, targetBib, visuallyAbove, New(operatorName), ct);
}
