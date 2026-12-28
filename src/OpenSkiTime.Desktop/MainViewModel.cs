using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public enum WorkspaceSection { Series, Competitions, Competitors, Draw, Timing, Results, TimingReport, Settings, PdfFactory, AuditTrail, RaceSetup }

public sealed partial class MainViewModel(DesktopViewModels views, SeriesWorkspace workspace, IFileDialogs dialogs)
    : WorkspaceViewModel(views)
{
    internal Guid? ActiveRaceId => workspace.Session.Viewed?.CompetitionId;
    internal int ActiveRaceRun => workspace.Session.Viewed?.RunNumber ?? 0;
    private WorkspaceSection _activeRaceSection = WorkspaceSection.Draw;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSeriesSection))]
    [NotifyPropertyChangedFor(nameof(IsCompetitionsSection))]
    [NotifyPropertyChangedFor(nameof(IsCompetitorsSection))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsDrawSection))]
    [NotifyPropertyChangedFor(nameof(IsTimingSection))]
    [NotifyPropertyChangedFor(nameof(IsResultsSection))]
    [NotifyPropertyChangedFor(nameof(IsTimingReportSection))]
    [NotifyPropertyChangedFor(nameof(IsPdfFactorySection))]
    [NotifyPropertyChangedFor(nameof(IsAuditTrailSection))]
    [NotifyPropertyChangedFor(nameof(IsRaceSetupSection))]
    [NotifyPropertyChangedFor(nameof(ActiveRaceLabel))]
    [NotifyPropertyChangedFor(nameof(IsFormSection))]
    private WorkspaceSection _activeSection = WorkspaceSection.Series;
    public bool IsSeriesSection => ActiveSection == WorkspaceSection.Series;
    public bool IsCompetitionsSection => ActiveSection == WorkspaceSection.Competitions;
    public bool IsCompetitorsSection => ActiveSection == WorkspaceSection.Competitors;
    public bool IsRaceSetupSection => ActiveSection == WorkspaceSection.RaceSetup;
    public bool IsSettingsSection => ActiveSection == WorkspaceSection.Settings;
    public bool IsDrawSection => ActiveSection == WorkspaceSection.Draw;
    public bool IsTimingSection => ActiveSection == WorkspaceSection.Timing;
    public bool IsResultsSection => ActiveSection == WorkspaceSection.Results;
    public bool IsTimingReportSection => ActiveSection == WorkspaceSection.TimingReport;
    public bool IsAuditTrailSection => ActiveSection == WorkspaceSection.AuditTrail;
    public bool IsPdfFactorySection => ActiveSection == WorkspaceSection.PdfFactory;
    // Views in the scrolling page; competitors, like the timing and draw views, fill the window instead.
    public bool IsFormSection => !IsCompetitorsSection && !IsDrawSection && !IsTimingSection && !IsResultsSection && !IsTimingReportSection && !IsPdfFactorySection && !IsAuditTrailSection && !IsRaceSetupSection;
    // Title bar heading of the active race: "SL Women / Run 1", only the competition in competition-wide views.
    public string ActiveRaceLabel => ActiveRaceId is { } id && Views.Series.Competitions.FirstOrDefault(c => c.Id == id) is { } race
        ? IsResultsSection || IsTimingReportSection || IsPdfFactorySection ? race.Values.ShortLabel
            : $"{race.Values.ShortLabel} / Run {ActiveRaceRun}" : string.Empty;
    public string ActiveRaceName => ActiveRaceId is { } id && Views.Series.Competitions.FirstOrDefault(c => c.Id == id) is { } race
        ? race.Values.Name : string.Empty;
    public bool ActiveRaceUsesTiming => IsTimingSection || (!IsDrawSection && _activeRaceSection == WorkspaceSection.Timing);
    public DrawDestination? ActiveRaceDestination => ActiveRaceId is { } id
        && Views.Series.Competitions.FirstOrDefault(c => c.Id == id) is { } race
            ? new(race, ActiveRaceRun) : null;
    public bool IsActiveRaceDestination(Guid competitionId, int run, WorkspaceSection section)
        => ActiveRaceId == competitionId && ActiveRaceRun == run && _activeRaceSection == section;

    internal void SetActiveRace(CompetitionDetails competition, int run, WorkspaceSection section)
    {
        if (ActiveRaceId is not null && (ActiveRaceId != competition.Id || ActiveRaceRun != run))
        { Views.Window.AutomaticBackup?.RequestBoundary(); }
        workspace.Session.View(new(competition.Id, run));
        _activeRaceSection = section;
        OnPropertyChanged(nameof(ActiveRaceLabel));
        OnPropertyChanged(nameof(ActiveRaceName));
    }

    internal void ClearActiveRace()
    {
        workspace.Session.View(null);
        _activeRaceSection = WorkspaceSection.Draw;
        OnPropertyChanged(nameof(ActiveRaceLabel));
        OnPropertyChanged(nameof(ActiveRaceName));
    }

    [RelayCommand] internal async Task ShowSeriesAsync() { if (await ConfirmLeavingTimingAsync()) { SwitchSection(WorkspaceSection.Series); } }
    [RelayCommand] internal async Task ShowCompetitionsAsync()
    {
        if (!await ConfirmLeavingTimingAsync()) { return; }
        SwitchSection(WorkspaceSection.Competitions);
        if (IsCompetitionsSection && Views.RaceSetup.IsOrganizationTab) { await Views.RaceSetup.LoadSetupCompetitionAsync(Views.RaceSetup.SetupCompetitionToShow()); }
    }
    [RelayCommand] internal async Task ShowCompetitorsAsync() { if (await ConfirmLeavingTimingAsync()) { SwitchSection(WorkspaceSection.Competitors); } }
    [RelayCommand] internal async Task ShowResultsAsync()
    {
        if (!await ConfirmLeavingTimingAsync()) { return; }
        // Race information edited in Race setup or Organization is saved before Results shows its own race.
        if (!await Views.RaceSetup.FlushRaceInformationAsync()) { return; }
        SwitchSection(WorkspaceSection.Results);
        if (!IsResultsSection) { return; }
        await Views.Timing.TimingListeningTask; // capture of the view just left has ended
        var selected = Views.Series.FisCompetitions.FirstOrDefault(x => x.Id == ActiveRaceId)
            ?? Views.Series.FisCompetitions.FirstOrDefault();
        await Views.Results.SelectResultsCompetitionAsync(selected);
    }
    [RelayCommand] private Task ShowSettingsAsync() => ShowSettingsTabAsync(null);

    // Opens Settings, on the given tab when one is named, after confirming to leave Timing with racers on course.
    internal async Task ShowSettingsTabAsync(int? tab)
    {
        if (!await ConfirmLeavingTimingAsync()) { return; }
        if (tab is { } selected) { Views.Settings.SelectedSettingsTab = selected; }
        _ = Views.Window.GetAutomaticBackupSettings();
        SwitchSection(WorkspaceSection.Settings);
        if (IsSettingsSection) { Views.Competitors.RefreshFisSettingsStatus(); Views.Settings.RefreshLivePublisherKeyStatus(); Views.Settings.LiveRadioKeyProvider ??= Views.Settings.LiveRadioKeyChoices[0]; Views.Settings.RefreshLiveRadioKeyStatus(); }
    }

    internal void SwitchSection(WorkspaceSection section)
    {
        if ((section is WorkspaceSection.Competitions or WorkspaceSection.Competitors or WorkspaceSection.RaceSetup or WorkspaceSection.Draw or WorkspaceSection.Timing or WorkspaceSection.Results or WorkspaceSection.TimingReport) && !Views.Series.CanEditCompetitions) { return; }
        if (Views.Draw.IsDrawBusy) { return; }
        if (section != ActiveSection && !Views.Draw.CanLeaveDrawInput()) { return; }
        if (section != ActiveSection && Views.Competitors.HasDeskDrafts
            && section != WorkspaceSection.Settings
            && !(ActiveSection == WorkspaceSection.Settings && section == WorkspaceSection.Competitors))
        {
            Views.Window.SetStatus("Save or discard unsaved changes before leaving this view.", error: true);
            return;
        }
        ActiveSection = section;
        if (section == WorkspaceSection.Competitions && Views.Series.Competitions.Count == 0 && !Views.Competitions.IsCompetitionEditing) { Views.Competitions.NewCompetition(); }
    }

    partial void OnActiveSectionChanged(WorkspaceSection value)
    {
        Views.Window.Notify(nameof(WindowViewModel.WindowTitle));
        workspace.Session.TimingVisible = value == WorkspaceSection.Timing;
        Views.Timing.UpdateTimingListening();
        Views.Settings.CheckForUpdatesOnAboutOpened();
    }

    internal void SelectCompetition(CompetitionDetails competition, int? run = null)
        => SetActiveRace(competition, run ?? (ActiveRaceId == competition.Id ? ActiveRaceRun : 1), _activeRaceSection);
}
