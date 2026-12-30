using System.Globalization;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class SeriesViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    IFileDialogs dialogs, RecentSeriesStore? recentSeriesStore)
    : WorkspaceViewModel(views)
{
    internal static readonly string[] s_dateFormats = ["dd.MM.yyyy", "d.M.yyyy"];
    internal RecentSeriesStore RecentSeriesStore { get; } = recentSeriesStore ?? new();
    private ObservableCollection<string>? _recentFiles;
    public ObservableCollection<string> RecentFiles => _recentFiles ??= new(RecentSeriesStore.Load());
    // The saved series as this application knows it; its revision is what the next save is checked against.
    internal SeriesDetails? CurrentSeries => workspace.Session.Series;
    // The opening of the file whose series the views show (RaceSession.Generation).
    internal long ShownGeneration { get; private set; }

    public ObservableCollection<CompetitionDetails> Competitions { get; } = [];
    public ObservableCollection<CompetitionDetails> FisCompetitions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingSeries))]
    [NotifyPropertyChangedFor(nameof(CanEditCompetitions))]
    [NotifyPropertyChangedFor(nameof(CanUpdateFromSkiAlpPro))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingSeries))]
    [NotifyPropertyChangedFor(nameof(CanEditCompetitions))]
    [NotifyPropertyChangedFor(nameof(CanUpdateFromSkiAlpPro))]
    private bool _isCreatingNew = true;

    public bool IsEditingSeries => IsOpen && !IsCreatingNew;
    public bool CanEditCompetitions => IsEditingSeries;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _location = string.Empty;
    [ObservableProperty] private string _organizer = string.Empty;
    [ObservableProperty] private string _startDateText = TodayText();
    [ObservableProperty] private string _endDateText = TodayText();
    [ObservableProperty] private string _nation = "FIN";
    [ObservableProperty] private string _season = FisSeason.SeriesLabel(DateOnly.FromDateTime(DateTime.Today));

    [RelayCommand]
    private async Task NewSeriesAsync()
    {
        if (CanChangeWorkspace && await Views.Navigation.ConfirmLeavingTimingAsync() && CanChangeWorkspace) { StartNewSeries(); }
    }

    private void StartNewSeries()
    {
        if (!Views.Draw.CanLeaveDrawInput()) { return; }
        if (Views.Competitors.HasDeskDrafts)
        {
            Views.Window.SetStatus("Save or discard unsaved changes before starting a new series.", error: true);
            return;
        }
        IsCreatingNew = true;
        ResetSeriesCalendar();
        Views.Navigation.ActiveSection = WorkspaceSection.Series;
        Name = Location = Organizer = string.Empty;
        Season = FisSeason.SeriesLabel(DateOnly.FromDateTime(DateTime.Today));
        StartDateText = EndDateText = TodayText();
        Nation = "FIN";
        Views.Competitions.IsCompetitionEditing = false;
        Views.Window.SetStatus("Enter the weekend details, then choose where to save its file.");
    }

    [RelayCommand]
    private void CancelNewSeries()
    {
        if (CurrentSeries is not null)
        {
            Apply(CurrentSeries);
            IsCreatingNew = false;
        }
        else
        {
            Views.Window.SetStatus("No series file is open.");
        }
    }

    [RelayCommand]
    private async Task CreateSeriesAsync()
    {
        await Views.Window.ChangeSeriesFileAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            var values = DraftSeries().Validated();
            var path = await dialogs.ChooseNewAsync(SafeFileName(values.Name));
            if (path is null) { return; }
            if (workspace.IsOpen && !await Views.Window.FinishOpenSeriesAsync()) { return; }
            // Every season starts with its age classes; the rules can be changed or replaced in Competitors.
            var create = Views.Timing.Command();
            var races = PendingCalendarCompetitions?.ToArray();
            await CreateAndShowSeriesAsync(async () => await workspace.CreateSeasonAsync(path, values, races, create), create);
        });
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeWorkspace))]
    [NotifyPropertyChangedFor(nameof(IsSaving))]
    private bool _isSavingNewSeries;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeWorkspace))]
    [NotifyPropertyChangedFor(nameof(IsSaving))]
    private bool _isSavingCompetition;

    public bool IsSaving => IsSavingNewSeries || IsSavingCompetition;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeWorkspace))]
    private bool _isOpeningSeries;

    public bool CanChangeWorkspace => !IsSaving && !IsOpeningSeries && !Views.Control.ChangingEventFromClient;

    internal async Task CreateAndShowSeriesAsync(Func<Task<SeriesDetails?>> create, CommandContext? desktopCommand = null)
    {
        var previous = CurrentSeries;
        IsSavingNewSeries = true;
        try
        {
            // The local FIS archive is independent of the new database. Read both before
            // populating the views, which need the points list for the first race.
            var creation = Task.Run(create);
            await Task.WhenAll(creation, Views.Competitors.LoadCachedListAsync());
            var details = await creation ?? throw new SeriesFileException("No event series was created.");
            if (desktopCommand is not null) { Views.Window.RecordFileChange(previous, details, desktopCommand); }
            await ShowCreatedSeriesAsync(details);
        }
        finally { IsSavingNewSeries = false; }
    }

    private async Task ShowCreatedSeriesAsync(SeriesDetails details)
    {
        Views.Window.FileLabel = workspace.FilePath ?? Views.Window.FileLabel;
        var (backupReady, previousBackupFinished) = Views.Window.ChangeSeriesBackup(newlyCreated: true);
        await backupReady;
        Apply(details);
        IsOpen = true;
        IsCreatingNew = false;
        await Views.Competitors.LoadCompetitorDeskAsync();
        Views.RaceSetup.SelectedCompetitionsTab = 0;
        Views.Navigation.SwitchSection(WorkspaceSection.Competitions);
        RememberCurrentFile();
        Views.Window.SetStatus("Event series created and saved.");
        await previousBackupFinished;
    }

    [RelayCommand]
    private async Task OpenSeriesAsync()
    {
        await Views.Window.ChangeSeriesFileAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            var path = await dialogs.ChooseOpenAsync();
            if (path is null) { return; }
            await OpenPathAsync(path);
        });
    }

    [RelayCommand]
    internal async Task OpenRecentSeriesAsync(string path)
    {
        await Views.Window.ChangeSeriesFileAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            if (!File.Exists(path))
            {
                RecentFiles.Remove(path);
                throw new SeriesFileException("That recent event file was not found. Use Open file to locate it.");
            }
            await OpenPathAsync(path);
        });
    }

    private async Task OpenPathAsync(string path)
    {
        IsOpeningSeries = true;
        try { await OpenAndShowSeriesAsync(path); }
        finally { IsOpeningSeries = false; }
    }

    private async Task OpenAndShowSeriesAsync(string path)
    {
        if (workspace.IsOpen && !await Views.Window.FinishOpenSeriesAsync()) { return; }
        await Views.Timing.TimingListeningTask;
        SeriesDetails details;
        var previous = CurrentSeries;
        try { details = await workspace.OpenAsync(path); }
        catch (SeriesUpgradeRequiredException)
        {
            if (!await dialogs.ConfirmUpgradeAsync(Path.GetFileName(path)))
            {
                Views.Window.SetStatus("The event series was not opened. The file was not changed.");
                return;
            }
            await workspace.UpgradeAsync(path);
            details = await workspace.OpenAsync(path);
        }
        Views.Window.RecordFileChange(previous, details);
        await ShowOpenedSeriesAsync(details);
    }

    internal async Task ShowOpenedSeriesAsync(SeriesDetails details)
    {
        var (backupReady, previousBackupFinished) = Views.Window.ChangeSeriesBackup();
        Views.Navigation.ClearActiveRace();
        Views.Timing.ResetTimingUi();
        Apply(details);
        await backupReady;
        IsOpen = true;
        IsCreatingNew = false;
        await Views.Competitors.LoadCompetitorDeskAsync();
        Views.RaceSetup.SelectedCompetitionsTab = 0;
        Views.Navigation.ActiveSection = WorkspaceSection.Competitions;
        RememberCurrentFile();
        Views.Window.SetStatus("Event series opened.");
        await previousBackupFinished;
    }

    private void RememberCurrentFile()
    {
        if (workspace.FilePath is not { } path) { return; }
        for (var index = RecentFiles.Count - 1; index >= 0; index--)
        {
            if (string.Equals(RecentFiles[index], path, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                RecentFiles.RemoveAt(index);
            }
        }
        RecentFiles.Insert(0, path);
        while (RecentFiles.Count > 10) { RecentFiles.RemoveAt(RecentFiles.Count - 1); }
        try { RecentSeriesStore.Record(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed convenience-list write must not invalidate an opened event file.
        }
    }

    [RelayCommand]
    private async Task CloseSeriesAsync()
    {
        await Views.Window.ChangeSeriesFileAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            if (!await Views.Window.FinishOpenSeriesAsync()) { return; }
            var previous = CurrentSeries;
            await workspace.CloseAsync();
            Views.Window.RecordFileChange(previous, null);
            await ShowClosedSeriesAsync();
        });
    }

    internal async Task ShowClosedSeriesAsync()
    {
        var backupFinished = Views.Window.ChangeSeriesBackup().PreviousFinished;
        Views.RaceSetup.ResetForSeries(clearDrafts: false);
        Views.Navigation.ClearActiveRace();
        Views.Timing.ResetTimingUi();
        Views.PdfFactory.ClearCustomPdfs();
        Views.Draw.ResetForSeries(clearRows: true);
        Views.Competitors.ClearCompetitorDesk();
        Competitions.Clear();
        FisCompetitions.Clear();
        Views.Results.ResultsCompetition = null;
        Views.Competitions.SelectedCompetition = null;
        Views.Competitions.IsCompetitionEditing = false;
        IsOpen = false;
        Views.Navigation.ActiveSection = WorkspaceSection.Series;
        Views.Window.FileLabel = "No series file open";
        StartNewSeries();
        Views.Window.SetStatus("Event series closed. All completed changes are saved.");
        await backupFinished;
    }

    [RelayCommand]
    private async Task SaveSeriesAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            if (!await Views.RaceSetup.FlushRaceInformationAsync() || !await Views.TimingReport.FlushTimingReportAsync()) { return; }
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var revision = (await Views.Edits.CheckedSeriesAsync()).Revision;
            var details = await workspace.SaveSeriesAsync(DraftSeries(), revision, Views.Timing.Command());
            Apply(details);
            Views.Window.SetStatus("Event series saved.");
        });
    }

    [RelayCommand]
    private async Task BackupAsync()
    {
        if (!CanChangeWorkspace) { return; }
        await Views.Window.GuardAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            if (CurrentSeries is null) { throw new SeriesFileException("Open an event series first."); }
            if (!await Views.RaceSetup.FlushRaceInformationAsync() || !await Views.TimingReport.FlushTimingReportAsync()) { return; }
            var path = await dialogs.ChooseBackupAsync(SafeFileName(CurrentSeries.Values.Name));
            if (path is null) { return; }
            await workspace.BackupAsync(path);
            Views.Window.SetStatus($"Portable backup saved to {path}");
        });
    }

    private SeriesValues DraftSeries() => new(Name, Location, Organizer,
        AsDate(StartDateText, "Start date"), AsDate(EndDateText, "End date"), Nation, Season);

    internal static DateOnly AsDate(string text, string label)
    {
        if (!DateOnly.TryParseExact(text, s_dateFormats, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date))
        {
            throw new DomainValidationException($"{label} must be a valid date in DD.MM.YYYY format.");
        }

        return date;
    }

    internal static string FormatDate(DateOnly date)
        => date.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);

    internal static string TodayText()
        => FormatDate(DateOnly.FromDateTime(DateTime.Today));

    internal static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    internal void Apply(SeriesDetails details)
    {
        workspace.Session.Adopt(details);
        Views.Edits.ShownSeries = details;
        // Another file, or the same one opened again: nothing from before may stay on screen.
        if (ShownGeneration != workspace.Session.Generation)
        {
            ShownGeneration = workspace.Session.Generation;
            Views.RaceSetup.ResetForSeries(clearDrafts: true);
            ResetSeriesCalendar();
            Views.Navigation.ClearActiveRace();
            Views.Timing.ResetTimingUi();
            Views.Draw.ResetForSeries(clearRows: false);
            Views.Competitors.IsFisPanelOpen = false;
            Views.Competitors.IsFissiApiPanelOpen = false;
            Views.Competitors.ClearFissiApiRaces();
            Views.Competitors.FisEffectiveDateText = string.Empty;
        }
        var deskCompetitionId = Views.Competitors.DeskCompetition?.Id;
        Name = details.Values.Name;
        Location = details.Values.Location;
        Organizer = details.Values.Organizer;
        StartDateText = FormatDate(details.Values.StartDate);
        EndDateText = FormatDate(details.Values.EndDate);
        Nation = details.Values.Nation;
        Season = details.Values.Season;
        Competitions.Clear();
            FisCompetitions.Clear();
        foreach (var competition in details.Competitions)
        {
            Competitions.Add(competition);
            if (competition.Values.RaceType == RaceType.Fis) { FisCompetitions.Add(competition); }
        }
        Views.Navigation.Notify(nameof(MainViewModel.ActiveRaceLabel));
        Views.Navigation.Notify(nameof(MainViewModel.ActiveRaceName));
        Views.Competitors.DeskCompetition = Competitions.FirstOrDefault(x => x.Id == deskCompetitionId) ?? Competitions.FirstOrDefault();
        Views.Window.FileLabel = workspace.FilePath ?? "No series file open";
        Views.RaceSetup.RestoreSetupCompetition();
    }

    /// <summary>
    /// Season labels around the series start date for the editable series season field. The typed season is always
    /// one of them: removing the selected item would make the combo box clear the operator's text.
    /// </summary>
    public ChoiceList<string> SeriesSeasonChoices { get; } = new(FisReferenceData.SeriesSeasonChoices(DateOnly.FromDateTime(DateTime.Today)));

    partial void OnStartDateTextChanged(string value) => SyncSeriesSeasonChoices(dateChanged: true);
    partial void OnSeasonChanged(string value) => SyncSeriesSeasonChoices();

    private void SyncSeriesSeasonChoices(bool dateChanged = false)
    {
        DateOnly? date = DateOnly.TryParseExact(StartDateText, s_dateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : null;
        var wanted = FisReferenceData.SeriesSeasonChoices(date).ToList();
        if (!string.IsNullOrWhiteSpace(Season) && !wanted.Contains(Season)) { wanted.Add(Season); }
        wanted.Sort(StringComparer.Ordinal);
        SeriesSeasonChoices.Sync(wanted, immediate: dateChanged, newValue: Season);
    }

    /// <summary>
    /// FIS calendar seasons around today, plus the season being browsed, so the calendar season choice never loses
    /// its selection.
    /// </summary>
    public ChoiceList<string> SeriesCalendarSeasonChoices { get; } = new(FisReferenceData.SeasonChoices(DateOnly.FromDateTime(DateTime.Today), null));

    partial void OnSeriesCalendarSeasonChanged(string value)
        => SeriesCalendarSeasonChoices.Sync(FisReferenceData.SeasonChoices(DateOnly.FromDateTime(DateTime.Today), value),
            newValue: value);
}
