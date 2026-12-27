using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public interface ISeriesFileStore
{
    Task<ISeriesFileSession> CreateAsync(string filePath, SeriesValues values,
        IReadOnlyList<CompetitionValues>? competitions = null, CancellationToken ct = default);
    Task<ISeriesFileSession> OpenAsync(string filePath, CancellationToken ct = default);
}

/// <summary>
/// A session that decodes stored device input but was created without decoders. The workspace hands it its own decoder
/// factory so every write path validates later-run start lists with the shared order comparison.
/// </summary>
public interface IInputDecoderConsumer
{
    void UseInputDecoders(ITimingDecoderFactory decoders);
}

public interface ISeriesFileSession : IAsyncDisposable
{
    string FilePath { get; }
    Task<SeriesDetails> ReadAsync(CancellationToken ct = default);
    Task<SeriesDetails> SaveSeriesAsync(SeriesValues values, long expectedRevision, CancellationToken ct = default);
    Task<SeriesDetails> ApplyCalendarAsync(SeriesValues values, IReadOnlyList<CompetitionValues> competitions,
        long expectedRevision, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CancellationToken ct = default);
    Task<SeriesDetails> RemoveCompetitionAsync(Guid id, long expectedRevision, CancellationToken ct = default);
    Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(CancellationToken ct = default);
    Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(Guid? id, CompetitorValues values,
        Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CancellationToken ct = default);
    Task<long> RemoveCompetitorAsync(Guid id, long expectedRevision, CancellationToken ct = default);
    Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(Guid? id, CategoryRuleValues values,
        long expectedRevision, CancellationToken ct = default);
    Task<long> RemoveCategoryRuleAsync(Guid id, long expectedRevision, CancellationToken ct = default);
    Task<long> ReplaceCategoryRulesAsync(IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CancellationToken ct = default);
    Task<ImportCommitResult> ApplyImportAsync(ImportCommit commit, CancellationToken ct = default);
    Task<DeskBatchResult> ApplyDeskBatchAsync(DeskBatch batch, CancellationToken ct = default);
    Task BackupAsync(string destinationPath, CancellationToken ct = default);
    Task<StartListDesk> ReadStartListsAsync(Guid competitionId, CancellationToken ct = default);
    Task<StartListDesk> SaveStartListAsync(SaveStartList request, CancellationToken ct = default);
    Task<StartListDesk> MarkRunStartedAsync(Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default);
}

public sealed class SeriesFileException(string message, Exception? inner = null) : Exception(message, inner);
public sealed class SeriesConflictException() : Exception("The series changed since it was displayed. Reopen it and review the latest data.");

public sealed partial class SeriesWorkspace(ISeriesFileStore store, ITimingDecoderFactory? timingDecoders = null, RaceEnvironment? environment = null) : IAsyncDisposable
{
    /// <summary>Where the present time, new identities and draw seeds of the race come from.</summary>
    public RaceEnvironment Environment { get; } = environment ?? RaceEnvironment.System;
    private readonly OrderedGate _gate = new(GateLevel.Series);
    private ISeriesFileSession? _session;
    /// <summary>What the open file holds and who works with it: shared by the views, timing and Live.</summary>
    public RaceSession Session { get; } = new((environment ?? RaceEnvironment.System).AccountName);
    public TimingWorkspace? Timing { get => Session.Timing; private set => Session.Timing = value; }
    public AuxiliaryTimingWorkspace? Auxiliary { get; private set; }

