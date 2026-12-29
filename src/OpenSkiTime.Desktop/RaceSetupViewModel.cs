using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Race setup lists every parameter of one race on tabs, with how many are given; Competitions > Organization edits the
// race's jury, course setters and forerunners. Both use the shared race information editors (see RaceInformation) for
// the race chosen here, and Race setup also the competition editor (see SaveCompetition).
public sealed partial class RaceSetupViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    IFileDialogs dialogs, HttpClient? informationHttp)
    : WorkspaceViewModel(views), IDisposable
{
    private int _setupLoad;
    private bool _settingSetupCompetition;
    // The chosen race survives a reload of the race list, which briefly clears the pickers' selection.
    private Guid? _setupCompetitionId;
    [ObservableProperty] private CompetitionDetails? _setupCompetition;
    [ObservableProperty] private bool _saveJuryToAllRaces;
    [ObservableProperty] private int _selectedRaceSetupTab;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompetitionListTab))]
    [NotifyPropertyChangedFor(nameof(IsOrganizationTab))]
    private int _selectedCompetitionsTab;
    public bool IsCompetitionListTab => SelectedCompetitionsTab == 0;
    public bool IsOrganizationTab => SelectedCompetitionsTab == 1;
    public SetupTabProgress SetupCompetitionProgress { get; } = new("Competition");
    public SetupTabProgress SetupCourseProgress { get; } = new("Course and TD");
    public SetupTabProgress SetupOrganizationProgress { get; } = new("Organization");
    public SetupTabProgress SetupRunsProgress { get; } = new("Runs");
    public SetupTabProgress SetupTimingReportProgress { get; } = new("Timing report");
    public bool HasSetupCompetition => SetupCompetition is not null && _informationCompetition?.Id == SetupCompetition.Id;
    public bool IsSetupCompetitionFis => SetupCompetition?.Values.RaceType == RaceType.Fis;
    // The competition editor holds the setup race, so the Competition and Course tabs edit and save that race.
    public bool IsSetupCompetitionEditor => HasSetupCompetition && Views.Competitions.IsCompetitionEditing && Views.Competitions.EditingCompetitionId == SetupCompetition?.Id;

    // A new competition being entered, or a saved one whose editor fields differ from what is saved (or do not parse).
    private bool CompetitionEditorHasChanges()
    {
        if (!Views.Competitions.IsCompetitionEditing) { return false; }
        if (Views.Competitions.EditingCompetitionId is not { } id) { return true; }
        if (Views.Series.CurrentSeries?.Competitions.FirstOrDefault(x => x.Id == id) is not { } saved) { return false; }
        try { return Views.Competitions.DraftCompetition().Validated() != saved.Values.Validated(); }
        catch (DomainValidationException) { return true; }
    }

    [RelayCommand] internal async Task ShowRaceSetupAsync()
    {
        if (!await Views.Navigation.ConfirmLeavingTimingAsync()) { return; }
        Views.Navigation.SwitchSection(WorkspaceSection.RaceSetup);
        if (!Views.Navigation.IsRaceSetupSection) { return; }
        await Views.Timing.TimingListeningTask; // capture of the view just left has ended
        Views.Settings.EnsureReportSettingsLoaded();
        await LoadSetupCompetitionAsync(SetupCompetitionToShow());
    }

    // The race to show: the one chosen before, else the active race, else the first race of the series.
    internal CompetitionDetails? SetupCompetitionToShow()
        => Views.Series.Competitions.FirstOrDefault(x => x.Id == (SetupCompetition?.Id ?? _setupCompetitionId))
            ?? Views.Series.Competitions.FirstOrDefault(x => x.Id == Views.Navigation.ActiveRaceId) ?? Views.Series.Competitions.FirstOrDefault();

    // Organization opens for the competition selected in the list beside it.
    partial void OnSelectedCompetitionsTabChanged(int value)
    {
        if (IsOrganizationTab && Views.Navigation.IsCompetitionsSection) { _ = DesktopFailures.ObserveAsync(LoadSetupCompetitionAsync(Views.Competitions.SelectedCompetition ?? SetupCompetitionToShow())); }
    }

    // Unchecking before the pending save has run takes the choice back from that save too.
    partial void OnSaveJuryToAllRacesChanged(bool value)
    {
        if (value) { QueueInformationSave(); }
        else if (InformationKey is { } key && _pendingInformation.TryGetValue(key, out var pending))
        { _pendingInformation[key] = pending with { ShareJury = false }; }
    }

    partial void OnSetupCompetitionChanged(CompetitionDetails? oldValue, CompetitionDetails? newValue)
    {
        OnPropertyChanged(nameof(IsSetupCompetitionFis));
        if (_settingSetupCompetition || newValue is null || oldValue?.Id == newValue.Id) { return; }
        _ = DesktopFailures.ObserveAsync(ChangeSetupCompetitionAsync(oldValue, newValue));
    }

    private async Task ChangeSetupCompetitionAsync(CompetitionDetails? previous, CompetitionDetails competition)
    {
        // Unsaved race information of the race left is saved first; when it cannot be saved, the choice goes back.
        if (!await FlushRaceInformationAsync())
        {
            // After the picker has finished its own selection change, so it shows the race kept.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => SetSetupCompetition(previous));
            return;
        }
        await LoadSetupCompetitionAsync(competition);
    }

    private void SetSetupCompetition(CompetitionDetails? competition)
    {
        _settingSetupCompetition = true;
        try { SetupCompetition = competition; }
        finally { _settingSetupCompetition = false; }
    }

    internal async Task LoadSetupCompetitionAsync(CompetitionDetails? competition)
    {
        var load = ++_setupLoad;
        SetSetupCompetition(competition);
        _setupCompetitionId = competition?.Id;
        if (competition is null || !workspace.IsOpen)
        {
            OnPropertyChanged(nameof(HasSetupCompetition));
            UpdateSetupProgress();
            return;
        }
        await Views.Window.GuardAsync(async () =>
        {
            // Race information edited elsewhere (another race, Results) is saved first. When it cannot be saved, its race is
            // shown instead, with the edits as they were left: they are corrected here.
            if (!await FlushRaceInformationAsync() && load == _setupLoad && UnsavedInformationRace() is { } unsaved)
            {
                competition = unsaved;
                SetSetupCompetition(unsaved);
                _setupCompetitionId = unsaved.Id;
            }
            if (load != _setupLoad) { return; }
            await LoadRaceInformationAsync(competition, () => load == _setupLoad);
            if (load != _setupLoad) { return; }
            // Race setup edits the competition's own details with the competition editor of Competitions; unsaved
            // changes there are kept, and the Competition and Course tabs stay closed until they are saved or discarded.
            if (Views.Navigation.IsRaceSetupSection && (Views.Competitions.SelectedCompetition?.Id != competition.Id || !Views.Competitions.IsCompetitionEditing))
            {
                if (CompetitionEditorHasChanges())
                { Views.Window.SetStatus("The competition editor has unsaved changes. Save or discard them in Competitions to edit this race's details here.", error: true); }
                else { Views.Competitions.SelectedCompetition = competition; }
            }
        });
        OnPropertyChanged(nameof(HasSetupCompetition));
        UpdateSetupProgress();
    }

    // After a series reload (a saved competition), the chosen race is the reloaded one; its race information follows.
    internal void RestoreSetupCompetition()
    {
        var competition = _setupCompetitionId is { } chosen ? Views.Series.Competitions.FirstOrDefault(x => x.Id == chosen) : null;
        SetSetupCompetition(competition);
        OnPropertyChanged(nameof(HasSetupCompetition));
        if (competition is not null && (Views.Navigation.IsRaceSetupSection || (Views.Navigation.IsCompetitionsSection && IsOrganizationTab)))
        { _ = DesktopFailures.ObserveAsync(LoadSetupCompetitionAsync(competition)); }
        else { UpdateSetupProgress(); }
    }

    private bool _watchingSetupProgress;

    // Counts follow every edit: competition editor fields, race information editors and the timing report defaults.
    private void WatchSetupProgress()
    {
        if (_watchingSetupProgress) { return; }
        _watchingSetupProgress = true;
        Views.Competitions.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && (name.StartsWith("Competition", StringComparison.Ordinal) || name == nameof(CompetitionsViewModel.IsCompetitionFis)))
            { UpdateSetupProgress(); }
        };
        void Watch(INotifyPropertyChanged item) => item.PropertyChanged += (_, _) => UpdateSetupProgress();
        Watch(Views.Settings.ReportDefaultChief); Watch(Views.Settings.ReportDefaultTimekeeper);
        foreach (var device in Views.Settings.ReportDefaultDevices) { Watch(device); }
    }

    // Called whenever the race information editors change (see TrackInformationEditors) and on every load.
    internal void UpdateSetupProgress()
    {
        WatchSetupProgress();
        OnPropertyChanged(nameof(IsSetupCompetitionEditor));
        var competition = IsSetupCompetitionEditor;
        var fis = Views.Competitions.IsCompetitionFis;
        SetupCompetitionProgress.Update(competition ? RaceSetupChecklist.Competition(new(Views.Competitions.CompetitionShortLabel, Views.Competitions.CompetitionName, Views.Competitions.CompetitionDateText,
            Views.Competitions.CompetitionLocation, Views.Competitions.CompetitionNation, fis, Views.Competitions.CompetitionCalendarCategory, Views.Competitions.CompetitionFisCode, Views.Competitions.CompetitionSeason)) : []);
        SetupCourseProgress.Update(competition ? RaceSetupChecklist.CourseAndDelegate(new(fis, Views.Competitions.CompetitionCourseName, Views.Competitions.CompetitionHomologation,
            Views.Competitions.CompetitionStartAltitude, Views.Competitions.CompetitionFinishAltitude, Views.Competitions.CompetitionVerticalDrop, Views.Competitions.CompetitionCourseLength,
            Views.Competitions.CompetitionTdLastName, Views.Competitions.CompetitionTdFirstName, Views.Competitions.CompetitionTdNation, Views.Competitions.CompetitionTdNumber)) : []);
        var information = HasSetupCompetition;
        SetupOrganizationProgress.Update(information ? RaceSetupChecklist.Organization(ResultsJury.Select(x => (x.Label, x.LastName)).ToArray(),
            ResultsRuns.Select(x => new RaceSetupChecklist.RunPeople(x.Number, x.Setter.LastName, x.Forerunners.Count)).ToArray()) : []);
        SetupRunsProgress.Update(information ? RaceSetupChecklist.Runs(ResultsRuns.Select(x => new RaceSetupChecklist.RunCourse(x.Number,
            x.Gates, x.TurningGates, x.StartTime, x.Course, x.StartAltitude, x.FinishAltitude, x.Drop, x.Length, x.Homologation)).ToArray(), fis) : []);
        SetupTimingReportProgress.Update(RaceSetupChecklist.TimingReport(Views.Settings.ReportDefaultChief.LastName, Views.Settings.ReportDefaultTimekeeper.LastName,
            Views.Settings.ReportDefaultDevices.Take(6).Select(x => (x.Label, x.Brand, x.Model)).ToArray()));
    }
}

