using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class LateEntryDialog : Window
{
    private sealed record Match(Guid? Id, CompetitorValues Values, FisAthlete? Fis)
    {
        public string Surname => Values.Surname;
        public string FirstName => Values.FirstName;
        public string? Code => Values.FederationCode;
        public string Source => Id is not null ? "Series" : "FIS list";
    }

    private readonly StartListRevision _list = null!;
    private readonly CompetitorDeskDetails _desk = null!;
    private readonly FisPointsList? _fisList;
    private readonly Func<AddLateCompetitor, Task<DeskMutationResult<StartListRevision>>> _save = null!;
    private readonly TimeProvider _clock = TimeProvider.System;
    private Match? _selected;
    private bool _saving;
    private bool IsFis => _list.Plan.Competition.RaceType == RaceType.Fis;

    public LateEntryDialog() => AvaloniaXamlLoader.Load(this);

    internal LateEntryDialog(StartListRevision list, CompetitorDeskDetails desk, FisPointsList? fisList,
        IReadOnlyList<int> otherBibs, string operatorName, bool downstream,
        Func<AddLateCompetitor, Task<DeskMutationResult<StartListRevision>>> save, TimeProvider? clock = null) : this()
    {
        _clock = clock ?? TimeProvider.System;
        _list = list;
        _desk = desk;
        _fisList = fisList;
        _save = save;
        Find<TextBlock>("LateLookupStatus").Text = fisList is null
            ? "Offline FIS lookup is unavailable." : "Offline list " + fisList.DisplayName;
        Find<TextBlock>("LateDownstream").Text = downstream
            ? "A later start list is already prepared. Record the Jury reference and recreate the affected list before timing." : "";
        Find<ComboBox>("LateGender").ItemsSource = new[] { Gender.Female, Gender.Male, Gender.Other };
        var classes = Find<ComboBox>("LateClass");
        classes.ItemsSource = list.Plan.Setup?.Blocks.SelectMany(x => x.Classes).Distinct().ToArray() ?? [""];
        classes.IsEnabled = list.Plan.Setup is not null;
        classes.SelectedIndex = 0;
        Find<TextBox>("LateOperator").Text = operatorName;
        try { Find<TextBox>("LateBib").Text = FisStartOrder.DefaultLateBib(list.Plan, otherBibs).ToString(CultureInfo.InvariantCulture); }
        catch (DomainValidationException) { Find<TextBlock>("LateError").Text = "Choose a free bib below the highest used number."; }
        UseMatch(null);
        Opened += (_, _) => Find<TextBox>("LateSearch").Focus();
        Closing += (_, e) => e.Cancel = _saving;
    }

    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_desk is null) { return; }
        var query = Find<TextBox>("LateSearch").Text?.Trim() ?? "";
        var matches = Find<ListBox>("LateMatches");
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var local = _desk.Competitors.Where(x => words.Length > 0 && words.All(word =>
                $"{x.Values.FederationCode} {x.Values.Surname} {x.Values.FirstName}".Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Take(40).Select(x => new Match(x.Id, x.Values, VerifiedFisMatch(x.Values)));
        var fis = _fisList is null || query.Length == 0 ? [] : _fisList.Search(query).Select(x =>
            new Match(null, new(x.Surname, x.FirstName, x.BirthYear, x.Code, x.Nation, x.Club, x.Gender), x)).ToArray();
        matches.ItemsSource = local.Concat(fis).ToArray();
        matches.IsVisible = query.Length > 0;
    }

    private FisAthlete? VerifiedFisMatch(CompetitorValues saved)
    {
        if (saved.FederationCode is not { } code || _fisList?.Athletes.GetValueOrDefault(code) is not { } fis) { return null; }
        return string.Equals(fis.Surname, saved.Surname, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fis.FirstName, saved.FirstName, StringComparison.OrdinalIgnoreCase)
            && fis.BirthYear == saved.BirthYear && fis.Gender == saved.Gender
            && string.Equals(fis.Nation, saved.Nation, StringComparison.OrdinalIgnoreCase) ? fis : null;
    }

    private void MatchSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (Find<ListBox>("LateMatches").SelectedItem is Match match) { UseMatch(match); }
    }

    // The competitor fields are always editable: a found competitor fills them, and editing any of them makes the entry a
    // manually typed competitor (a new registration without the found record or its points).
    private void IdentityEdited(object? sender, RoutedEventArgs e)
    {
        // TextChanged may arrive after the fields were filled: only a value that differs from the found competitor counts.
        if (_selected?.Values is not { } found || ShowsValues(found)) { return; }
        _selected = null;
        Find<ListBox>("LateMatches").SelectedItem = null;
        ShowPoints(null);
    }

    private void UseMatch(Match? match)
    {
        _selected = match;
        var athlete = match?.Values;
        Find<TextBox>("LateSurname").Text = athlete?.Surname;
        Find<TextBox>("LateFirstName").Text = athlete?.FirstName;
        Find<TextBox>("LateYear").Text = athlete?.BirthYear?.ToString(CultureInfo.InvariantCulture);
        Find<TextBox>("LateCode").Text = athlete?.FederationCode;
        Find<TextBox>("LateNation").Text = athlete?.Nation;
        Find<TextBox>("LateClub").Text = athlete?.Club;
        Find<ComboBox>("LateGender").SelectedItem = athlete?.Gender ?? _list.Plan.Gender;
        if (athlete is not null && _list.Plan.Setup is not null)
        {
            var category = CategoryResolver.Resolve(athlete, _desk.Categories);
            if (_list.Plan.Setup.BlockOf(category) is not null) { Find<ComboBox>("LateClass").SelectedItem = category; }
        }
        ClassChanged(null, null);
        ShowPoints(match);
    }

    private bool ShowsValues(CompetitorValues values)
    {
        bool Same(string name, string? value) => string.Equals(Find<TextBox>(name).Text ?? "", value ?? "", StringComparison.Ordinal);
        return Same("LateSurname", values.Surname) && Same("LateFirstName", values.FirstName)
            && Same("LateYear", values.BirthYear?.ToString(CultureInfo.InvariantCulture)) && Same("LateCode", values.FederationCode)
            && Same("LateNation", values.Nation) && Same("LateClub", values.Club)
            && Equals(Find<ComboBox>("LateGender").SelectedItem, values.Gender ?? _list.Plan.Gender);
    }

    private void ShowPoints(Match? match)
    {
        var (points, info, _) = ResolvePoints(match);
        var value = DisciplinePoints(points);
        var otherEdition = IsFis && value is not null && !_list.Plan.PointsList.IsSameEdition(info?.ToSource());
        Find<TextBlock>("LatePointsStatus").Text = otherEdition
            ? $"{value:0.00} points on {info!.Code}. No verified discipline points on draw edition {_list.Plan.PointsList.Code}."
            : value is { } p ? $"{p:0.00} points · {points!.ListCode}"
            : points is not null ? $"No discipline points on {points.ListCode}." : IsFis ? "No verified discipline points selected." : "";
        var missing = Find<CheckBox>("LateMissingPoints");
        missing.IsChecked = false;
        missing.IsVisible = IsFis && (value is null || otherEdition);
    }

    private decimal? DisciplinePoints(CompetitorFisPoints? points)
        => points?.For(CompetitorFisPoints.DisciplineCode(_list.Plan.Competition.Discipline));

    private (CompetitorFisPoints? Points, FisPointsListInfo? Info, bool FromOffline) ResolvePoints(Match? match)
    {
        var saved = match?.Id is { } id ? _desk.FisPointsOf(id) : null;
        var savedInfo = saved is null ? null : _desk.PointsList(saved.ListCode);
        if (savedInfo is null || (IsFis && saved?.ListCode == CompetitorFisPoints.GeneralListCode))
        { saved = null; savedInfo = null; }
        var list = _fisList;
        if (list is not null && match?.Fis is { } fis)
        {
            var points = CompetitorFisPoints.FromList(list.ListCode, fis.Points);
            var info = new FisPointsListInfo(list.ListCode, list.Name, list.ValidFrom, list.ValidTo, list.PenaltyRules);
            if (saved is null || (IsFis && DisciplinePoints(points) is not null
                && (DisciplinePoints(saved) is null || (_list.Plan.PointsList.IsSameEdition(info.ToSource())
                    && !_list.Plan.PointsList.IsSameEdition(savedInfo?.ToSource())))))
            { return (points, info, true); }
        }
        return (saved, savedInfo, false);
    }

    private void ClassChanged(object? sender, SelectionChangedEventArgs? e)
    {
        if (_list is null) { return; }
        if (Find<ComboBox>("LateClass").SelectedItem is not string category) { return; }
        Find<TextBox>("LatePosition").Text = FisStartOrder.DefaultLatePosition(_list.Plan, category).ToString(CultureInfo.InvariantCulture);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (_saving) { return; }
        _saving = true;
        Find<Button>("SaveLateCompetitor").IsEnabled = false;
        try
        {
            string Read(string name) => Find<TextBox>(name).Text?.Trim() ?? "";
            int Number(string name, string label) => int.TryParse(Read(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : throw new DomainValidationException($"Enter a valid {label}.");
            var athlete = _selected?.Values ?? new CompetitorValues(Read("LateSurname"), Read("LateFirstName"),
                Read("LateYear").Length == 0 ? null : Number("LateYear", "birth year"), Read("LateCode"), Read("LateNation"),
                Read("LateClub"), Find<ComboBox>("LateGender").SelectedItem as Gender?);
            var (points, info, fromOffline) = ResolvePoints(_selected);
            var result = await _save(new(_list.Id, _desk.Revision, _selected?.Id, athlete,
                Find<ComboBox>("LateClass").SelectedItem as string ?? "", Number("LateBib", "bib"), Number("LatePosition", "position"),
                Read("LateOperator"), Read("LateReason"), _clock.GetUtcNow(), Read("LateJuryReference"),
                Find<CheckBox>("LateMissingPoints").IsChecked == true, fromOffline ? points : null, fromOffline ? info : null));
            _saving = false;
            Close(result);
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesConflictException or SeriesFileException)
        { Find<TextBlock>("LateError").Text = ex.Message; }
        finally { _saving = false; Find<Button>("SaveLateCompetitor").IsEnabled = true; }
    }
}