    public Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(Guid listId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IAuxiliaryTimingStore ?? throw new SeriesFileException("Auxiliary timing storage is unavailable.")).ReadAuxiliaryTimingAsync(listId, ct), ct);

    private async Task DisposeCaptureWorkspacesAsync()
    {
        // Request both drains even if one needs operator recovery; do not dispose either workspace until both succeed.
        await Task.WhenAll(Timing?.StopAsync() ?? Task.CompletedTask, Auxiliary?.StopAllAsync() ?? Task.CompletedTask);
        if (Timing is not null) { await Timing.DisposeAsync(); Timing = null; }
        if (Auxiliary is not null) { await Auxiliary.DisposeAsync(); Auxiliary = null; }
    }

    public Task<TimingReplayData> ReadTimingAsync(Guid listId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as ITimingStore ?? throw new SeriesFileException("Timing storage is unavailable.")).ReadTimingAsync(listId, ct), ct);
    public Task SetTrainingAsideAsync(Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, async s =>
        {
            await (s as ITimingStore ?? throw new SeriesFileException("Timing storage is unavailable.")).SetTrainingAsideAsync(listId, expectedRevision, operatorName, at, ct);
            return true;
        }, ct);
    public Task<IReadOnlyList<ApprovedResult>> ReadApprovedResultsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IResultStore ?? throw new SeriesFileException("Result storage is unavailable.")).ReadApprovedResultsAsync(competitionId, ct), ct);
    public Task<ApprovedResult> ApproveResultAsync(ApproveResultRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(request.ExpectedSeriesRevision,
            s => (s as IResultStore ?? throw new SeriesFileException("Result storage is unavailable.")).ApproveResultAsync(request, ct), ct);
    }
    public Task<SkiAlpProReplacement> ReadSkiAlpProReplacementAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as ISkiAlpProImportStore ?? throw new SeriesFileException("Test import is unavailable.")).ReadSkiAlpProReplacementAsync(competitionId, ct), ct);
    public Task<SkiAlpProImportResult> ApplySkiAlpProImportAsync(SkiAlpProCommit commit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        // It replaces so much that the file must be opened again. Until then the known series stays the old one, so that a save
        // from a view that still shows the data from before the import is a conflict.
        return WithSessionAsync(s => (s as ISkiAlpProImportStore ?? throw new SeriesFileException("Test import is unavailable."))
            .ApplySkiAlpProImportAsync(commit, ct), ct);
    }
    public string? FilePath => _session?.FilePath;

    // The open series as a copy source: its races with their saved race information.
    public Task<SeriesCopySource> ReadOpenCopySourceAsync(CancellationToken ct = default) => WithSessionAsync(async session =>
    {
        var series = await session.ReadAsync(ct);
        var information = session as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.");
        var races = new List<CopySourceRace>();
        foreach (var competition in series.Competitions)
        {
            var saved = await information.ReadRaceInformationAsync(competition.Id, ct);
            races.Add(new(competition, (saved?.Values ?? RaceInformation.Empty(competition.Values)).WithCompetitionCourse(competition.Values)));
        }
        var desk = await session.ReadCompetitorDeskAsync(ct);
        return new SeriesCopySource(session.FilePath, series.Values.Name, races, desk.Categories.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray());
    }, ct);

    // Another event series file as a copy source. The file is never changed (see ISeriesCopySourceReader).
    public Task<SeriesCopySource> ReadCopySourceAsync(string filePath, CancellationToken ct = default)
        => (store as ISeriesCopySourceReader ?? throw new SeriesFileException("Copying from another event file is unavailable."))
            .ReadCopySourceAsync(filePath, ct);
    public bool IsOpen => _session is not null;
    public Task<SavedRaceInformation?> ReadRaceInformationAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.")).ReadRaceInformationAsync(competitionId, ct), ct);
    public Task<long> SaveRaceInformationAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        DateTimeOffset at, CancellationToken ct = default)
        => SaveRaceInformationAsync(competitionId, values, expectedRevision, at, shareJuryToAllRaces: false, ct);
    public Task<long> SaveRaceInformationAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        DateTimeOffset at, bool shareJuryToAllRaces, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => (s as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.")).SaveRaceInformationAsync(competitionId, values, expectedRevision, at, shareJuryToAllRaces, ct), ct);

    public Task<long> SaveRaceInformationWithForerunnersAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        DateTimeOffset at, Guid listId, IReadOnlyList<TimingForerunner> forerunners, CancellationToken ct = default)
        => SaveRaceInformationWithForerunnersAsync(competitionId, values, expectedRevision, at, listId, forerunners, shareJuryToAllRaces: false, ct);

    public Task<long> SaveRaceInformationWithForerunnersAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        DateTimeOffset at, Guid listId, IReadOnlyList<TimingForerunner> forerunners, bool shareJuryToAllRaces, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, async session =>
        {
            // Take the series gate before the timing state gate, as for late entries and series close.
            var timing = Timing ?? throw new SeriesFileException("Timing is unavailable in this workspace.");
            var raceInformation = session as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.");
            long revision = 0;
            await timing.SetForerunnersAsync(listId, forerunners, async token =>
                revision = await raceInformation.SaveRaceInformationAsync(competitionId, values, expectedRevision, at, shareJuryToAllRaces, token), ct);
            return revision;
        }, ct);

    public async Task<SeriesDetails> CreateAsync(string path, SeriesValues values,
        IReadOnlyList<CompetitionValues>? competitions = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var replacement = await store.CreateAsync(path, values, competitions, ct);
            Equip(replacement);
            return await SwitchAsync(replacement, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task<SeriesDetails> OpenAsync(string path, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var replacement = await store.OpenAsync(path, ct);
            Equip(replacement);
            return await SwitchAsync(replacement, ct);
        }
        finally { _gate.Release(); }
    }

    private void Equip(ISeriesFileSession session)
    {
        if (timingDecoders is not null && session is IInputDecoderConsumer consumer) { consumer.UseInputDecoders(timingDecoders); }
    }

    private async Task<SeriesDetails> SwitchAsync(ISeriesFileSession replacement, CancellationToken ct)
    {
        try
        {
            var details = await replacement.ReadAsync(ct);
            if (_session is not null)
            {
                await DisposeCaptureWorkspacesAsync();
                await _session.DisposeAsync();
            }

            _session = replacement;
            Session.Opened(details);
            if (timingDecoders is not null && replacement is ITimingStore timingStore) { Timing = new(timingStore, timingDecoders, Environment); }
            if (timingDecoders is not null && replacement is IAuxiliaryTimingStore auxiliaryStore) { Auxiliary = new(auxiliaryStore, timingDecoders, Environment.Clock); }
            return details;
        }
        catch
        {
            await replacement.DisposeAsync();
            throw;
        }
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is not null)
            {
                await DisposeCaptureWorkspacesAsync();
                await _session.DisposeAsync();
                _session = null;
                Session.Closed();
            }
        }
        finally { _gate.Release(); }
    }

    public Task<SeriesDetails> ReadAsync(CancellationToken ct = default) => WithSessionAsync(s => s.ReadAsync(ct), ct);
    /// <summary>Reads the series and takes it over as the known one (<see cref="RaceSession.Series"/>).</summary>
    public Task<SeriesDetails> ReloadAsync(CancellationToken ct = default) => WithSessionAsync(async s =>
    {
        var details = await s.ReadAsync(ct);
        Session.Adopt(details);
        return details;
    }, ct);
    public Task<SeriesDetails> SaveSeriesAsync(SeriesValues values, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveSeriesAsync(values, expectedRevision, ct), ct, x => x);
    public Task<SeriesDetails> ApplyCalendarAsync(SeriesValues values, IReadOnlyList<CompetitionValues> competitions,
        long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.ApplyCalendarAsync(values, competitions, expectedRevision, ct), ct, x => x);
    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, ct), ct, x => x);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, ct), ct, x => x);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, saveTdToAllRaces, ct), ct, x => x);
    public Task<SeriesDetails> RemoveCompetitionAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.RemoveCompetitionAsync(id, expectedRevision, ct), ct, x => x);
    public Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(CancellationToken ct = default)
        => WithSessionAsync(s => s.ReadCompetitorDeskAsync(ct), ct);
    public Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(Guid? id, CompetitorValues values,
        Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveDeskRowAsync(id, values, competitionId, participates, importedBib, expectedRevision, ct), ct);
    public Task<long> RemoveCompetitorAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.RemoveCompetitorAsync(id, expectedRevision, ct), ct);
    public Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(Guid? id, CategoryRuleValues values,
        long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.SaveCategoryRuleAsync(id, values, expectedRevision, ct), ct);
    public Task<long> RemoveCategoryRuleAsync(Guid id, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.RemoveCategoryRuleAsync(id, expectedRevision, ct), ct);
    public Task<long> ReplaceCategoryRulesAsync(IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.ReplaceCategoryRulesAsync(rules, expectedRevision, ct), ct);
    public Task<ImportCommitResult> ApplyImportAsync(ImportCommit commit, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            var result = await s.ApplyImportAsync(commit, ct);
            // The same import again saves nothing and leaves the revision as it was.
            if (!result.AlreadyApplied) { Session.Saved(commit.ExpectedRevision, result.Revision); }
            return result;
        }, ct);
    public Task<DeskBatchResult> ApplyDeskBatchAsync(DeskBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return ChangeAsync(batch.ExpectedRevision, s => s.ApplyDeskBatchAsync(batch, ct), ct);
    }
    public Task BackupAsync(string destinationPath, CancellationToken ct = default)
        => WithSessionAsync(async s => { await s.BackupAsync(destinationPath, ct); return true; }, ct);
    public Task<StartListDesk> ReadStartListsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => s.ReadStartListsAsync(competitionId, ct), ct);
    public Task<StartListDesk> SaveStartListAsync(SaveStartList request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(request.ExpectedRevision, s => s.SaveStartListAsync(request, ct), ct);
    }
    public Task<StartListDesk> MarkRunStartedAsync(Guid listId, long expectedRevision, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => ChangeAsync(expectedRevision, s => s.MarkRunStartedAsync(listId, expectedRevision, operatorName, at, ct), ct);

    private async Task<T> WithSessionAsync<T>(Func<ISeriesFileSession, Task<T>> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await operation(_session ?? throw new SeriesFileException("Open an event series first.")); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A change of the series data. Every one of them raises the series revision by exactly one, in the same transaction;
    /// <paramref name="details"/> gives the whole series when the change returns it.
    /// </summary>
    private Task<T> ChangeAsync<T>(long expectedRevision, Func<ISeriesFileSession, Task<T>> change, CancellationToken ct,
        Func<T, SeriesDetails>? details = null)
        => WithSessionAsync(async session =>
        {
            var result = await change(session);
            Session.Saved(expectedRevision, expectedRevision + 1, details?.Invoke(result));
            return result;
        }, ct);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _gate.Dispose();
    }
}
