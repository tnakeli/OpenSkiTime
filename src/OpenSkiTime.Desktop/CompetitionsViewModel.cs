using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class CompetitionsViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    IFileDialogs dialogs)
    : WorkspaceViewModel(views)
{
    internal Guid? EditingCompetitionId { get; set; }
    private DataGridCollectionView? _competitionView;
    public DataGridCollectionView CompetitionView => _competitionView ??= new(Views.Series.Competitions);
    internal bool IsChangingCompetitionPresentation { get; set; }

    public IReadOnlyList<Discipline> Disciplines { get; } = Enum.GetValues<Discipline>();
    public bool IsCompetitionFis
    {
        get => CompetitionRaceType == RaceType.Fis;
        set => CompetitionRaceType = value ? RaceType.Fis : RaceType.Club;
    }
    [ObservableProperty] private CompetitionDetails? _selectedCompetition;
    [ObservableProperty] private bool _isCompetitionEditing;
    [ObservableProperty] private string _competitionEditorTitle = "Competition";
    [ObservableProperty] private string _competitionName = string.Empty;
    [ObservableProperty] private string _competitionShortLabel = string.Empty;
    [ObservableProperty] private string _competitionDateText = SeriesViewModel.TodayText();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveCourseToAllRacesLabel))]
    private Discipline _competitionDiscipline = Discipline.Slalom;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompetitionFis))]
    [NotifyPropertyChangedFor(nameof(HasCompetitionHomologations))]
    private RaceType _competitionRaceType = RaceType.Fis;
    [ObservableProperty] private int _competitionRunCount = 2;
    [ObservableProperty] private string _competitionFisCode = string.Empty;
    [ObservableProperty] private string _competitionCourseName = string.Empty;
    [ObservableProperty] private bool _saveCourseToAllRaces;
    [ObservableProperty] private bool _saveTdToAllRaces;
    public string SaveCourseToAllRacesLabel => $"Save Course & Homologation to all {CompetitionDiscipline.DisplayName()} races";
    [ObservableProperty] private string _competitionCourseLength = string.Empty;
    [ObservableProperty] private string _competitionStartAltitude = string.Empty;
    [ObservableProperty] private string _competitionFinishAltitude = string.Empty;
    [ObservableProperty] private string _competitionVerticalDrop = string.Empty;
    [ObservableProperty] private string _competitionHomologation = string.Empty;

    partial void OnSelectedCompetitionChanged(CompetitionDetails? value)
    {
        Views.Live.UpdateSelectedCompetitionAnnouncementAvailability();
        if (IsChangingCompetitionPresentation) { return; }
        SaveCourseToAllRaces = false;
        SaveTdToAllRaces = false;
        if (value is null) { return; }
        Views.Competitors.DeskCompetition = value;
        EditingCompetitionId = value.Id;
        CompetitionEditorTitle = "Edit competition";
        CompetitionName = value.Values.Name;
        CompetitionShortLabel = value.Values.ShortLabel;
        CompetitionDateText = SeriesViewModel.FormatDate(value.Values.Date);
        CompetitionDiscipline = value.Values.Discipline;
        CompetitionRaceType = value.Values.RaceType;
        CompetitionRunCount = value.Values.RunCount;
        CompetitionFisCode = value.Values.FisCode ?? string.Empty;
        CompetitionCourseName = value.Values.CourseName ?? string.Empty;
        CompetitionCourseLength = value.Values.CourseLengthMeters?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        CompetitionStartAltitude = value.Values.StartAltitudeMeters?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        CompetitionFinishAltitude = value.Values.FinishAltitudeMeters?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        CompetitionVerticalDrop = value.Values.VerticalDropMeters?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        CompetitionHomologation = value.Values.HomologationNumber ?? string.Empty;
        IsCompetitionEditing = true;
        LoadCompetitionCalendar(value.Values);
    }

    [RelayCommand]
    internal void NewCompetition()
    {
        if (!Views.Series.CanEditCompetitions || Views.Series.IsSavingCompetition) { return; }
        Views.RaceSetup.SelectedCompetitionsTab = 0; // where the new competition is entered
        SaveCourseToAllRaces = false;
        SaveTdToAllRaces = false;
        SelectedCompetition = null;
        EditingCompetitionId = null;
        CompetitionEditorTitle = "New competition";
        CompetitionName = CompetitionShortLabel = CompetitionFisCode = string.Empty;
        CompetitionCourseName = CompetitionStartAltitude = CompetitionFinishAltitude = string.Empty;
        CompetitionVerticalDrop = CompetitionHomologation = string.Empty;
        CompetitionCourseLength = string.Empty;
        CompetitionDateText = Views.Series.StartDateText;
        CompetitionDiscipline = Discipline.Slalom;
        CompetitionRaceType = RaceType.Fis;
        CompetitionRunCount = 2;
        IsCompetitionEditing = true;
        LoadCompetitionCalendar(null);
        // Even an unnamed race can have a date, course or TD draft. Remember the initial form values.
        Views.Edits.NewCompetitionDefaults = DraftCompetition();
        Views.Edits.PublishOpenEdits();
    }

    [RelayCommand]
    private Task SaveCompetitionAsync() => SaveCompetitionCoreAsync(SaveCourseToAllRaces, SaveTdToAllRaces);

    private async Task SaveCompetitionCoreAsync(bool shareCourse, bool shareTd = false)
    {
        if (!Views.Series.CanChangeWorkspace || Views.Window.ChangingSeriesFile) { return; }
        Views.Series.IsSavingCompetition = true;
        try { await SaveDraftAsync(shareCourse, shareTd); }
        finally { Views.Series.IsSavingCompetition = false; }
    }

    private Task SaveDraftAsync(bool shareCourse, bool shareTd)
        => Views.Window.GuardAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            if (!await Views.RaceSetup.FlushRaceInformationAsync() || !await Views.TimingReport.FlushTimingReportAsync()) { return; }
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var current = await Views.Edits.CheckedSeriesAsync(duringCapture: workspace.Timing?.IsActive == true);
            var values = (DraftCompetition() with { IntermediateCount = current.Competitions
                .FirstOrDefault(c => c.Id == EditingCompetitionId)?.Values.IntermediateCount ?? 0 }).Validated();
            var id = EditingCompetitionId;
            var command = Views.Timing.Command();
            var details = await Task.Run(() => workspace.SaveCompetitionAsync(id, values, current.Revision, shareCourse, shareTd, command));
            if (shareCourse || shareTd) { Views.RaceSetup.InvalidateCompetitionInformation(details.Competitions.Select(c => c.Id)); }
            else if (id is { } savedId) { Views.RaceSetup.InvalidateCompetitionInformation([savedId]); }
            Views.Series.Apply(details);
            SelectedCompetition = id is null
                ? details.Competitions.Single(c => c.Values.ShortLabel.Equals(values.ShortLabel, StringComparison.OrdinalIgnoreCase))
                : details.Competitions.FirstOrDefault(c => c.Id == id);
            await Views.Competitors.LoadCompetitorDeskAsync();
            SaveCourseToAllRaces = false;
            SaveTdToAllRaces = false;
            Views.Window.SetStatus((shareCourse, shareTd) switch
            {
                (true, true) => $"Competition saved. Course and homologation saved to all {values.Discipline.DisplayName()} races; TD saved to all races.",
                (true, false) => $"Competition saved. Course and homologation saved to all {values.Discipline.DisplayName()} races.",
                (false, true) => "Competition saved. TD saved to all races.",
                _ => "Competition saved."
            });
        });

    [RelayCommand]
    private async Task RemoveCompetitionAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            if (Views.Series.CurrentSeries is null || EditingCompetitionId is not { } id)
            {
                throw new SeriesFileException("Select a saved competition first.");
            }
            if (!await dialogs.ConfirmRemoveAsync(CompetitionShortLabel)) { return; }
            var details = await workspace.RemoveCompetitionAsync(id, (await Views.Edits.CheckedSeriesAsync()).Revision, Views.Timing.Command());
            Views.RaceSetup.ForgetRaceInformation(id);
            Views.Series.Apply(details);
            SelectedCompetition = null;
            IsCompetitionEditing = false;
            await Views.Competitors.LoadCompetitorDeskAsync();
            Views.Window.SetStatus("Competition removed.");
        });
    }

    // The intermediate count is not edited with the competition: it follows the timing configuration (see
    // ApplyRaceIntermediatesAsync), so a draft keeps the saved count of the series, which timing may have changed.
    private int SavedIntermediateCount() => Views.Series.CurrentSeries?.Competitions.FirstOrDefault(c => c.Id == EditingCompetitionId)?.Values.IntermediateCount ?? 0;

    internal CompetitionValues DraftCompetition() => new(
        CompetitionName, CompetitionShortLabel, SeriesViewModel.AsDate(CompetitionDateText, "Competition date"),
        CompetitionDiscipline, CompetitionRaceType, CompetitionRunCount, SavedIntermediateCount(),
        CompetitionFisCode, CompetitionCourseName,
        OptionalInt(CompetitionStartAltitude, "Start altitude"),
        OptionalInt(CompetitionFinishAltitude, "Finish altitude"),
        OptionalInt(CompetitionVerticalDrop, "Vertical drop"), CompetitionHomologation,
        DraftCompetitionCalendar(), OptionalInt(CompetitionCourseLength, "Course length"));

    private static int? OptionalInt(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) { return null; }
        if (!int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var result))
        {
            throw new DomainValidationException($"{field} must be a whole number.");
        }
        return result;
    }
}
