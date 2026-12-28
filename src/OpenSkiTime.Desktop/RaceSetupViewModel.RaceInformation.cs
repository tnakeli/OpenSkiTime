using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class RaceSetupViewModel
{
    internal HttpClient InformationHttp { get; } = informationHttp ?? new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    private readonly bool _ownsInformationHttp = informationHttp is null;
    private readonly Dictionary<(string?, Guid), (string Category, RacePersonEditor[] Jury, RaceRunEditor[] Runs, string Source)> _informationDrafts = [];
    internal (string?, Guid)? InformationKey { get; private set; }
    // The competition whose race information the editors hold: the Results race, or the race chosen for Organization or
    // Race setup. One competition at a time; every view edits the same editors.
    private CompetitionDetails? _informationCompetition;
    public ObservableCollection<RacePersonEditor> ResultsJury { get; } = [];
    public ObservableCollection<RaceRunEditor> ResultsRuns { get; } = [];
    public ObservableCollection<WeatherPlace> WeatherPlaces { get; } = [];
    public ObservableCollection<WeatherHour> WeatherHours { get; } = [];
    [ObservableProperty] private string _raceInformationStatus = "Changes are saved automatically.";
    [ObservableProperty] private string _raceInformationSource = "";
    [ObservableProperty] private string _resultsPointsValidity = "";
    [ObservableProperty] private string _resultsCourseSummary = "";
    [ObservableProperty] private string _resultsStatistics = "";
    [ObservableProperty] private string _resultsTechnicalDelegateText = "";
    [ObservableProperty] private bool _isInformationBusy;
    [ObservableProperty] private string _weatherLocation = "";
    [ObservableProperty] private WeatherPlace? _selectedWeatherPlace;
    [ObservableProperty] private WeatherHour? _selectedWeatherHour;
    [ObservableProperty] private string _weatherBrowseStatus = "Optional forecast browser. Select a location and hour; enter measured temperatures and snow manually.";
    internal void RememberInformationDraft()
    {
        if (InformationKey is { } key)
        { _informationDrafts[key] = (Views.Results.ResultsCategory, ResultsJury.ToArray(), ResultsRuns.ToArray(), RaceInformationSource); }
    }

    internal void InvalidateCompetitionInformation(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            var key = (workspace.FilePath, id);
            _informationDrafts.Remove(key);
            if (!_pendingInformation.ContainsKey(key)) { _informationBasis.Remove(key); }
            if (InformationKey == key) { StopInformationTracking(); InformationKey = null; _informationCompetition = null; }
        }
    }

    internal async Task LoadRaceInformationAsync(CompetitionDetails competition, Func<bool> stillWanted)
    {
        var key = (workspace.FilePath, competition.Id);
        if (InformationKey != key)
        {
            RememberInformationDraft();
            StopInformationTracking();
            InformationKey = null; _informationCompetition = null;
            SaveJuryToAllRaces = false;
            ResultsJury.Clear(); ResultsRuns.Clear();
            WeatherPlaces.Clear(); WeatherHours.Clear(); SelectedWeatherPlace = null; SelectedWeatherHour = null;
            Views.Results.ResultsCategory = ""; RaceInformationSource = "";
            if ((_pendingInformation.ContainsKey(key) || _informationErrors.ContainsKey(key)) && _informationDrafts.TryGetValue(key, out var draft))
            {
                Views.Results.ResultsCategory = draft.Category; RaceInformationSource = draft.Source;
                foreach (var row in draft.Jury) { ResultsJury.Add(row); }
                foreach (var row in draft.Runs) { ResultsRuns.Add(row); }
            }
            else
            {
                var saved = await workspace.ReadRaceInformationAsync(competition.Id);
                if (!stillWanted() || workspace.FilePath != key.FilePath) { return; }
                var information = (saved?.Values ?? RaceInformation.Empty(competition.Values)).WithCompetitionCourse(competition.Values).WithRunsFor(competition.Values);
                _informationBasis[key] = new(saved?.Revision ?? 0, competition.Values, information);
                Views.Results.ResultsCategory = competition.Values.Calendar?.Category ?? information.Category; RaceInformationSource = information.Source;
                _legacyDelegates[key] = information.Jury.FirstOrDefault(x => x.Function == "TechnicalDelegate")?.Person ?? new("", "", "");
                foreach (var function in RaceInformation.JuryFunctions.Where(x => x != "TechnicalDelegate"))
                { ResultsJury.Add(new(function, information.Jury.FirstOrDefault(x => x.Function == function)?.Person ?? new("", "", ""))); }
                foreach (var run in information.Runs) { ResultsRuns.Add(new(run)); }
                RaceInformationStatus = saved is null ? "Changes are saved automatically."
                    : "All changes saved.";
            }
            InformationKey = key;
            WeatherLocation = competition.Values.Calendar?.Location ?? Views.Series.CurrentSeries?.Values.Location ?? "";
            TrackInformationEditors();
        }
        _informationCompetition = competition;
        var c = competition.Values;
        var td = c.Calendar?.TechnicalDelegate;
        var person = td is null ? _legacyDelegates.GetValueOrDefault(key) ?? new("", "", "") : new FisPerson(td.FirstName, td.LastName, td.Nation, td.Number);
        ResultsTechnicalDelegateText = string.IsNullOrWhiteSpace(person.LastName)
            ? "Technical delegate: enter details in Competitions."
            : $"Technical delegate: {person.LastName} {person.FirstName} ({person.Nation}) · TD {person.Number}";
        ResultsCourseSummary = $"{c.Name} · {c.Date:yyyy-MM-dd} · {c.Discipline} · codex {c.FisCode} · {c.Calendar?.Location ?? Views.Series.CurrentSeries?.Values.Location}";
        Views.Competitors.EnsureFisListLoaded();
        Views.Results.ResultsPointsList = Views.Competitors.FisListDisplay; ResultsPointsValidity = Views.Competitors.FisListValidityText;
    }

    internal RaceInformation CurrentRaceInformation(CompetitionDetails? expected = null)
    {
        var competition = expected ?? _informationCompetition ?? throw new DomainValidationException("Choose a competition.");
        if (InformationKey is not { } key || key != (workspace.FilePath, competition.Id) || _informationCompetition?.Id != competition.Id)
        { throw new DomainValidationException("Wait for race information to load."); }
        var td = competition.Values.Calendar?.TechnicalDelegate;
        var delegatePerson = td is null ? _legacyDelegates.GetValueOrDefault(key) ?? new("", "", "") : new FisPerson(td.FirstName, td.LastName, td.Nation, td.Number);
        var information = new RaceInformation(competition.Values.Calendar?.Category ?? Views.Results.ResultsCategory.Trim().ToUpperInvariant(),
            new[] { new RaceOfficial("TechnicalDelegate", delegatePerson) }.Concat(ResultsJury.Select(x => new RaceOfficial(x.Function, x.Values))).ToArray(),
            ResultsRuns.Select(x => x.Values).ToArray(), RaceInformationSource, RaceCourseDefaults.From(competition.Values));
        information.Validate(competition.Values.RunCount);
        return information;
    }

    [RelayCommand]
    private async Task SearchWeatherPlacesAsync()
    {
        var key = InformationKey;
        await InformationRequestAsync(async () =>
        {
            var places = await new WeatherBrowseClient(InformationHttp).SearchAsync(WeatherLocation);
            if (key != InformationKey) { return; }
            WeatherPlaces.Clear(); WeatherHours.Clear(); SelectedWeatherHour = null;
            foreach (var place in places) { WeatherPlaces.Add(place); }
            SelectedWeatherPlace = null;
            WeatherBrowseStatus = places.Count == 0 ? "No locations found. Refine the location name." : "Select the correct location, then browse today's forecast.";
        });
    }

    partial void OnSelectedWeatherPlaceChanged(WeatherPlace? value) { WeatherHours.Clear(); SelectedWeatherHour = null; }

    [RelayCommand]
    private async Task BrowseWeatherHoursAsync()
    {
        if (SelectedWeatherPlace is not { } place || _informationCompetition is null) { return; }
        var key = InformationKey;
        await InformationRequestAsync(async () =>
        {
            var hours = await new WeatherBrowseClient(InformationHttp).BrowseAsync(place, DateOnly.FromDateTime(DateTime.Now), DateTimeOffset.UtcNow);
            if (key != InformationKey || SelectedWeatherPlace != place) { return; }
            WeatherHours.Clear(); SelectedWeatherHour = null;
            foreach (var hour in hours) { WeatherHours.Add(hour); }
            WeatherBrowseStatus = "Select an hour and apply to a run. Forecast temperature remains separate from measured start/finish temperatures. Open-Meteo (CC BY 4.0).";
        });
    }

    [RelayCommand] private void ApplyWeatherToRun(RaceRunEditor? run)
    {
        if (SelectedWeatherHour is not { } hour || run is null || !ResultsRuns.Contains(run)) { return; }
        try { run.ApplyForecast(hour); }
        catch (DomainValidationException ex) { Views.Window.SetStatus(ex.Message, error: true); }
    }

    private async Task InformationRequestAsync(Func<Task> action)
    {
        if (IsInformationBusy) { return; }
        IsInformationBusy = true;
        try { await action(); }
        catch (Exception ex) when (ex is DomainValidationException or HttpRequestException or IOException or JsonException
            or TaskCanceledException or PlatformNotSupportedException or ArgumentException)
        { Views.Window.SetStatus(ex is TaskCanceledException ? "Information lookup timed out. Retry or enter fields manually."
            : ex is HttpRequestException or JsonException ? "Information lookup failed. Retry or enter fields manually." : ex.Message, error: true); }
        finally { IsInformationBusy = false; }
    }

    internal void ClearInformationSelection()
    {
        StopInformationTracking();
        InformationKey = null;
        _informationCompetition = null;
    }

    internal void ResetForSeries(bool clearDrafts)
    {
        ClearInformationSelection();
        _setupCompetitionId = null;
        if (!clearDrafts) { return; }
        _informationDrafts.Clear();
        _informationBasis.Clear();
        _legacyDelegates.Clear();
    }
}
