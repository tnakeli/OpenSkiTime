using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class SeriesViewModel
{
    [ObservableProperty] private bool _isSeriesCalendarOpen;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseSeriesCalendarEventCommand))]
    private bool _isSeriesCalendarBusy;
    [ObservableProperty] private string _seriesCalendarSeason = "";
    [ObservableProperty] private string _seriesCalendarStatus = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseSeriesCalendarEventCommand))]
    private FisCalendarEvent? _selectedSeriesCalendarEvent;
    public ObservableCollection<FisCalendarEvent> SeriesCalendarEvents { get; } = [];
    public ObservableCollection<CompetitionValues> SeriesCalendarCompetitions { get; } = [];
    internal IReadOnlyList<FisCalendarEvent> _calendarEvents = [];
    internal IReadOnlyList<CompetitionValues>? _pendingCalendarCompetitions;
    private int _calendarBrowseGeneration;
    private long? _calendarPreviewRevision;

    partial void OnSelectedSeriesCalendarEventChanged(FisCalendarEvent? value)
    {
        SeriesCalendarCompetitions.Clear();
        _calendarPreviewRevision = CurrentSeries?.Revision;
        if (value is null) { return; }
        var existing = IsCreatingNew ? [] : Competitions.Select(x => x.Values).ToArray();
        foreach (var race in FisEventPreparation.Preview(value, existing, out _)) { SeriesCalendarCompetitions.Add(race); }
    }
    internal void FilterSeriesCalendar()
    {
        var selectedId = SelectedSeriesCalendarEvent?.Id;
        SeriesCalendarEvents.Clear();
        foreach (var item in Views.Competitions.SortCalendarEvents(_calendarEvents.Where(x => Views.Competitions.MatchesCalendarTextFilters(x)
            && Views.Competitions._calendarColumnFilters.All(f => f.Value.Contains(CompetitionsViewModel.CalendarValue(x, f.Key))))))
        { SeriesCalendarEvents.Add(item); }
        SelectedSeriesCalendarEvent = SeriesCalendarEvents.FirstOrDefault(x => x.Id == selectedId);
        Views.Competitions.Notify(nameof(CompetitionsViewModel.CalendarFiltersVersion));
    }

    [RelayCommand]
    private async Task BrowseSeriesCalendarAsync()
    {
        if (IsSeriesCalendarBusy) { return; }
        if (!IsSeriesCalendarOpen)
        {
            SeriesCalendarSeason = FisSeason.FromSeries(Season, DateOnly.FromDateTime(DateTime.Today)).ToString(CultureInfo.InvariantCulture);
            Views.Competitions._calendarColumnFilters.Clear();
            Views.Competitions._calendarTextFilters.Clear();
            if (!string.IsNullOrWhiteSpace(Nation)) { Views.Competitions._calendarColumnFilters[CalendarColumn.Nation] = new(StringComparer.OrdinalIgnoreCase) { Nation.Trim() }; }
            IsSeriesCalendarOpen = true;
        }
        var generation = ++_calendarBrowseGeneration;
        var path = workspace.FilePath; var creating = IsCreatingNew; var seasonText = SeriesCalendarSeason;
        IsSeriesCalendarBusy = true; SeriesCalendarStatus = "Loading FIS alpine calendar…";
        try
        {
            if (!int.TryParse(seasonText, NumberStyles.None, CultureInfo.InvariantCulture, out var season))
            { throw new DomainValidationException("Enter the FIS season year."); }
            var calendar = await new FisRaceInformationClient(Views.RaceSetup._informationHttp).GetCalendarAsync(season, Views.Competitors._fisStore.ReadApiKey() ?? "");
            if (generation != _calendarBrowseGeneration || path != workspace.FilePath || creating != IsCreatingNew || seasonText != SeriesCalendarSeason) { return; }
            var events = calendar.Events;
            _calendarEvents = events; FilterSeriesCalendar();
            var skipped = calendar.SkippedRaces == 0 ? ""
                : $" {calendar.SkippedRaces} unreadable calendar race{(calendar.SkippedRaces == 1 ? " was" : "s were")} skipped; add any you need manually.";
            SeriesCalendarStatus = (events.Count == 0 ? "The latest FIS export has no supported alpine events for this season. Check the season or enter the series manually."
                : $"{events.Count} alpine events loaded. Select an event to review its competitions.") + skipped;
        }
        catch (Exception ex) when (ex is DomainValidationException or HttpRequestException or IOException or OperationCanceledException
            or ArgumentException or PlatformNotSupportedException)
        {
            if (generation != _calendarBrowseGeneration) { return; }
            _calendarEvents = []; FilterSeriesCalendar();
            SeriesCalendarStatus = ex is HttpRequestException or OperationCanceledException
                ? "FIS calendar could not be loaded. Retry or enter the series manually." : ex.Message;
        }
        finally { IsSeriesCalendarBusy = false; }
    }

    private static string MissingCodexNote(FisCalendarEvent selected) => selected.MissingCodexCount switch
    {
        0 => "",
        1 => " One race has no FIS codex yet; enter it in Competitions when FIS publishes it.",
        var count => $" {count} races have no FIS codex yet; enter them in Competitions when FIS publishes them."
    };

    private bool CanUseSeriesCalendarEvent => !IsSeriesCalendarBusy && SelectedSeriesCalendarEvent is not null;

    [RelayCommand(CanExecute = nameof(CanUseSeriesCalendarEvent))]
    private async Task UseSeriesCalendarEventAsync()
    {
        if (IsSeriesCalendarBusy || SelectedSeriesCalendarEvent is not { } selected) { return; }
        if (_calendarPreviewRevision != CurrentSeries?.Revision)
        { Views.Window.SetStatus("The series changed after the calendar preview. Select the event again and review the updated preview.", true); return; }
        var preview = SeriesCalendarCompetitions.ToArray();
        IsSeriesCalendarBusy = true;
        var generation = _calendarBrowseGeneration; var path = workspace.FilePath; var creating = IsCreatingNew;
        try
        {
            await Views.Window.GuardAsync(async () =>
            {
                Views.Competitors.EnsureDeskClean();
                await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
                if (Views.Draw.IsDrawBusy || workspace.Timing?.IsActive == true)
                { throw new DomainValidationException("Finish drawing and leave the Timing view before importing the calendar."); }
                if (!await Views.RaceSetup.FlushRaceInformationAsync()) { return; }
                var revision = CurrentSeries?.Revision;
                SeriesCalendarStatus = "Checking selected competition codices…";
                await new FisRaceInformationClient(Views.RaceSetup._informationHttp).ValidateCalendarEventAsync(selected, Views.Competitors._fisStore.ReadApiKey() ?? "");
                if (generation != _calendarBrowseGeneration || path != workspace.FilePath || creating != IsCreatingNew
                    || revision != CurrentSeries?.Revision || SelectedSeriesCalendarEvent != selected)
                { SeriesCalendarStatus = "The series or selection changed. Review the event again before importing."; return; }
                var values = FisEventPreparation.Series(selected, IsCreatingNew, Name, Location, Organizer, Nation);
                if (IsCreatingNew)
                {
                    Name = values.Name; Location = values.Location; Organizer = values.Organizer;
                    StartDateText = FormatDate(values.StartDate); EndDateText = FormatDate(values.EndDate);
                    Nation = values.Nation; Season = values.Season;
                    _pendingCalendarCompetitions = preview;
                    IsSeriesCalendarOpen = false;
                    Views.Window.SetStatus($"FIS event selected with {selected.Competitions.Count} competitions. Review the series fields and create its file. Missing organizer details must be entered manually."
                        + MissingCodexNote(selected));
                }
                else
                {
                    var details = await workspace.ApplyCalendarAsync(values, preview, CurrentSeries!.Revision, Views.Timing.Command());
                    Apply(details);
                    Views.RaceSetup.InvalidateCompetitionInformation(details.Competitions.Select(x => x.Id));
                    if (Views.Competitions._editingCompetitionId is { } id) { Views.Competitions.SelectedCompetition = Competitions.FirstOrDefault(x => x.Id == id); }
                    IsSeriesCalendarOpen = false;
                    Views.Window.SetStatus($"FIS event and {selected.Competitions.Count} competitions saved. Missing TD details remain available for manual review in Competitions."
                        + MissingCodexNote(selected));
                }
            });
            if (Views.Window.IsError) { SeriesCalendarStatus = Views.Window.StatusMessage; }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or PlatformNotSupportedException or ArgumentException)
        {
            Views.Window.SetStatus("FIS calendar validation failed. Retry or enter the series manually; existing data was preserved.", true);
            SeriesCalendarStatus = Views.Window.StatusMessage;
        }
        finally { IsSeriesCalendarBusy = false; }
    }

    [RelayCommand] private void CloseSeriesCalendar() { IsSeriesCalendarOpen = false; ++_calendarBrowseGeneration; }
    private void ResetSeriesCalendar()
    {
        ++_calendarBrowseGeneration; IsSeriesCalendarOpen = false;
        _pendingCalendarCompetitions = null; _calendarEvents = [];
        Views.Competitions._calendarColumnFilters.Clear(); Views.Competitions._calendarTextFilters.Clear(); Views.Competitions._calendarSortColumn = null;
        SeriesCalendarEvents.Clear(); SelectedSeriesCalendarEvent = null;
    }
}
