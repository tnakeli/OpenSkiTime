using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

// Forerunners of the timing run. They are the run's forerunners in the race information (shown in Results and the
// result XML), so there is one list: editing them here or in Results changes the same data. Timing puts them in the
// start queue before the competitors and times them, but never ranks them or shows their time.
public sealed partial class TimingViewModel
{
    public ObservableCollection<ForerunnerEditor> TimingForerunners { get; } = [];
    private IReadOnlyList<RaceForerunner> _shownForerunners = [];
    [ObservableProperty] private ForerunnerEditor? _selectedTimingForerunner;
    [ObservableProperty] private bool _showForerunnerEditor;
    [ObservableProperty] private string _forerunnerSummary = "No forerunners";
    public bool CanCopyForerunnersFromRunOne => TimingRun > 1;

    internal async Task<RaceInformation> ReadRaceInformationForAsync(CompetitionDetails competition)
        => ((await workspace.ReadRaceInformationAsync(competition.Id))?.Values ?? RaceInformation.Empty(competition.Values))
            .WithCompetitionCourse(competition.Values);

    // Reads the run's saved forerunners into the timing queues and, unless an open editor holds a draft, the editor.
    internal async Task LoadTimingForerunnersAsync(bool keepEditorDraft = false)
    {
        if (TimingCompetition is not { } competition || workspace.Timing?.ListId is not { } listId) { return; }
        var run = TimingRun;
        var file = workspace.FilePath;
        var editorWasOpen = ShowForerunnerEditor;
        if (await Task.Run(() => workspace.SynchronizeForerunnersAsync(listId)) is not { } runners) { return; }
        // A load that finishes after the operator moved to another run or file is stale: it must not touch the editor.
        if (TimingRun != run || TimingCompetition?.Id != competition.Id || workspace.Timing?.ListId != listId || workspace.FilePath != file) { return; }
        if (!keepEditorDraft && (editorWasOpen || !ShowForerunnerEditor))
        {
            PresentForerunners(runners);
        }
        ForerunnerSummary = runners.Count == 0 ? "No forerunners" : $"Forerunners: {string.Join(", ", runners.Select(x => x.Letter))}";
        OnPropertyChanged(nameof(CanCopyForerunnersFromRunOne));
    }

    private void PresentForerunners(IReadOnlyList<RaceForerunner> runners)
    {
        _shownForerunners = runners;
        TimingForerunners.Clear();
        foreach (var runner in runners)
        { TimingForerunners.Add(new() { Letter = runner.Letter, FirstName = runner.Person.FirstName, LastName = runner.Person.LastName, Nation = runner.Person.Nation }); }
    }

    [RelayCommand]
    private void AddTimingForerunner()
    {
        var used = TimingForerunners.Select(x => x.Letter.Trim().ToUpperInvariant()).ToHashSet();
        var letter = Enumerable.Range('A', 26).Select(x => ((char)x).ToString()).FirstOrDefault(x => !used.Contains(x)) ?? $"F{TimingForerunners.Count + 1}";
        var runner = new ForerunnerEditor { Letter = letter, Nation = Views.Series.CurrentSeries?.Values.Nation ?? "" };
        TimingForerunners.Add(runner);
        SelectedTimingForerunner = runner;
        ShowForerunnerEditor = true;
    }

    [RelayCommand]
    private void RemoveTimingForerunner()
    {
        if (SelectedTimingForerunner is { } runner) { TimingForerunners.Remove(runner); SelectedTimingForerunner = TimingForerunners.LastOrDefault(); }
    }

    // Forerunners are often the same in both runs: copy Run 1's into the editor (Save keeps them for this run).
    [RelayCommand]
    private async Task CopyForerunnersFromRunOneAsync() => await Views.Window.GuardAsync(async () =>
    {
        if (TimingCompetition is not { } competition || TimingRun <= 1) { return; }
        var run = TimingRun;
        var file = workspace.FilePath;
        var information = await ReadRaceInformationForAsync(competition);
        if (TimingRun != run || TimingCompetition?.Id != competition.Id || workspace.FilePath != file)
        { throw new DomainValidationException("The timing run changed before Run 1's forerunners were copied. Nothing was copied."); }
        var first = information.Runs.FirstOrDefault(x => x.Number == 1)?.Forerunners ?? [];
        if (first.Count == 0) { Views.Window.SetStatus("Run 1 has no forerunners to copy.", error: true); return; }
        TimingForerunners.Clear();
        foreach (var runner in first)
        { TimingForerunners.Add(new() { Letter = runner.Letter, FirstName = runner.Person.FirstName, LastName = runner.Person.LastName, Nation = runner.Person.Nation }); }
        Views.Window.SetStatus($"Copied {first.Count} forerunners from Run 1. Save to use them in Run {TimingRun}.");
    });

    [RelayCommand]
    private async Task SaveTimingForerunnersAsync() => await Views.Window.GuardAsync(async () =>
    {
        var runners = TimingForerunners.Select(x => x.Values).ToArray();
        TimingForerunner.Validate(runners.Select(x => x.ForTiming()).ToArray());
        if (Views.Edits.HasEditConflict) { throw new DomainValidationException("Resolve the conflicting changes first."); }
        if (await SaveRunForerunnersAsync(saved =>
        {
            if (!saved.SequenceEqual(_shownForerunners) && !saved.SequenceEqual(runners))
            {
                Views.Edits.Conflict("Forerunners", RaceSetupViewModel.DescribeForerunners(runners), RaceSetupViewModel.DescribeForerunners(saved),
                    () => PresentForerunners(saved), () => _shownForerunners = saved);
                Views.Edits.NotifyConflicts();
                throw new DomainValidationException("The saved forerunners changed. Resolve the conflicting changes first.");
            }
            return runners;
        }) is not { } run) { return; }
        ShowForerunnerEditor = false;
        Views.Window.SetStatus(runners.Length == 0 ? $"Run {run}: no forerunners." : $"Run {run} forerunners saved: {string.Join(", ", runners.Select(x => x.Letter))}. They are shown in Results.");
    });

