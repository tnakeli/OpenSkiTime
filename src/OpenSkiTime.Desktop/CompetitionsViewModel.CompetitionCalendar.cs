using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class CompetitionsViewModel
{
    [ObservableProperty] private string _competitionSeason = "";
    [ObservableProperty] private string _competitionLocation = "";
    [ObservableProperty] private string _competitionNation = "";
    [ObservableProperty] private string _competitionCalendarCategory = "";
    [ObservableProperty] private string _competitionGender = "";
    [ObservableProperty] private string _competitionTdLastName = "";
    [ObservableProperty] private string _competitionTdFirstName = "";
    [ObservableProperty] private string _competitionTdNation = "";
    [ObservableProperty] private string _competitionTdNumber = "";
    [ObservableProperty] private string _competitionTdOriginalName = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompetitionCalendarStatus))]
    private string _competitionCalendarStatus = "";
    public bool HasCompetitionCalendarStatus => !string.IsNullOrWhiteSpace(CompetitionCalendarStatus);
    [ObservableProperty] private bool _isCompetitionDataBusy;
    internal string CompetitionCalendarSource { get; set; } = "";
    internal int? CompetitionCalendarRaceId { get; set; }
    // Shown as Women / Men / Mixed; the series file and FIS messages keep the calendar codes W / M / A.
    public IReadOnlyList<string> CompetitionGenders { get; } = CompetitionGenderLabels.Choices;

    private void LoadCompetitionCalendar(CompetitionValues? values)
    {
        var c = values?.Calendar;
        SelectedCompetitionHomologation = null; CompetitionHomologations.Clear(); _homologationContext = null;
        OnPropertyChanged(nameof(HasCompetitionHomologations));
        CompetitionHomologationStatus = "";
        var date = values?.Date ?? SeriesViewModel.AsDate(CompetitionDateText, "Competition date");
        CompetitionSeason = (c?.Season ?? FisSeason.FromSeries(Views.Series.CurrentSeries?.Values.Season ?? Views.Series.Season, date)).ToString(CultureInfo.InvariantCulture);
        CompetitionLocation = c?.Location ?? Views.Series.CurrentSeries?.Values.Location ?? "";
        CompetitionNation = c?.Nation ?? Views.Series.CurrentSeries?.Values.Nation ?? "";
        CompetitionCalendarCategory = c?.Category ?? ""; CompetitionGender = CompetitionGenderLabels.Format(c?.Gender);
        CompetitionTdLastName = c?.TechnicalDelegate?.LastName ?? "";
        CompetitionTdFirstName = c?.TechnicalDelegate?.FirstName ?? "";
        CompetitionTdNation = c?.TechnicalDelegate?.Nation ?? "";
        CompetitionTdNumber = c?.TechnicalDelegate?.Number ?? "";
        CompetitionTdOriginalName = c?.TechnicalDelegate?.OriginalName ?? "";
        CompetitionCalendarSource = c?.Source ?? "";
        CompetitionCalendarRaceId = c?.RaceId;
        CompetitionCalendarStatus = "";
    }

    private CompetitionCalendarData DraftCompetitionCalendar()
    {
        if (!int.TryParse(CompetitionSeason, NumberStyles.None, CultureInfo.InvariantCulture, out var season))
        { throw new DomainValidationException("Enter the FIS season as a year, for example 2027."); }
        // The unedited form is also a draft. CompetitionValues.Validated checks the calendar on save.
        return new CompetitionCalendarData(season, CompetitionLocation, CompetitionNation, CompetitionCalendarCategory,
            CompetitionGenderLabels.ToCode(CompetitionGender), new(CompetitionTdLastName, CompetitionTdFirstName, CompetitionTdNation, CompetitionTdNumber,
                string.IsNullOrWhiteSpace(CompetitionTdFirstName) || string.IsNullOrWhiteSpace(CompetitionTdLastName) ? CompetitionTdOriginalName : ""),
            CompetitionCalendarSource, CompetitionCalendarRaceId);
    }

    [RelayCommand]
    private async Task GetCompetitionDataAsync()
    {
        if (IsCompetitionDataBusy || !IsCompetitionFis || !IsCompetitionEditing) { return; }
        var path = workspace.FilePath; var id = EditingCompetitionId;
        var codex = CompetitionFisCode.Trim(); var seasonText = CompetitionSeason;
        IsCompetitionDataBusy = true;
        CompetitionCalendarStatus = "Fetching competition data…";
        try
        {
            if (!int.TryParse(seasonText, NumberStyles.None, CultureInfo.InvariantCulture, out var season))
            { throw new DomainValidationException("Enter the FIS season year first."); }
            var data = await new FisRaceInformationClient(Views.RaceSetup.InformationHttp).GetCompetitionAsync(season, codex,
                Views.Competitors.FisStore.ReadApiKey() ?? "", DateOnly.FromDateTime(DateTime.UtcNow));
            if (!Views.Series.CanChangeWorkspace || Views.Window.ChangingSeriesFile || workspace.FilePath != path ||
                EditingCompetitionId != id || CompetitionFisCode.Trim() != codex || CompetitionSeason != seasonText)
            { return; }
            var draft = new CompetitionValues(CompetitionName, CompetitionShortLabel, data.Competition.Date, CompetitionDiscipline,
                RaceType.Fis, CompetitionRunCount, SavedIntermediateCount(), codex, CompetitionCourseName,
                OptionalInt(CompetitionStartAltitude, "Start altitude"), OptionalInt(CompetitionFinishAltitude, "Finish altitude"),
                OptionalInt(CompetitionVerticalDrop, "Drop"), CompetitionHomologation, null, OptionalInt(CompetitionCourseLength, "Course length"));
            var values = FisEventPreparation.Competition(data, draft, id is null, season, codex, CompetitionLocation, CompetitionNation,
                new(CompetitionTdLastName, CompetitionTdFirstName, CompetitionTdNation, CompetitionTdNumber, CompetitionTdOriginalName));
            // Stage the complete validated response, then use the existing transactional competition save.
            CompetitionName = values.Name; CompetitionShortLabel = values.ShortLabel; CompetitionDateText = SeriesViewModel.FormatDate(values.Date);
            CompetitionDiscipline = values.Discipline; CompetitionRunCount = values.RunCount;
            LoadCompetitionCalendar(values);
            await SaveCompetitionCoreAsync(false);
            CompetitionCalendarStatus = Views.Window.IsError ? "Competition data could not be saved. " + Views.Window.StatusMessage : data.Note + " Saved in the event file.";
        }
        catch (Exception ex) when (ex is DomainValidationException or HttpRequestException or IOException or OperationCanceledException
            or PlatformNotSupportedException or ArgumentException)
        {
            CompetitionCalendarStatus = ex is HttpRequestException or OperationCanceledException
                ? "FIS lookup failed or timed out. Existing fields were preserved; retry or enter data manually." : ex.Message;
            Views.Window.SetStatus(CompetitionCalendarStatus, error: true);
        }
        finally { IsCompetitionDataBusy = false; }
    }
}
