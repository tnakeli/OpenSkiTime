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

public sealed partial class CompetitorsViewModel
{
    internal FisLocalStore FisStore { get; } = fisStore ?? new();
    internal HttpClient PointsHttp { get; } = informationHttp ?? new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromMinutes(2) };
    private volatile FisPointsList? _fisList;
    internal FisPointsList? FisList => _fisList;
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

    internal void RefreshFisSettingsStatus()
    {
        Views.Settings.EnsureReportSettingsLoaded();
        try
        {
            var configured = FisStore.HasApiKey();
            FisApiKeyStatus = configured ? "Saved for this Windows user" : "Not configured";
            FisApiKeyWatermark = configured ? "••••••••••••" : "FIS API key";
            var tokenConfigured = FisStore.HasMemberToken();
            FisMemberTokenStatus = tokenConfigured ? "Saved for this Windows user" : "Not configured";
            FisMemberTokenWatermark = tokenConfigured ? "••••••••••••" : "Personal access token";
            var fissiConfigured = FisStore.HasFissiApiKey();
            FissiApiKeyStatus = fissiConfigured ? "Saved for this Windows user" : "Not configured";
            FissiApiKeyWatermark = fissiConfigured ? "••••••••••••" : "regs.fissi.fi API key";
            var youthConfigured = FisStore.HasFissiYouthApiKey();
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
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFisMemberToken()
    {
        try
        {
            FisStore.SaveMemberToken(FisMemberTokenInput);
            FisMemberTokenInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("FIS Member Section token saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFisMemberToken()
    {
        try
        {
            FisStore.RemoveMemberToken();
            FisMemberTokenInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("FIS Member Section token removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFisApiKey()
    {
        try
        {
            FisStore.SaveApiKey(FisApiKeyInput);
            FisApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("FIS API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFisApiKey()
    {
        try
        {
            FisStore.RemoveApiKey();
            FisApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("FIS API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFissiApiKey()
    {
        try
        {
            FisStore.SaveFissiApiKey(FissiApiKeyInput);
            FissiApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("regs.fissi.fi API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFissiApiKey()
    {
        try
        {
            FisStore.RemoveFissiApiKey();
            FissiApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("regs.fissi.fi API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void SaveFissiYouthApiKey()
    {
        try
        {
            FisStore.SaveFissiYouthApiKey(FissiYouthApiKeyInput);
            FissiYouthApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("regs-youth.fissi.fi API key saved in Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void RemoveFissiYouthApiKey()
    {
        try
        {
            FisStore.RemoveFissiYouthApiKey();
            FissiYouthApiKeyInput = string.Empty;
            RefreshFisSettingsStatus();
            Views.Window.SetStatus("regs-youth.fissi.fi API key removed from Windows Credential Manager.");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex.Message, error: true);
        }
    }

    partial void OnIsFisPanelOpenChanged(bool value)
    {
        if (!value) { return; }
        if (FisEffectiveDateText.Length == 0)
        {
            var date = Views.Series.Competitions.Count > 0
                ? Views.Series.Competitions.Min(x => x.Values.Date) : DateOnly.FromDateTime(DateTime.Today);
            FisEffectiveDateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        EnsureFisListLoaded();
    }

    internal void EnsureFisListLoaded()
    {
        if (!_fisCacheLoaded) { ApplyCachedList(ReadCachedList()); }
    }

    internal async Task LoadCachedListAsync()
    {
        if (!_fisCacheLoaded) { ApplyCachedList(await Task.Run(ReadCachedList)); }
    }

    private (FisPointsList? List, string? Error) ReadCachedList()
    {
        try
        {
            var bytes = FisStore.LoadList();
            return (bytes is null ? null : FisPointsListReader.Read(bytes), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DomainValidationException)
        {
            return (null, ex.Message);
        }
    }

    private void ApplyCachedList((FisPointsList? List, string? Error) cached)
    {
        // A list installed while the read was in flight takes precedence.
        if (_fisCacheLoaded) { return; }
        _fisCacheLoaded = true;
        _fisList = cached.List;
        if (cached.Error is { } error)
        {
            FisListDisplay = "Cached FIS list cannot be read";
            FisListValidityText = string.Empty;
            Views.Window.SetStatus(error, error: true);
            return;
        }
        ShowFisListInfo();
        RefreshFisSearch();
    }

    // FIS lists whose points are staged in the grid; saved with the points so the series keeps their validity and rules.
    private readonly Dictionary<string, FisPointsListInfo> _stagedPointsLists = new(StringComparer.OrdinalIgnoreCase);

    private CompetitorFisPoints StagePoints(FisPointsList list, FisAthlete? athlete, decimal? general = null)
    {
        _stagedPointsLists[list.ListCode] = list.Info;
        // A Points value typed in or imported for the competitor stays when the FIS list is updated.
        return FisPointsUpdate.Points(list, athlete, general);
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
                Views.Window.SetStatus(code.Length == 0 ? "FIS code cleared: the competitor's FIS points are cleared too."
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
            var key = FisStore.ReadApiKey();
            if (string.IsNullOrEmpty(key))
            {
                throw new DomainValidationException("Set the FIS API key in Settings first.");
            }
            Views.Window.SetStatus("Downloading FIS points list…");
            var bytes = await new FisPointsDownloader(PointsHttp).DownloadAsync(date, key);
            var parsed = FisPointsListReader.ReadEffective(bytes, date);
            await FisStore.SaveListAsync(bytes);
            _fisList = parsed;
            _fisCacheLoaded = true;
            ShowFisListInfo();
            RefreshFisSearch();
            Views.Window.SetStatus($"Downloaded {parsed.DisplayName}. {parsed.Athletes.Count} athletes available offline. "
                + "Use Update from FIS list to update the competitors' points, then Save.");
        }
        catch (Exception ex) when (ex is DomainValidationException or IOException or HttpRequestException
            or TaskCanceledException or PlatformNotSupportedException)
        {
            Views.Window.SetStatus(ex is TaskCanceledException ? "FIS download timed out." : ex.Message, error: true);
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

    internal void ShowFisListInfo()
    {
        FisListDisplay = _fisList?.DisplayName ?? "No FIS points list downloaded";
        FisListValidityText = _fisList is null ? string.Empty
            : $"Effective {_fisList.ValidFrom:yyyy-MM-dd}–{_fisList.ValidTo:yyyy-MM-dd}";
    }

    internal void RefreshFisSearch()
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
        if (_fisList is null) { Views.Window.SetStatus("Download a FIS points list first.", error: true); return; }
        var groups = AllCompetitorRows.Where(x => !x.IsPlaceholder && !x.IsPendingDelete
            && !string.IsNullOrWhiteSpace(x.FederationCode))
            .GroupBy(x => x.FederationCode.Trim(), StringComparer.OrdinalIgnoreCase).ToArray();
        var staged = 0;
        var ambiguous = 0;
        var notOnList = 0;
        SuspendChangeLog = true;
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
        finally { SuspendChangeLog = false; }
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        Views.Window.SetStatus($"FIS list {_fisList.ListCode}: {staged} competitors updated"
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
        SuspendChangeLog = true;
        try
        {
            foreach (var athlete in athletes)
            {
                if (AllCompetitorRows.Any(x => !x.IsPlaceholder && !x.IsPendingDelete
                    && string.Equals(x.FederationCode.Trim(), athlete.Code, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    continue;
                }
                var row = new CompetitorGridRow();
                FillGridEntries(row);
                SubscribeRow(row);
                AllCompetitorRows.Add(row);
                row.FederationCode = athlete.Code;
                ApplyFisValues(row, athlete);
                added++;
            }
        }
        finally { SuspendChangeLog = false; }
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        Views.Window.SetStatus($"FIS: {added} competitor(s) ready to save; {skipped} existing Codes skipped.");
    }

    // Returns true when a value of the row changed.
    private bool ApplyFisValues(CompetitorGridRow row, FisAthlete athlete)
    {
        if (FisIdentity.From(athlete) is not { } identity) { return false; }
        var before = Snapshot(row);
        row.FederationCode = identity.Code;
        row.Surname = identity.Surname;
        if (identity.FirstName is { } first) { row.FirstName = first; }
        if (identity.BirthYear is { } year) { row.BirthYearText = year.ToString(CultureInfo.InvariantCulture); }
        if (identity.Gender is { } gender) { row.GenderText = GenderLabels.Format(gender); }
        if (identity.Nation is { } nation) { row.Nation = nation; }
        if (identity.Club is { } club) { row.Club = club; }
        // The name now comes from the FIS list: a note about a name split or a missing identifier no longer applies.
        row.NoteText = string.Empty;
        UpdateCategory(row);
        return Snapshot(row) != before;
    }

    // The typed text: an unsaved row may hold a value that is not valid yet.
    private static (string, string, string, string, string, string, string) Snapshot(CompetitorGridRow row)
        => (row.FederationCode, row.Surname, row.FirstName, row.BirthYearText, row.GenderText, row.Nation, row.Club);

    internal void UseCachedList(FisPointsList parsed)
    {
        _fisList = parsed;
        _fisCacheLoaded = true;
    }
}
