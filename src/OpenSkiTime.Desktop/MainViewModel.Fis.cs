using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed record FisSearchResult(FisAthlete Athlete)
{
    public string Display => $"{Athlete.Code}   {Athlete.Surname}, {Athlete.FirstName}   {Athlete.BirthYear}   {Athlete.Nation}   "
        + $"SL {Point("SL")}  GS {Point("GS")}";

    private string Point(string discipline) => Athlete.Points is not null
        && Athlete.Points.TryGetValue(discipline, out var value)
        ? value.ToString("0.00", CultureInfo.InvariantCulture) : "—";
}

public sealed partial class MainViewModel
{
    private readonly FisLocalStore _fisStore = fisStore ?? new();
    private readonly FisPointsDownloader _fisDownloader = new(new HttpClient { Timeout = TimeSpan.FromMinutes(2) });
    private FisPointsList? _fisList;
    private bool _fisCacheLoaded;

    [ObservableProperty] private bool _isFisPanelOpen;
    [ObservableProperty] private bool _isFisBusy;
    [ObservableProperty] private string _fisApiKeyInput = string.Empty;
    [ObservableProperty] private string _fisApiKeyStatus = "Not configured";
    [ObservableProperty] private string _fisApiKeyWatermark = "FIS API key";
    [ObservableProperty] private string _fisMemberTokenInput = string.Empty;
    [ObservableProperty] private string _fisMemberTokenStatus = "Not configured";
    [ObservableProperty] private string _fisMemberTokenWatermark = "Personal access token";
    [ObservableProperty] private string _fissiApiKeyInput = string.Empty;
    [ObservableProperty] private string _fissiApiKeyStatus = "Not configured";
    [ObservableProperty] private string _fissiApiKeyWatermark = "regs.fissi.fi API key";
    [ObservableProperty] private string _fissiYouthApiKeyInput = string.Empty;
    [ObservableProperty] private string _fissiYouthApiKeyStatus = "Not configured";
    [ObservableProperty] private string _fissiYouthApiKeyWatermark = "regs-youth.fissi.fi API key";
    [ObservableProperty] private string _fisListDisplay = "No FIS points list downloaded";
    [ObservableProperty] private string _fisListValidityText = string.Empty;
    [ObservableProperty] private string _fisEffectiveDateText = string.Empty;
    [ObservableProperty] private string _fisSearchText = string.Empty;
    [ObservableProperty] private FisSearchResult? _selectedFisSearchResult;
    public ObservableCollection<FisSearchResult> FisSearchResults { get; } = [];
    private readonly List<FisSearchResult> _selectedFisSearchResults = [];

    public void SetSelectedFisSearchResults(IEnumerable<FisSearchResult> results)
    {
        _selectedFisSearchResults.Clear();
        _selectedFisSearchResults.AddRange(results);
        SelectedFisSearchResult = _selectedFisSearchResults.FirstOrDefault();
    }

