using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public interface ISeriesFileStore
{
    Task<ISeriesFileSession> CreateAsync(string filePath, SeriesValues values,
        IReadOnlyList<CompetitionValues>? competitions, IReadOnlyList<CategoryRuleValues>? categories, CommandContext context,
        CancellationToken ct = default);
    /// <summary>Opens a file of the present version. An older one is not changed: <see cref="SeriesUpgradeRequiredException"/>.</summary>
    Task<ISeriesFileSession> OpenAsync(string filePath, CancellationToken ct = default);
    /// <summary>Validate the file without opening it for writing or starting an upgrade.</summary>
    Task<bool> RequiresUpgradeAsync(string filePath, CancellationToken ct = default);
    /// <summary>Upgrades a file of an older version, after saving a copy of it next to it.</summary>
    Task UpgradeAsync(string filePath, CancellationToken ct = default);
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
    Task<SeriesDetails> SaveSeriesAsync(SeriesValues values, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<SeriesDetails> ApplyCalendarAsync(SeriesValues values, IReadOnlyList<CompetitionValues> competitions,
        long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, CommandContext context, CancellationToken ct = default);
    Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CommandContext context, CancellationToken ct = default);
    Task<SeriesDetails> RemoveCompetitionAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(CancellationToken ct = default);
    Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(Guid? id, CompetitorValues values,
        Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<long> RemoveCompetitorAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(Guid? id, CategoryRuleValues values,
        long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<long> RemoveCategoryRuleAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<long> ReplaceCategoryRulesAsync(IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CommandContext context, CancellationToken ct = default);
    Task<ImportCommitResult> ApplyImportAsync(ImportCommit commit, CommandContext context, CancellationToken ct = default);
    Task<DeskBatchResult> ApplyDeskBatchAsync(DeskBatch batch, CommandContext context, CancellationToken ct = default);
    Task BackupAsync(string destinationPath, CancellationToken ct = default);
    Task<StartListDesk> ReadStartListsAsync(Guid competitionId, CancellationToken ct = default);
    Task<StartListDesk> SaveStartListAsync(SaveStartList request, CommandContext context, CancellationToken ct = default);
    Task<StartListDesk> MarkRunStartedAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default);
}

public class SeriesFileException(string message, Exception? inner = null) : Exception(message, inner);
/// <summary>The file was saved by an earlier version. The operator decides about the upgrade, because the earlier version cannot open it afterwards.</summary>
public sealed class SeriesUpgradeRequiredException() : SeriesFileException(
    "This event series file was saved by an earlier version of OpenSkiTime. It must be upgraded before it is opened.");
public sealed class SeriesConflictException() : Exception("The series changed since it was displayed. Reopen it and review the latest data.");

public sealed partial class SeriesWorkspace(ISeriesFileStore store, ITimingDecoderFactory? timingDecoders = null, RaceEnvironment? environment = null) : IAsyncDisposable
{
    // File replacement without a coordinated stop (for example a Ski-Alp-Pro import) requires idle capture outside Timing.
    public bool CanSwitchFileFromClient => !Session.TimingVisible && Timing is not ({ IsActive: true } or
        { IsReceiving: true } or { IsStopping: true } or { Pending: > 0 } or { Fault: not null }) &&
        (Auxiliary is not { } support || !Enum.GetValues<AuxiliaryTimingRole>()
            .Any(role => support.State(role) is { IsActive: true } or { IsReceiving: true } or { Pending: > 0 } or { Fault: not null }));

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
    public Task SetTrainingAsideAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, async s =>
        {
            await (s as ITimingStore ?? throw new SeriesFileException("Timing storage is unavailable.")).SetTrainingAsideAsync(listId, expectedRevision, context, ct);
            return true;
        }, ct);
    public Task<IReadOnlyList<ApprovedResult>> ReadApprovedResultsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as IResultStore ?? throw new SeriesFileException("Result storage is unavailable.")).ReadApprovedResultsAsync(competitionId, ct), ct);
    public Task<ApprovedResult> ApproveResultAsync(ApproveResultRequest request, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(context, request.ExpectedSeriesRevision,
            s => (s as IResultStore ?? throw new SeriesFileException("Result storage is unavailable.")).ApproveResultAsync(request, context, ct), ct);
    }
    public Task<SkiAlpProReplacement> ReadSkiAlpProReplacementAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => (s as ISkiAlpProImportStore ?? throw new SeriesFileException("Test import is unavailable.")).ReadSkiAlpProReplacementAsync(competitionId, ct), ct);
    public Task<SkiAlpProImportResult> ApplySkiAlpProImportAsync(SkiAlpProCommit commit, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        // It replaces so much that the file must be opened again. Until then the known series stays the old one, so that a save
        // from a view that still shows the data from before the import is a conflict.
        return WithSessionAsync(s =>
        {
            CheckTarget(context);
            if (context.Target is not null && !CanSwitchFileFromClient) { throw new SeriesConflictException(); }
            return (s as ISkiAlpProImportStore ?? throw new SeriesFileException("Test import is unavailable."))
                .ApplySkiAlpProImportAsync(commit, context, ct);
        }, ct);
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
        CommandContext context, CancellationToken ct = default)
        => SaveRaceInformationAsync(competitionId, values, expectedRevision, shareJuryToAllRaces: false, context, ct);
    public Task<long> SaveRaceInformationAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        bool shareJuryToAllRaces, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => (s as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.")).SaveRaceInformationAsync(competitionId, values, expectedRevision, shareJuryToAllRaces, context, ct), ct);

    public Task<long> SaveRaceInformationWithForerunnersAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        Guid listId, IReadOnlyList<TimingForerunner> forerunners, CommandContext context, CancellationToken ct = default)
        => SaveRaceInformationWithForerunnersAsync(competitionId, values, expectedRevision, listId, forerunners, shareJuryToAllRaces: false, context, ct);

    public Task<long> SaveRaceInformationWithForerunnersAsync(Guid competitionId, RaceInformation values, long expectedRevision,
        Guid listId, IReadOnlyList<TimingForerunner> forerunners, bool shareJuryToAllRaces, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, async session =>
        {
            // Take the series gate before the timing state gate, as for late entries and series close.
            var timing = Timing ?? throw new SeriesFileException("Timing is unavailable in this workspace.");
            var raceInformation = session as IRaceInformationStore ?? throw new SeriesFileException("Race information storage is unavailable.");
            long revision = 0;
            await timing.SetForerunnersAsync(listId, forerunners, async token =>
                revision = await raceInformation.SaveRaceInformationAsync(competitionId, values, expectedRevision, shareJuryToAllRaces, context, token), ct);
            return revision;
        }, ct);

    /// <summary>Start the season with its default age classes in the same commit as the event and races.</summary>
    public Task<SeriesDetails> CreateSeasonAsync(string path, SeriesValues values, IReadOnlyList<CompetitionValues>? competitions,
        CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return CreateAsync(path, values, competitions,
            DefaultCategories.ForSeason(FisSeason.FromSeries(values.Season, values.StartDate)), context, ct);
    }

    public async Task<SeriesDetails> CreateAsync(string path, SeriesValues values,
        IReadOnlyList<CompetitionValues>? competitions, IReadOnlyList<CategoryRuleValues>? categories, CommandContext context,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var replacement = await store.CreateAsync(path, values, competitions, categories, context, ct);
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

    /// <summary>A new request, asked for now by the operator at this computer.</summary>
    public CommandContext NewCommand(ChangeOrigin? origin = null)
        => new(Environment.NewRequestId(), origin ?? ChangeOrigin.Desktop, Session.Operator, Environment.Clock.GetUtcNow());

    /// <summary>Upgrades a file that <see cref="OpenAsync"/> refused with <see cref="SeriesUpgradeRequiredException"/>.</summary>
    public Task UpgradeAsync(string path, CancellationToken ct = default) => store.UpgradeAsync(path, ct);

    public Task<bool> RequiresUpgradeAsync(string path, CancellationToken ct = default) => store.RequiresUpgradeAsync(path, ct);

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
            if (replacement is ISessionChangeSource source) { source.Attach(Session.Changes); }
            if (timingDecoders is not null && replacement is ITimingStore timingStore)
            { Timing = new(timingStore, timingDecoders, Environment) { Changes = Session.Changes }; }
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
    public Task<SeriesDetails> SaveSeriesAsync(SeriesValues values, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveSeriesAsync(values, expectedRevision, context, ct), ct, x => x);
    public Task<SeriesDetails> ApplyCalendarAsync(SeriesValues values, IReadOnlyList<CompetitionValues> competitions,
        long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.ApplyCalendarAsync(values, competitions, expectedRevision, context, ct), ct, x => x);
    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, context, ct), ct, x => x);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, context, ct), ct, x => x);

    public Task<SeriesDetails> SaveCompetitionAsync(Guid? id, CompetitionValues values, long expectedRevision,
        bool saveCourseToSameDisciplineRaces, bool saveTdToAllRaces, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveCompetitionAsync(id, values, expectedRevision, saveCourseToSameDisciplineRaces, saveTdToAllRaces, context, ct), ct, x => x);
    public Task<SeriesDetails> RemoveCompetitionAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.RemoveCompetitionAsync(id, expectedRevision, context, ct), ct, x => x);
    public Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(CancellationToken ct = default)
        => WithSessionAsync(s => s.ReadCompetitorDeskAsync(ct), ct);
    public Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(Guid? id, CompetitorValues values,
        Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveDeskRowAsync(id, values, competitionId, participates, importedBib, expectedRevision, context, ct), ct);
    public Task<long> RemoveCompetitorAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.RemoveCompetitorAsync(id, expectedRevision, context, ct), ct);
    public Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(Guid? id, CategoryRuleValues values,
        long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.SaveCategoryRuleAsync(id, values, expectedRevision, context, ct), ct);
    public Task<long> RemoveCategoryRuleAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.RemoveCategoryRuleAsync(id, expectedRevision, context, ct), ct);
    public Task<long> ReplaceCategoryRulesAsync(IReadOnlyList<CategoryRuleValues> rules, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.ReplaceCategoryRulesAsync(rules, expectedRevision, context, ct), ct);
    public Task<ImportCommitResult> ApplyImportAsync(ImportCommit commit, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            CheckTarget(context);
            var result = await s.ApplyImportAsync(commit, context, ct);
            // The same import again saves nothing and leaves the revision as it was.
            if (!result.AlreadyApplied && context.Target is null) { Session.Saved(commit.ExpectedRevision, result.Revision); }
            return result;
        }, ct);
    public Task<DeskBatchResult> ApplyDeskBatchAsync(DeskBatch batch, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return ChangeAsync(context, batch.ExpectedRevision, s => s.ApplyDeskBatchAsync(batch, context, ct), ct);
    }
    public Task BackupAsync(string destinationPath, CancellationToken ct = default)
        => WithSessionAsync(async s => { await s.BackupAsync(destinationPath, ct); return true; }, ct);
    public Task<StartListDesk> ReadStartListsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => s.ReadStartListsAsync(competitionId, ct), ct);
    public Task<StartListDesk> SaveStartListAsync(SaveStartList request, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(context, request.ExpectedRevision, s => s.SaveStartListAsync(request, context, ct), ct);
    }
    public Task<StartListDesk> MarkRunStartedAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => ChangeAsync(context, expectedRevision, s => s.MarkRunStartedAsync(listId, expectedRevision, context, ct), ct);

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
    private Task<T> ChangeAsync<T>(CommandContext context, long expectedRevision, Func<ISeriesFileSession, Task<T>> change, CancellationToken ct,
        Func<T, SeriesDetails>? details = null)
        => WithSessionAsync(async session =>
        {
            CheckTarget(context);
            context.Dispatch?.Check(context, Session);
            var result = await change(session);
            context.Dispatch?.Committed();
            // An outside edit must never lend its revision to an older form on screen. The view takes
            // over the new revision only after it has seen the changed fields.
            if (context.Target is null) { Session.Saved(expectedRevision, expectedRevision + 1, details?.Invoke(result)); }
            return result;
        }, ct);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _gate.Dispose();
    }
}