    // Saves the run's forerunners built from the saved list (the editor's draft, or the saved list in a new order) and
    // changes the timing queue together with the save. Returns the saved run, or null when no timing run is open.
    private async Task<int?> SaveRunForerunnersAsync(Func<IReadOnlyList<RaceForerunner>, RaceForerunner[]> build)
    {
        if (TimingCompetition is not { } competition || workspace.Timing is not { ListId: { } listId }) { return null; }
        // The run being edited, fixed before any await: switching runs meanwhile must not save into the other run.
        var run = TimingRun;
        var file = workspace.FilePath;
        void EnsureSameRun()
        {
            if (TimingRun != run || TimingCompetition?.Id != competition.Id || workspace.Timing?.ListId != listId || workspace.FilePath != file)
            { throw new DomainValidationException($"The timing run changed before the Run {run} forerunners were saved. Nothing was saved."); }
        }
        // Edits waiting in Results are saved first (and must save), then this run's forerunners replace the saved ones.
        if (!await Views.RaceSetup.FlushRaceInformationAsync())
        { throw new DomainValidationException("Correct the unsaved Results changes first; the forerunners were not saved."); }
        // The revision is read before the information, so a Results save in between makes this save a conflict
        // instead of overwriting that save with an older copy.
        var current = await workspace.ReadAsync();
        var information = await ReadRaceInformationForAsync(competition);
        EnsureSameRun();
        if (information.Runs.FirstOrDefault(x => x.Number == run) is not { } saved) { throw new DomainValidationException($"Run {run} is not part of this competition."); }
        var runners = build(saved.Forerunners ?? []);
        TimingForerunner.Validate(runners.Select(x => x.ForTiming()).ToArray());
        var updated = information with { Runs = information.Runs.Select(x => x.Number == run ? x with { Forerunners = runners } : x).ToArray() };
        updated.Validate(competition.Values.RunCount);
        // The save and the queue change happen together under the capture state gate: no impulse is attributed while
        // the save runs, and timing changes only after it committed (a failed save leaves timing unchanged).
        EnsureSameRun();
        await workspace.SaveRaceInformationWithForerunnersAsync(competition.Id, updated, current.Revision,
            listId, runners.Select(x => x.ForTiming()).ToArray(), Command());
        // A Results draft queued meanwhile carries these forerunners too, so its later save cannot bring back the old
        // ones; a new generation makes an autosave already writing the older copy save again.
        if (Views.RaceSetup._pendingInformation.TryGetValue((file, competition.Id), out var pending))
        {
            Views.RaceSetup._pendingInformation[(file, competition.Id)] = (pending.Values with { Runs = pending.Values.Runs
                .Select(x => x.Number == run ? x with { Forerunners = runners } : x).ToArray() }, ++Views.RaceSetup._informationGeneration, pending.ShareJury);
        }
        Views.RaceSetup.InvalidateCompetitionInformation([competition.Id]);
        await LoadTimingForerunnersAsync();
        RefreshTiming();
        return run;
    }

    /// <summary>
    /// Moves a waiting forerunner in the start queue (At start drag or Ctrl+Up/Down): the run's saved forerunner order
    /// changes and is saved like an edit in the Forerunners dialog. Forerunners always start before the competitors.
    /// <paramref name="laterThan"/> places the forerunner after the target in start order (above it in At start).
    /// </summary>
    public Task MoveForerunnerInQueueAsync(int key, int targetKey, bool laterThan) => Views.Window.GuardAsync(async () =>
    {
        string? moved = null, target = null;
        var run = await SaveRunForerunnersAsync(saved =>
        {
            var list = saved.ToList();
            var from = list.FindIndex(x => TimingForerunner.KeyOf(x.Letter) == key);
            var to = list.FindIndex(x => TimingForerunner.KeyOf(x.Letter) == targetKey);
            if (from < 0 || to < 0 || from == to) { throw new DomainValidationException("Choose another waiting forerunner to change the order."); }
            var runner = list[from];
            moved = runner.Letter; target = list[to].Letter;
            list.RemoveAt(from);
            list.Insert(list.IndexOf(saved[to]) + (laterThan ? 1 : 0), runner);
            return list.ToArray();
        });
        if (run is not null) { Views.Window.SetStatus($"Forerunner {moved} moved {(laterThan ? "after" : "before")} forerunner {target}. Run {run} forerunner order saved."); }
    });

    /// <summary>Moves a forerunner in the dialog's draft list; Save keeps the new order.</summary>
    public void MoveTimingForerunner(ForerunnerEditor runner, int index)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var from = TimingForerunners.IndexOf(runner);
        if (from < 0) { return; }
        index = Math.Clamp(index, 0, TimingForerunners.Count - 1);
        // Remove and insert rather than Move: the DataGrid does not redraw its rows for a Move notification.
        if (index != from) { TimingForerunners.RemoveAt(from); TimingForerunners.Insert(index, runner); }
        SelectedTimingForerunner = runner;
    }

    [RelayCommand]
    private async Task CancelTimingForerunnersAsync() => await Views.Window.GuardAsync(async () =>
    {
        ShowForerunnerEditor = false;
        await LoadTimingForerunnersAsync();
    });

    partial void OnShowForerunnerEditorChanged(bool value) { if (value && TimingForerunners.Count == 0) { AddTimingForerunner(); } }
}