    private void RefreshFisSettingsStatus()
    {
        EnsureReportSettingsLoaded();
        try
        {
            var configured = _fisStore.HasApiKey();
            FisApiKeyStatus = configured ? "Saved for this Windows user" : "Not configured";
            FisApiKeyWatermark = configured ? "••••••••••••" : "FIS API key";
            var tokenConfigured = _fisStore.HasMemberToken();
            FisMemberTokenStatus = tokenConfigured ? "Saved for this Windows user" : "Not configured";
            FisMemberTokenWatermark = tokenConfigured ? "••••••••••••" : "Personal access token";
            var fissiConfigured = _fisStore.HasFissiApiKey();
            FissiApiKeyStatus = fissiConfigured ? "Saved for this Windows user" : "Not configured";
            FissiApiKeyWatermark = fissiConfigured ? "••••••••••••" : "regs.fissi.fi API key";
            var youthConfigured = _fisStore.HasFissiYouthApiKey();
            FissiYouthApiKeyStatus = youthConfigured ? "Saved for this Windows user" : "Not configured";
            FissiYouthApiKeyWatermark = youthConfigured ? "••••••••••••" : "regs-youth.fissi.fi API key";
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            FisApiKeyStatus = "Credential store unavailable";
            FisApiKeyWatermark = "FIS API key";
            FisMemberTokenStatus = "Credential store unavailable";
            FisMemberTokenWatermark = "Personal access token";
            FissiApiKeyStatus = "Credential store unavailable";
            FissiApiKeyWatermark = "regs.fissi.fi API key";
            FissiYouthApiKeyStatus = "Credential store unavailable";
            FissiYouthApiKeyWatermark = "regs-youth.fissi.fi API key";
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFisMemberToken()
    {
        try
        {
            _fisStore.SaveMemberToken(FisMemberTokenInput);
            FisMemberTokenInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("FIS Member Section token saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFisMemberToken()
    {
        try
        {
            _fisStore.RemoveMemberToken();
            FisMemberTokenInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("FIS Member Section token removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFisApiKey()
    {
        try
        {
            _fisStore.SaveApiKey(FisApiKeyInput);
            FisApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("FIS API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFisApiKey()
    {
        try
        {
            _fisStore.RemoveApiKey();
            FisApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("FIS API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFissiApiKey()
    {
        try
        {
            _fisStore.SaveFissiApiKey(FissiApiKeyInput);
            FissiApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("regs.fissi.fi API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFissiApiKey()
    {
        try
        {
            _fisStore.RemoveFissiApiKey();
            FissiApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("regs.fissi.fi API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFissiYouthApiKey()
    {
        try
        {
            _fisStore.SaveFissiYouthApiKey(FissiYouthApiKeyInput);
            FissiYouthApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("regs-youth.fissi.fi API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFissiYouthApiKey()
    {
        try
        {
            _fisStore.RemoveFissiYouthApiKey();
            FissiYouthApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            SetStatus("regs-youth.fissi.fi API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    partial void OnIsFisPanelOpenChanged(bool value)
    {
        if (!value) { return; }
        if (FisEffectiveDateText.Length == 0)
        {
            var date = Competitions.Count > 0
                ? Competitions.Min(x => x.Values.Date) : DateOnly.FromDateTime(DateTime.Today);
            FisEffectiveDateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        EnsureFisListLoaded();
    }

    private void EnsureFisListLoaded()
    {
        if (_fisCacheLoaded) { return; }
        _fisCacheLoaded = true;
        try
        {
            var bytes = _fisStore.LoadList();
            _fisList = bytes is null ? null : FisPointsListReader.Read(bytes);
            ShowFisListInfo();
            RefreshFisSearch();
        }
        catch (Exception ex) when (ex is IOException or DomainValidationException)
        {
            _fisList = null;
            FisListDisplay = "Cached FIS list cannot be read";
            FisListValidityText = string.Empty;
            SetStatus(ex.Message, error: true);
        }
    }

    // FIS lists whose points are staged in the grid; saved with the points so the series keeps their validity and rules.
    private readonly Dictionary<string, FisPointsListInfo> _stagedPointsLists = new(StringComparer.OrdinalIgnoreCase);

    private CompetitorFisPoints StagePoints(FisPointsList list, FisAthlete? athlete, decimal? general = null)
    {
        _stagedPointsLists[list.ListCode] = new FisPointsListInfo(list.ListCode, list.Name, list.ValidFrom, list.ValidTo, list.PenaltyRules);
        // A Points value typed in or imported for the competitor stays when the FIS list is updated.
        return CompetitorFisPoints.FromList(list.ListCode, athlete?.Points) with { All = general };
    }

    // A changed Code takes that athlete's points from the loaded list (a staged change); the saved Code restores the
    // saved points. Without a loaded list the previous athlete's points must not stay with the new Code: they are cleared.
    private void UpdateFisPoints(CompetitorGridRow row)
    {
        var code = row.FederationCode.Trim();
        if (row.SavedValues is { } saved && code == (saved.FederationCode ?? string.Empty)) { row.FisPoints = row.SavedFisPoints; return; }
        if (_fisList is not { } list || code.Length == 0)
        {
            if (row.FisPoints is not null)
            {
                row.FisPoints = null;
                SetStatus(code.Length == 0 ? "FIS code cleared: the competitor's FIS points are cleared too."
                    : "FIS code changed without a loaded FIS list: the previous points are cleared. Load the list and use Update from FIS list for this athlete's points.");
            }
            return;
        }
        row.FisPoints = StagePoints(list, list.Athletes.TryGetValue(code, out var athlete) ? athlete : null);
    }

    [RelayCommand]
    private async Task DownloadFisListAsync()
    {
        if (IsFisBusy) { return; }
        IsFisBusy = true;
        try
        {
            if (!DateOnly.TryParseExact(FisEffectiveDateText.Trim(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw new DomainValidationException("Use YYYY-MM-DD for the effective date.");
            }
            var key = _fisStore.ReadApiKey();
            if (string.IsNullOrEmpty(key))
            {
                throw new DomainValidationException("Set the FIS API key in Settings first.");
            }
            SetStatus("Downloading FIS points list…");
            var bytes = await _fisDownloader.DownloadAsync(date, key);
            var parsed = FisPointsListReader.Read(bytes);
            if (date < parsed.ValidFrom || date > parsed.ValidTo)
            {
                throw new DomainValidationException("Downloaded FIS list is not effective on the selected date.");
            }
            await _fisStore.SaveListAsync(bytes);
            _fisList = parsed;
            _fisCacheLoaded = true;
            ShowFisListInfo();
            RefreshFisSearch();
            SetStatus($"Downloaded {parsed.DisplayName}. {parsed.Athletes.Count} athletes available offline. "
                + "Use Update from FIS list to update the competitors' points, then Save.");
        }
        catch (Exception ex) when (ex is DomainValidationException or IOException or HttpRequestException
            or TaskCanceledException or PlatformNotSupportedException)
        {
            SetStatus(ex is TaskCanceledException ? "FIS download timed out." : ex.Message, error: true);
        }
        finally { IsFisBusy = false; }
    }

    partial void OnFisSearchTextChanged(string value)
    {
        _selectedFisSearchResults.Clear();
        SelectedFisSearchResult = null;
        RefreshFisSearch();
    }

    [RelayCommand]
    private void ClearFisSearch() => FisSearchText = string.Empty;

    private void ShowFisListInfo()
    {
        FisListDisplay = _fisList?.DisplayName ?? "No FIS points list downloaded";
        FisListValidityText = _fisList is null ? string.Empty
            : $"Effective {_fisList.ValidFrom:yyyy-MM-dd}–{_fisList.ValidTo:yyyy-MM-dd}";
    }

    private void RefreshFisSearch()
    {
        FisSearchResults.Clear();
        if (_fisList is null || FisSearchText.Trim().Length < 2) { return; }
        foreach (var athlete in _fisList.Search(FisSearchText.Trim()))
        {
            FisSearchResults.Add(new FisSearchResult(athlete));
        }
    }

    // Unsaved rows are updated too (for example competitors just read from regs.fissi.fi), so they can be completed
    // before the first Save. Every change stays staged: Undo restores the saved values.
    [RelayCommand]
    private void StageFisUpdates()
    {
        if (_fisList is null) { SetStatus("Download a FIS points list first.", error: true); return; }
        var groups = _allCompetitorRows.Where(x => !x.IsPlaceholder && !x.IsPendingDelete
            && !string.IsNullOrWhiteSpace(x.FederationCode))
            .GroupBy(x => x.FederationCode.Trim(), StringComparer.OrdinalIgnoreCase).ToArray();
        var staged = 0;
        var ambiguous = 0;
        var notOnList = 0;
        _suspendDeskChangeLog = true;
        try
        {
            foreach (var group in groups)
            {
                if (group.Count() != 1) { ambiguous++; continue; }
                var row = group.Single();
                // Captured first: a Code normalized below (spaces, capitals) restages the points without the typed Points.
                var points = row.FisPoints;
                // A typed Points value stays only with the athlete it was typed for: points restored for the previous Code
                // of a changed row must not pass to the new athlete.
                var general = string.Equals(row.FisPointsCode, group.Key, StringComparison.OrdinalIgnoreCase) ? points?.All : null;
                // Points come from this list; a Code that is not on it has no points on this list.
                if (!_fisList.Athletes.TryGetValue(group.Key, out var athlete))
                {
                    row.FisPoints = StagePoints(_fisList, null, general);
                    if (row.IsFisPointsChanged && !Equals(points, row.FisPoints)) { notOnList++; }
                    continue;
                }
                var identity = ApplyFisValues(row, athlete);
                row.FisPoints = StagePoints(_fisList, athlete, general);
                if (identity || !Equals(points, row.FisPoints)) { staged++; }
            }
        }
        finally { _suspendDeskChangeLog = false; }
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        SetStatus($"FIS list {_fisList.ListCode}: {staged} competitors updated"
            + (notOnList > 0 ? $", {notOnList} not on the list (points cleared)" : "")
            + (ambiguous > 0 ? $"; {ambiguous} duplicate Codes skipped" : "") + ". Review the highlighted cells, then Save.");
    }

    [RelayCommand]
    private void StageSelectedFisAthlete()
    {
        var athletes = (_selectedFisSearchResults.Count > 0 ? _selectedFisSearchResults
            : SelectedFisSearchResult is { } selected ? [selected] : [])
            .Select(x => x.Athlete).DistinctBy(x => x.Code).ToArray();
        if (athletes.Length == 0) { return; }
        var added = 0;
        var skipped = 0;
        _suspendDeskChangeLog = true;
        try
        {
            foreach (var athlete in athletes)
            {
                if (_allCompetitorRows.Any(x => !x.IsPlaceholder && !x.IsPendingDelete
                    && string.Equals(x.FederationCode.Trim(), athlete.Code, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    continue;
                }
                var row = new CompetitorGridRow();
                FillGridEntries(row);
                SubscribeRow(row);
                _allCompetitorRows.Add(row);
                row.FederationCode = athlete.Code;
                ApplyFisValues(row, athlete);
                added++;
            }
        }
        finally { _suspendDeskChangeLog = false; }
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        SetStatus($"FIS: {added} competitor(s) ready to save; {skipped} existing Codes skipped.");
    }

    // Returns true when a value of the row changed.
    private bool ApplyFisValues(CompetitorGridRow row, FisAthlete athlete)
    {
        if (string.IsNullOrWhiteSpace(athlete.Surname)) { return false; }
        var before = Snapshot(row);
        row.FederationCode = athlete.Code;
        row.Surname = athlete.Surname;
        if (athlete.FirstName.Length > 0) { row.FirstName = athlete.FirstName; }
        if (athlete.BirthYear is { } year) { row.BirthYearText = year.ToString(CultureInfo.InvariantCulture); }
        if (athlete.Gender is { } gender) { row.GenderText = GenderLabels.Format(gender); }
        if (athlete.Nation is { Length: 3 } nation) { row.Nation = nation; }
        if (!string.IsNullOrWhiteSpace(athlete.Club)) { row.Club = athlete.Club; }
        // The name now comes from the FIS list: a note about a name split or a missing identifier no longer applies.
        row.NoteText = string.Empty;
        UpdateCategory(row);
        return Snapshot(row) != before;
    }

    // The typed text: an unsaved row may hold a value that is not valid yet.
    private static (string, string, string, string, string, string, string) Snapshot(CompetitorGridRow row)
        => (row.FederationCode, row.Surname, row.FirstName, row.BirthYearText, row.GenderText, row.Nation, row.Club);
}