/// <summary>Given and missing parameters of one Race setup tab, for its header chip and tooltip.</summary>
public sealed partial class SetupTabProgress(string name) : ObservableObject
{
    public string Name { get; } = name;
    [ObservableProperty] private int _given;
    [ObservableProperty] private int _total;
    [ObservableProperty] private string _missingText = "";
    public bool IsComplete => Total > 0 && Given == Total;
    public bool IsIncomplete => Total > 0 && Given < Total;
    public string CountText => Total == 0 ? "" : IsComplete ? $"✓ {Given}/{Total}" : $"{Given}/{Total}";
    public ObservableCollection<string> Missing { get; } = [];

    public void Update(IReadOnlyList<SetupItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Given = items.Count(x => x.Given); Total = items.Count;
        var missing = items.Where(x => !x.Given).Select(x => x.Label).ToArray();
        if (!missing.SequenceEqual(Missing)) { Missing.Clear(); foreach (var label in missing) { Missing.Add(label); } }
        MissingText = Total == 0 ? "" : missing.Length == 0 ? "All parameters given." : "Missing: " + string.Join(", ", missing);
        OnPropertyChanged(nameof(IsComplete)); OnPropertyChanged(nameof(IsIncomplete)); OnPropertyChanged(nameof(CountText));
    }
}
