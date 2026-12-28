using System.Collections.Specialized;
using System.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class RaceSetupViewModel
{
    private readonly Dictionary<(string?, Guid), (RaceInformation Values, long Generation, bool ShareJury)> _pendingInformation = [];
    private readonly Dictionary<(string?, Guid), string> _informationErrors = [];
    private readonly Dictionary<(string?, Guid), FisPerson> _legacyDelegates = [];
    private readonly List<INotifyPropertyChanged> _informationObservers = [];
    private readonly List<INotifyCollectionChanged> _informationCollections = [];
    private readonly SemaphoreSlim _informationSaveGate = new(1, 1);
    private CancellationTokenSource? _informationSaveDelay;
    private Task _informationSaveTask = Task.CompletedTask;
    private readonly List<Task> _informationSaveTasks = [];
    private long _informationGeneration;

    internal void StopInformationTracking()
    {
        foreach (var item in _informationObservers) { item.PropertyChanged -= InformationEditorChanged; }
        foreach (var item in _informationCollections) { item.CollectionChanged -= InformationCollectionChanged; }
        _informationObservers.Clear(); _informationCollections.Clear();
    }

    private void TrackInformationEditors()
    {
        StopInformationTracking();
        void Observe(INotifyPropertyChanged item) { _informationObservers.Add(item); item.PropertyChanged += InformationEditorChanged; }
        void Collection(INotifyCollectionChanged item) { _informationCollections.Add(item); item.CollectionChanged += InformationCollectionChanged; }
        Collection(ResultsJury); Collection(ResultsRuns);
        foreach (var member in ResultsJury) { Observe(member); }
        foreach (var run in ResultsRuns)
        {
            Observe(run); Observe(run.Setter); Collection(run.Forerunners);
            foreach (var runner in run.Forerunners) { Observe(runner); }
        }
    }

    private void InformationCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    { TrackInformationEditors(); QueueInformationSave(); UpdateSetupProgress(); }
    private void InformationEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RaceRunEditor.SelectedForerunner) or nameof(RaceRunEditor.ForecastTemperature)) { return; }
        QueueInformationSave();
        UpdateSetupProgress();
    }

    internal void QueueInformationSave()
    {
        if (_mergingInformation || InformationKey is not { } key || _informationCompetition?.Id != key.Item2 || !workspace.IsOpen) { return; }
        _informationSaveDelay?.Cancel(); _informationSaveDelay?.Dispose();
        _informationSaveDelay = new();
        RememberInformationDraft();
        try
        {
            var values = CurrentRaceInformation();
            _pendingInformation[key] = (values, ++_informationGeneration, SaveJuryToAllRaces); _informationErrors.Remove(key);
            RaceInformationStatus = "Saving changes…";
        }
        catch (DomainValidationException ex)
        {
            _pendingInformation.Remove(key); _informationErrors[key] = ex.Message;
            RaceInformationStatus = "Not saved: " + ex.Message;
            return;
        }
        finally { Views.Edits.PublishOpenEdits(); }
        if (Views.Edits.HasEditConflict) { return; }
        _informationSaveTask = SaveInformationAfterPauseAsync(_informationSaveDelay.Token);
        _informationSaveTasks.RemoveAll(x => x.IsCompleted);
        _informationSaveTasks.Add(_informationSaveTask);
    }

    private async Task SaveInformationAfterPauseAsync(CancellationToken ct)
    {
        try { await Task.Delay(400, ct); await DrainInformationSavesAsync(); }
        catch (OperationCanceledException) { }
    }

    private async Task DrainInformationSavesAsync()
    {
        await _informationSaveGate.WaitAsync();
        try
        {
            foreach (var key in _pendingInformation.Keys.ToArray())
            {
                if (workspace.FilePath != key.Item1 || Views.Edits.HasEditConflict) { continue; }
                try
                {
                    var opening = workspace.Session.Generation;
                    var current = await workspace.ReadAsync();
                    var saved = await workspace.ReadRaceInformationAsync(key.Item2);
                    if (workspace.FilePath != key.Item1 || workspace.Session.Generation != opening) { continue; }
                    var race = current.Competitions.FirstOrDefault(x => x.Id == key.Item2) ?? throw new SeriesConflictException();
                    if (!_informationBasis.TryGetValue(key, out var basis)) { throw new SeriesConflictException(); }
                    if (basis.Revision > (saved?.Revision ?? 0)) { throw new SeriesConflictException(); }
                    if (basis.Revision != (saved?.Revision ?? 0) || basis.Competition != race.Values)
                    {
                        if (InformationKey != key) { throw new SeriesConflictException(); }
                        MergeInformation(race, saved);
                        Views.Edits.NotifyConflicts();
                    }
                    if (Views.Edits.HasEditConflict || !_pendingInformation.TryGetValue(key, out var draft)) { continue; }
                    await workspace.SavePreparedRaceInformationAsync(key.Item2, draft.Values, current.Revision, draft.ShareJury, Views.Timing.Command());
                    if (workspace.Session.Generation != opening) { continue; }
                    _informationBasis[key] = new((saved?.Revision ?? 0) + 1, race.Values, draft.Values);
                    if (draft.ShareJury) { ShareJuryWithOpenDrafts(key, draft.Values); }
                    if (_pendingInformation.TryGetValue(key, out var latest) && latest.Generation == draft.Generation)
                    { _pendingInformation.Remove(key); _informationErrors.Remove(key); }
                    if (InformationKey == key && !_pendingInformation.ContainsKey(key) && !_informationErrors.ContainsKey(key))
                    { RaceInformationStatus = draft.ShareJury ? "All changes saved. Jury saved to all races." : "All changes saved."; }
                    // Forerunners edited in Results are the timing run's forerunners too.
                    // Timing always follows the saved list (capture continues in every view); an open Timing editor keeps its draft.
                    if (Views.Timing.TimingCompetition?.Id == key.Item2)
                    {
                        try { await Views.Timing.LoadTimingForerunnersAsync(keepEditorDraft: Views.Timing.ShowForerunnerEditor); }
                        catch (DomainValidationException ex) { Views.Window.SetStatus("Timing kept its forerunners: " + ex.Message, error: true); }
                    }
                }
                catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException or IOException)
                {
                    _informationErrors[key] = ex.Message;
                    if (InformationKey == key) { RaceInformationStatus = "Not saved: " + ex.Message; }
                    Views.Window.SetStatus("Race information was not saved. " + ex.Message, error: true);
                }
            }
        }
        finally { _informationSaveGate.Release(); Views.Edits.PublishOpenEdits(); }
    }

    // The jury just saved to every race replaces the jury of the other races' unsaved drafts too, so a later save of such
    // a draft does not bring back the old jury. Their other edits are kept.
    private void ShareJuryWithOpenDrafts((string?, Guid) source, RaceInformation values)
    {
        foreach (var (key, basis) in _informationBasis.ToArray().Where(x => x.Key != source && x.Key.Item1 == source.Item1))
        {
            var shared = basis.Values.WithJuryOf(values);
            if (!shared.Jury.SequenceEqual(basis.Values.Jury)) { _informationBasis[key] = basis with { Revision = basis.Revision + 1, Values = shared }; }
        }
        foreach (var (key, pending) in _pendingInformation.ToArray().Where(x => x.Key != source && x.Key.Item1 == source.Item1))
        { _pendingInformation[key] = pending with { Values = pending.Values.WithJuryOf(values) }; }
        foreach (var (key, draft) in _informationDrafts.Where(x => x.Key != source && x.Key.Item1 == source.Item1))
        {
            foreach (var member in draft.Jury)
            {
                var person = values.Jury.FirstOrDefault(x => x.Function == member.Function)?.Person ?? new("", "", "");
                member.LastName = person.LastName; member.FirstName = person.FirstName; member.Nation = person.Nation;
            }
        }
    }

    // A removed race's unsaved or invalid information goes with it, so it no longer blocks saves of the other races.
    internal void ForgetRaceInformation(Guid competitionId)
    {
        var key = (workspace.FilePath, competitionId);
        _pendingInformation.Remove(key); _informationErrors.Remove(key);
        InvalidateCompetitionInformation([competitionId]);
    }

    public async Task<bool> FlushRaceInformationAsync()
    {
        _informationSaveDelay?.Cancel();
        await _informationSaveTask;
        await DrainInformationSavesAsync();
        if (Views.Edits.HasEditConflict && _pendingInformation.Count > 0)
        { Views.Window.SetStatus("Resolve conflicting race information before continuing.", error: true); return false; }
        if (_pendingInformation.Count == 0 && _informationErrors.Count == 0) { return true; }
        var error = _informationErrors.FirstOrDefault();
        var race = Views.Series.CurrentSeries?.Competitions.FirstOrDefault(x => x.Id == error.Key.Item2)?.Values.ShortLabel ?? "Race";
        Views.Window.SetStatus($"{race}: race information was not saved. {error.Value} Correct the fields or retry before closing or changing event files.", error: true);
        return false;
    }

    // The race whose edited information could not be saved, the one named by the flush's message first.
    private CompetitionDetails? UnsavedInformationRace() => _informationErrors.Keys.Concat(_pendingInformation.Keys)
        .Where(x => x.Item1 == workspace.FilePath).Select(x => Views.Series.Competitions.FirstOrDefault(c => c.Id == x.Item2)).FirstOrDefault(x => x is not null);

    public void Dispose()
    {
        StopInformationTracking(); _informationSaveDelay?.Cancel(); _informationSaveDelay?.Dispose();
        if (_ownsInformationHttp) { InformationHttp.Dispose(); }
        // Closing flushes writes before disposal; pending invalid fields prevent closing.
        if (_informationSaveTasks.All(x => x.IsCompleted)) { _informationSaveGate.Dispose(); }
        else { _ = Task.WhenAll(_informationSaveTasks).ContinueWith(_ => _informationSaveGate.Dispose(), TaskScheduler.Default); }
    }

    internal bool IsSavingInformation => _informationSaveGate.CurrentCount == 0;

    internal void ResumeInformationSave()
    {
        if (InformationKey is { } key && _pendingInformation.ContainsKey(key)) { QueueInformationSave(); }
    }

    internal IEnumerable<(string?, Guid)> OpenInformationEdits =>
        _pendingInformation.Keys.Concat(_informationErrors.Keys).Where(x => x.Item1 == workspace.FilePath);

    internal bool HasInformationEdit((string?, Guid) key) =>
        _pendingInformation.ContainsKey(key) || _informationErrors.ContainsKey(key);

    // A draft queued while Timing was saving must carry the new order too. A new
    // generation makes an autosave already writing the older copy save again.
    internal void UpdatePendingForerunners(string? file, Guid competition, int run, RaceForerunner[] runners)
    {
        if (!_pendingInformation.TryGetValue((file, competition), out var pending)) { return; }
        var runs = pending.Values.Runs.Select(x => x.Number == run ? x with { Forerunners = runners } : x).ToArray();
        _pendingInformation[(file, competition)] = (pending.Values with { Runs = runs }, ++_informationGeneration, pending.ShareJury);
    }
}
