using System.Collections.Specialized;
using System.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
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

    private void StopInformationTracking()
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

    private void QueueInformationSave()
    {
        if (_mergingInformation || _informationKey is not { } key || _informationCompetition?.Id != key.Item2 || !workspace.IsOpen) { return; }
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
        finally { PublishOpenEdits(); }
        if (HasEditConflict) { return; }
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
                if (workspace.FilePath != key.Item1 || HasEditConflict) { continue; }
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
                        if (_informationKey != key) { throw new SeriesConflictException(); }
                        MergeInformation(race, saved);
                        NotifyConflicts();
                    }
                    if (HasEditConflict || !_pendingInformation.TryGetValue(key, out var draft)) { continue; }
                    // For the timing run, the save and timing's forerunner change happen together under the capture
                    // state gate (see SaveTimingForerunnersAsync).
                    if (TimingCompetition?.Id == key.Item2 && workspace.Timing?.ListId is { } listId
                        && draft.Values.Runs.FirstOrDefault(x => x.Number == TimingRun) is { } runInformation)
                    {
                        await workspace.SaveRaceInformationWithForerunnersAsync(key.Item2, draft.Values, current.Revision,
                            listId, (runInformation.Forerunners ?? []).Select(ToTiming).ToArray(), draft.ShareJury, Command());
                    }
                    else { await workspace.SaveRaceInformationAsync(key.Item2, draft.Values, current.Revision, draft.ShareJury, Command()); }
                    if (workspace.Session.Generation != opening) { continue; }
                    _informationBasis[key] = new((saved?.Revision ?? 0) + 1, race.Values, draft.Values);
                    if (draft.ShareJury) { ShareJuryWithOpenDrafts(key, draft.Values); }
                    if (_pendingInformation.TryGetValue(key, out var latest) && latest.Generation == draft.Generation)
                    { _pendingInformation.Remove(key); _informationErrors.Remove(key); }
                    if (_informationKey == key && !_pendingInformation.ContainsKey(key) && !_informationErrors.ContainsKey(key))
                    { RaceInformationStatus = draft.ShareJury ? "All changes saved. Jury saved to all races." : "All changes saved."; }
                    // Forerunners edited in Results are the timing run's forerunners too.
                    // Timing always follows the saved list (capture continues in every view); an open Timing editor keeps its draft.
                    if (TimingCompetition?.Id == key.Item2)
                    {
                        try { await LoadTimingForerunnersAsync(keepEditorDraft: ShowForerunnerEditor); }
                        catch (DomainValidationException ex) { SetStatus("Timing kept its forerunners: " + ex.Message, error: true); }
                    }
                }
                catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException or IOException)
                {
                    _informationErrors[key] = ex.Message;
                    if (_informationKey == key) { RaceInformationStatus = "Not saved: " + ex.Message; }
                    SetStatus("Race information was not saved. " + ex.Message, error: true);
                }
            }
        }
        finally { _informationSaveGate.Release(); PublishOpenEdits(); }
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
    private void ForgetRaceInformation(Guid competitionId)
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
        if (HasEditConflict && _pendingInformation.Count > 0)
        { SetStatus("Resolve conflicting race information before continuing.", error: true); return false; }
        if (_pendingInformation.Count == 0 && _informationErrors.Count == 0) { return true; }
        var error = _informationErrors.FirstOrDefault();
        var race = CurrentSeries?.Competitions.FirstOrDefault(x => x.Id == error.Key.Item2)?.Values.ShortLabel ?? "Race";
        SetStatus($"{race}: race information was not saved. {error.Value} Correct the fields or retry before closing or changing event files.", error: true);
        return false;
    }

    // The race whose edited information could not be saved, the one named by the flush's message first.
    private CompetitionDetails? UnsavedInformationRace() => _informationErrors.Keys.Concat(_pendingInformation.Keys)
        .Where(x => x.Item1 == workspace.FilePath).Select(x => Competitions.FirstOrDefault(c => c.Id == x.Item2)).FirstOrDefault(x => x is not null);

    private void DisposeInformationAutosave()
    {
        StopInformationTracking(); _informationSaveDelay?.Cancel(); _informationSaveDelay?.Dispose();
        // Closing flushes writes before disposal; pending invalid fields prevent closing.
        if (_informationSaveTasks.All(x => x.IsCompleted)) { _informationSaveGate.Dispose(); }
        else { _ = Task.WhenAll(_informationSaveTasks).ContinueWith(_ => _informationSaveGate.Dispose(), TaskScheduler.Default); }
    }
}
