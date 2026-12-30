using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class CompetitorsViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    IFileDialogs dialogs, IEntryExchange? entryExchange, FisLocalStore? fisStore,
    CategoryRulePresetStore? categoryRulePresetStore, HttpClient? informationHttp)
    : WorkspaceViewModel(views), IDisposable
{
    internal CompetitorDeskDetails? ShownDesk
    {
        get;
        set { field = value; RefreshAliases(); }
    }

    internal void RefreshAliases() => OnPropertyChanged(nameof(SelectedAliases));

    public string? SelectedAliases
    {
        get
        {
            if (!Views.Control.AiPseudonyms || !Views.Control.AiControlEnabled || SelectedCompetitorRow?.Id is not { } id ||
                ShownDesk?.Competitors.FirstOrDefault(x => x.Id == id) is not { } saved) { return null; }
            var aliases = workspace.Session.Aliases;
            var person = aliases.Competitor(id);
            return aliases.Club(saved.Values.Club) is { } club ? $"{person}    {club}" : person;
        }
    }
    internal List<CompetitorGridRow> AllCompetitorRows { get; } = [];
    private readonly SemaphoreSlim _deskCommitGate = new(1, 1);
    internal CategoryRulePresetStore CategoryRulePresetStore { get; } = categoryRulePresetStore ?? new();
    internal bool SuspendChangeLog { get; set; }
    private string? _competitorSortKey;
    private bool _competitorSortDescending;

    public ObservableCollection<CompetitorGridRow> VisibleCompetitors { get; } = [];
    public ObservableCollection<DeskChangeLogEntry> DeskChangeLog { get; } = [];
    public ObservableCollection<CategoryRuleDetails> CategoryRules { get; } = [];
    public ChoiceList<string> CategoryPresetNames { get; } = [];
    [ObservableProperty] private string _categoryPresetName = CategoryRulePreset.DefaultName;
    public IReadOnlyList<string> CategoryGenderOptions { get; } = ["Any", "Women", "Men"];
    public bool HasDeskChangeLog => DeskChangeLog.Count > 0;
    public string UnsavedChangesText => DeskChangeLog.Count is 0 ? "All changes saved"
        : $"{DeskChangeLog.Count} unsaved change{(DeskChangeLog.Count == 1 ? "" : "s")}";
    public string ChangeReviewButtonText => IsChangeReviewOpen ? "Hide undo" : "Undo";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangeReviewButtonText))]
    private bool _isChangeReviewOpen;

    [RelayCommand]
    private void ToggleChangeReview() => IsChangeReviewOpen = !IsChangeReviewOpen;

    private CompetitionDetails? _deskCompetition;
    public CompetitionDetails? DeskCompetition
    {
        get => _deskCompetition;
        set
        {
            if (_deskCompetition?.Id != value?.Id && HasDeskDrafts)
            {
                Views.Window.SetStatus("Save or discard unsaved changes before switching competitions.", error: true);
                OnPropertyChanged(nameof(DeskCompetition));
                return;
            }
            SetProperty(ref _deskCompetition, value);
        }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedAliases))]
    private CompetitorGridRow? _selectedCompetitorRow;
    [ObservableProperty] private CategoryRuleDetails? _selectedCategoryRule;
    [ObservableProperty] private string _categoryLabel = string.Empty;
    [ObservableProperty] private string _categoryMinYearText = string.Empty;
    [ObservableProperty] private string _categoryMaxYearText = string.Empty;
    [ObservableProperty] private string _categoryGenderText = "Any";
    [ObservableProperty] private string _categoryOrderText = "0";
    internal string NewCategoryOrder { get; private set; } = "0";

    partial void OnSelectedCategoryRuleChanged(CategoryRuleDetails? value)
    {
        if (value is null || Views.Edits.ApplyingSavedData) { return; }
        CategoryLabel = value.Values.Label;
        CategoryMinYearText = value.Values.BirthYearMin.ToString(CultureInfo.InvariantCulture);
        CategoryMaxYearText = value.Values.BirthYearMax.ToString(CultureInfo.InvariantCulture);
        CategoryGenderText = value.Values.Gender is null ? "Any" : GenderLabels.Format(value.Values.Gender);
        CategoryOrderText = value.Values.DisplayOrder.ToString(CultureInfo.InvariantCulture);
    }

    internal bool HasDeskDrafts => AllCompetitorRows.Any(x => x.HasPendingChanges);

    internal void EnsureDeskClean(bool includeDrawInput = true)
    {
        if (Views.Edits.HasEditConflict) { throw new DomainValidationException("Resolve the conflicting changes first."); }
        if (includeDrawInput && Views.Draw.HasUnsavedRunInput)
        { throw new DomainValidationException("Create the start list to save the Run 1 input, or discard changes before changing the event file."); }
        if (HasDeskDrafts)
        {
            throw new DomainValidationException("Save or discard unsaved changes before changing the event file or competitions.");
        }
    }

    internal async Task LoadCompetitorDeskAsync()
    {
        await LoadCachedListAsync();
        var selectedId = SelectedCompetitorRow?.Id;
        ShownDesk = Views.Series.IsSaving
            ? await Task.Run(() => workspace.ReadCompetitorDeskAsync())
            : await workspace.ReadCompetitorDeskAsync();
        SelectedExportRows.Clear();
        CategoryRules.Clear();
        foreach (var rule in ShownDesk.Categories) { CategoryRules.Add(rule); }
        AllCompetitorRows.Clear();
        foreach (var competitor in ShownDesk.Competitors)
        {
            var row = CompetitorGridRow.From(competitor, ShownDesk.FisPointsOf(competitor.Id));
            FillGridEntries(row);
            SubscribeRow(row);
            UpdateCategory(row);
            AllCompetitorRows.Add(row);
        }
        AddPlaceholder();
        RefreshVisibleCompetitors();
        SelectedCompetitorRow = VisibleCompetitors.FirstOrDefault(x => x.Id == selectedId);
        RebuildChangeLog();
    }

    internal void ClearCompetitorDesk()
    {
        IsFisPanelOpen = false;
        IsFissiApiPanelOpen = false;
        ClearFissiApiRaces();
        FisEffectiveDateText = string.Empty;
        ShownDesk = null;
        SelectedExportRows.Clear();
        AllCompetitorRows.Clear();
        VisibleCompetitors.Clear();
        _competitorColumnFilters.Clear(); _competitorSortKey = null;
        SelectedCompetitorRow = null;
        DeskCompetition = null;
        CategoryRules.Clear();
        ImportWarnings.Clear();
        RebuildChangeLog();
    }

    internal void FillGridEntries(CompetitorGridRow row)
    {
        row.GridEntries.Clear();
        foreach (var competition in Views.Series.Competitions)
        {
            var entry = ShownDesk?.Participations.FirstOrDefault(x => x.CompetitorId == row.Id
                && x.CompetitionId == competition.Id);
            var choice = new CompetitionEntryChoice(competition, entry?.Participates ?? false, entry?.ImportedBib);
            row.GridEntries.Add(choice);
            choice.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(CompetitionEntryChoice.IsParticipating)) { return; }
                row.NotifyDraftChanged();
                if (row.IsPlaceholder && row.HasTypedContent)
                {
                    row.IsPlaceholder = false;
                    AddPlaceholder();
                    VisibleCompetitors.Add(AllCompetitorRows[^1]);
                }
                UpdateCategory(row);
                if (!SuspendChangeLog) { RebuildChangeLog(); }
            };
        }
    }

    internal void SubscribeRow(CompetitorGridRow row)
    {
        row.PropertyChanged += (_, args) => OnGridRowChanged(row, args);
    }

    private void OnGridRowChanged(CompetitorGridRow row, PropertyChangedEventArgs args)
    {
        if (Views.Edits.ApplyingSavedData) { return; }
        if (args.PropertyName is not (nameof(CompetitorGridRow.Surname) or nameof(CompetitorGridRow.FirstName)
            or nameof(CompetitorGridRow.BirthYearText) or nameof(CompetitorGridRow.GenderText)
            or nameof(CompetitorGridRow.Nation) or nameof(CompetitorGridRow.Club)
            or nameof(CompetitorGridRow.FederationCode) or nameof(CompetitorGridRow.IsPendingDelete)
            or nameof(CompetitorGridRow.FisPoints))) { return; }
        if (row.IsPlaceholder && row.HasTypedContent)
        {
            row.IsPlaceholder = false;
            AddPlaceholder();
            VisibleCompetitors.Add(AllCompetitorRows[^1]);
        }
        UpdateCategory(row);
        if (args.PropertyName == nameof(CompetitorGridRow.FederationCode)) { UpdateFisPoints(row); }
        if (!SuspendChangeLog) { RebuildChangeLog(); }
    }

    private void AddPlaceholder()
    {
        var row = new CompetitorGridRow { IsPlaceholder = true };
        FillGridEntries(row);
        SubscribeRow(row);
        AllCompetitorRows.Add(row);
    }

    internal void UpdateCategory(CompetitorGridRow row)
    {
        if (row.IsPlaceholder) { return; }
        try { row.Category = CategoryResolver.Resolve(row.Draft(), CategoryRules); }
        catch (DomainValidationException) { row.Category = "Review fields"; }
    }

    [RelayCommand]
    private void UpdateCategories()
    {
        foreach (var row in AllCompetitorRows) { UpdateCategory(row); }
        RefreshVisibleCompetitors();
        var count = AllCompetitorRows.Count(x => !x.IsPlaceholder);
        var unresolved = AllCompetitorRows.Count(x => !x.IsPlaceholder
            && x.Category is "Unclassified" or "Ambiguous" or "Review fields");
        Views.Window.SetStatus($"Categories updated for {count} competitor{(count == 1 ? "" : "s")}. {unresolved} need review.");
    }

    private void RefreshVisibleCompetitors()
    {
        var source = AllCompetitorRows.Where(row => row.IsPlaceholder
            || MatchesCompetitorColumnFilters(row));
        source = _competitorSortKey is { } sortKey
            ? _competitorSortDescending
                ? source.OrderBy(x => x.IsPlaceholder).ThenByDescending(x => SortValue(x, sortKey), CompetitorSortComparer.Instance)
                : source.OrderBy(x => x.IsPlaceholder).ThenBy(x => SortValue(x, sortKey), CompetitorSortComparer.Instance)
            : source.OrderBy(x => x.IsPlaceholder).ThenBy(x => x.Surname).ThenBy(x => x.FirstName);
        var selected = SelectedCompetitorRow;
        VisibleCompetitors.Clear();
        foreach (var row in source) { VisibleCompetitors.Add(row); }
        SelectedCompetitorRow = selected is not null && VisibleCompetitors.Contains(selected) ? selected : null;
    }

    public void SortCompetitors(string key, bool descending)
    {
        _competitorSortKey = key;
        _competitorSortDescending = descending;
        RefreshVisibleCompetitors();
    }

    private static object? SortValue(CompetitorGridRow row, string key) => key switch
    {
        nameof(CompetitorGridRow.FederationCode) => row.FederationCode,
        nameof(CompetitorGridRow.Surname) => row.Surname,
        nameof(CompetitorGridRow.FirstName) => row.FirstName,
        nameof(CompetitorGridRow.BirthYearText) => int.TryParse(row.BirthYearText, out var year) ? year : null,
        nameof(CompetitorGridRow.GenderText) => row.GenderText,
        nameof(CompetitorGridRow.Nation) => row.Nation,
        nameof(CompetitorGridRow.Club) => row.Club,
        nameof(CompetitorGridRow.Category) => row.Category,
        nameof(CompetitorGridRow.PointsText) => row.FisPoints?.All,
        nameof(CompetitorGridRow.FisDh) => row.FisDh,
        nameof(CompetitorGridRow.FisSg) => row.FisSg,
        nameof(CompetitorGridRow.FisSl) => row.FisSl,
        nameof(CompetitorGridRow.FisGs) => row.FisGs,
        nameof(CompetitorGridRow.FisAc) => row.FisAc,
        _ when key.StartsWith("entry:", StringComparison.Ordinal) && Guid.TryParse(key[6..], out var id)
            => row.GridEntries.FirstOrDefault(x => x.CompetitionId == id)?.IsParticipating,
        _ => null,
    };

    private sealed class CompetitorSortComparer : IComparer<object?>
    {
        public static CompetitorSortComparer Instance { get; } = new();
        public int Compare(object? x, object? y)
        {
            if (x is null) { return y is null ? 0 : 1; }
            if (y is null) { return -1; }
            return x is string left && y is string right
                ? StringComparer.CurrentCultureIgnoreCase.Compare(left, right)
                : Comparer<object>.Default.Compare(x, y);
        }
    }

    internal void RebuildChangeLog()
    {
        DeskChangeLog.Clear();
        foreach (var row in AllCompetitorRows.Where(x => x.HasPendingChanges))
        {
            var label = ((row.FederationCode.Length > 0 ? row.FederationCode : "—") + " "
                + (row.Surname.Length > 0 ? row.Surname : "—")).Trim();
            if (row.IsPendingDelete)
            {
                DeskChangeLog.Add(new DeskChangeLogEntry(row.LocalId, DeskChangeKind.Delete, null, null,
                    $"{label} · Delete: present → removed"));
                continue;
            }
            if (row.Id is null)
            {
                DeskChangeLog.Add(new DeskChangeLogEntry(row.LocalId, DeskChangeKind.Add, null, null,
                    $"{label} · Add: — → new competitor"));
                continue;
            }
            AddFieldChange(row, nameof(CompetitorGridRow.Surname), row.IsSurnameChanged, "Surname", label);
            AddFieldChange(row, nameof(CompetitorGridRow.FirstName), row.IsFirstNameChanged, "First name", label);
            AddFieldChange(row, nameof(CompetitorGridRow.BirthYearText), row.IsYearChanged, "Year", label);
            AddFieldChange(row, nameof(CompetitorGridRow.GenderText), row.IsGenderChanged, "Gender", label);
            AddFieldChange(row, nameof(CompetitorGridRow.Nation), row.IsNationChanged, "Nation", label);
            AddFieldChange(row, nameof(CompetitorGridRow.Club), row.IsClubChanged, "Club", label);
            AddFieldChange(row, nameof(CompetitorGridRow.FederationCode), row.IsCodeChanged, "Code", label);
            AddFieldChange(row, nameof(CompetitorGridRow.FisPoints), row.IsFisPointsChanged, "FIS points", label);
            foreach (var choice in row.GridEntries.Where(x => x.IsChanged))
            {
                DeskChangeLog.Add(new DeskChangeLogEntry(row.LocalId, DeskChangeKind.Entry,
                    null, choice.CompetitionId, $"{label} · {choice.Label}: "
                    + $"{(choice.SavedParticipation ? "entered" : "not entered")} → "
                    + (choice.IsParticipating ? "entered" : "not entered")));
            }
        }
        if (!HasDeskChangeLog) { IsChangeReviewOpen = false; }
        OnPropertyChanged(nameof(HasDeskChangeLog));
        OnPropertyChanged(nameof(UnsavedChangesText));
        Views.Edits.PublishOpenEdits();
    }

    private void AddFieldChange(CompetitorGridRow row, string field, bool changed, string title, string label)
    {
        if (changed)
        {
            var saved = row.SavedValues;
            var (oldValue, newValue) = field switch
            {
                nameof(CompetitorGridRow.Surname) => (saved?.Surname, row.Surname),
                nameof(CompetitorGridRow.FirstName) => (saved?.FirstName, row.FirstName),
                nameof(CompetitorGridRow.BirthYearText) => (saved?.BirthYear?.ToString(CultureInfo.InvariantCulture), row.BirthYearText),
                nameof(CompetitorGridRow.GenderText) => (GenderLabels.Format(saved?.Gender), row.GenderText),
                nameof(CompetitorGridRow.Nation) => (saved?.Nation, row.Nation),
                nameof(CompetitorGridRow.Club) => (saved?.Club, row.Club),
                nameof(CompetitorGridRow.FederationCode) => (saved?.FederationCode, row.FederationCode),
                nameof(CompetitorGridRow.FisPoints) => (DescribePoints(row.SavedFisPoints), DescribePoints(row.FisPoints)),
                _ => (null, null),
            };
            DeskChangeLog.Add(new DeskChangeLogEntry(row.LocalId, DeskChangeKind.Edit, field, null,
                $"{label} · {title}: {DisplayChangeValue(oldValue)} → {DisplayChangeValue(newValue)}"));
        }
    }

    private static string DisplayChangeValue(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    internal static string? DescribePoints(CompetitorFisPoints? points)
    {
        if (points is null) { return null; }
        var values = new[] { ("Points", points.All), ("DH", points.Dh), ("SG", points.Sg), ("SL", points.Sl), ("GS", points.Gs), ("AC", points.Ac) }
            .Where(x => x.Item2 is not null).Select(x => $"{x.Item1} {x.Item2!.Value.ToString("0.00", CultureInfo.InvariantCulture)}").ToArray();
        return $"list {points.ListCode}: " + (values.Length == 0 ? "no points" : string.Join(", ", values));
    }

    [RelayCommand]
    private void RestoreDeskChange(DeskChangeLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var row = AllCompetitorRows.FirstOrDefault(x => x.LocalId == entry.LocalRowId);
        if (row is null) { return; }
        switch (entry.Kind)
        {
            case DeskChangeKind.Add:
                AllCompetitorRows.Remove(row);
                RefreshVisibleCompetitors();
                break;
            case DeskChangeKind.Delete:
                row.IsPendingDelete = false;
                break;
            case DeskChangeKind.Edit:
                if (entry.Field is not null) { row.RestoreField(entry.Field); }
                break;
            case DeskChangeKind.Entry:
                row.GridEntries.First(x => x.CompetitionId == entry.CompetitionId).Restore();
                break;
        }
        RebuildChangeLog();
        if (!HasDeskChangeLog) { ImportWarnings.Clear(); }
        Views.Window.SetStatus("Change undone. Saved data was not changed.");
    }

    [RelayCommand]
    private async Task DiscardDeskChangesAsync()
    {
        if (!HasDeskChangeLog) { return; }
        var count = DeskChangeLog.Count;
        if (!await dialogs.ConfirmDiscardChangesAsync(count)) { return; }
        foreach (var row in AllCompetitorRows.ToArray())
        {
            if (row.Id is null && !row.IsPlaceholder) { AllCompetitorRows.Remove(row); }
            else { row.RestoreAll(); UpdateCategory(row); }
        }
        ImportWarnings.Clear();
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        Views.Window.SetStatus($"Discarded {count} unsaved change{(count == 1 ? "" : "s")}.");
    }

    [RelayCommand]
    private void RemoveCompetitor()
    {
        RemoveCompetitors(SelectedCompetitorRow is { } row ? [row] : []);
    }

    public void RemoveCompetitors(IEnumerable<CompetitorGridRow> selected)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var rows = selected.Where(x => AllCompetitorRows.Contains(x) && !x.IsPlaceholder && !x.IsPendingDelete)
            .Distinct().ToArray();
        if (rows.Length == 0) { return; }
        SuspendChangeLog = true;
        try
        {
            foreach (var row in rows)
            {
                if (row.Id is null) { AllCompetitorRows.Remove(row); }
                else { row.IsPendingDelete = true; }
            }
        }
        finally { SuspendChangeLog = false; }
        RefreshVisibleCompetitors();
        RebuildChangeLog();
        Views.Window.SetStatus($"{rows.Length} competitor row(s) marked for deletion. Save or undo the deletion.");
    }

    [RelayCommand]
    private void RestoreSelectedRow()
    {
        var row = SelectedCompetitorRow;
        if (row is null || row.IsPlaceholder) { return; }
        if (row.Id is null)
        {
            AllCompetitorRows.Remove(row);
            RefreshVisibleCompetitors();
        }
        else { row.RestoreAll(); UpdateCategory(row); }
        RebuildChangeLog();
        if (!HasDeskChangeLog) { ImportWarnings.Clear(); }
    }

    public Task StageGridEntryAsync(CompetitorGridRow row, CompetitionEntryChoice choice,
        IEnumerable<CompetitorGridRow>? selectedRows = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(choice);
        var selection = selectedRows?.Where(x => !x.IsPlaceholder && !x.IsPendingDelete).Distinct().ToArray() ?? [];
        // A men's competition takes only men and a women's competition only women: refuse the tick and say why.
        if (choice.IsParticipating && Views.Series.Competitions.FirstOrDefault(x => x.Id == choice.CompetitionId) is { } competition)
        {
            var code = competition.Values.Calendar?.Gender;
            var targets = selection.Length > 1 && selection.Contains(row) ? selection : [row];
            if (targets.FirstOrDefault(x => !CompetitionGenderRule.Allows(code, x.EnteredGender)) is { } wrong)
            {
                choice.IsParticipating = false;
                Views.Window.SetStatus(CompetitionGenderRule.Violation($"{wrong.Surname} {wrong.FirstName}".Trim(), wrong.EnteredGender!.Value,
                    competition.Values.ShortLabel, CompetitionGenderRule.Required(code)!.Value), error: true);
                RebuildChangeLog();
                return Task.CompletedTask;
            }
        }
        if (selection.Length > 1 && selection.Contains(row))
        {
            SuspendChangeLog = true;
            try
            {
                foreach (var target in selection)
                {
                    var entry = target.GridEntries.FirstOrDefault(x => x.CompetitionId == choice.CompetitionId);
                    if (entry is not null) { entry.IsParticipating = choice.IsParticipating; }
                }
            }
            finally { SuspendChangeLog = false; }
        }
        if (selection.Length <= 1) { SelectedCompetitorRow = row; }
        RebuildChangeLog();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task CommitDeskChangesAsync()
    {
        if (!HasDeskChangeLog) { return; }
        if (Views.Edits.HasEditConflict) { Views.Window.SetStatus("Resolve the conflicting changes first.", true); return; }
        await _deskCommitGate.WaitAsync();
        try
        {
            await Views.Window.GuardAsync(async () =>
            {
                await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
                var series = await Views.Edits.CheckedDeskAsync();
                var unapproved = AllCompetitorRows.Where(x => x.NeedsApproval && !x.WarningApproved).ToArray();
                if (unapproved.Length > 0) { throw new DomainValidationException(RevealUnconfirmedMatch(unapproved)); }
                var changedRows = AllCompetitorRows.Where(x => x.HasPendingChanges && !x.IsPendingDelete).ToArray();
                // With a changed Code the points are always sent: the new athlete's points (even when equal to the
                // saved ones) or none, never the previous athlete's points (for example after undoing only the points).
                var rows = changedRows.Select(row => new DeskBatchRow(row.Id, row.Draft(),
                    row.GridEntries.Where(x => x.IsChanged).Select(x =>
                        new ImportEntryPatch(x.CompetitionId, x.IsParticipating, false, null)).ToArray(),
                    row.IsFederationCodeChanged && !string.Equals(row.FisPointsCode, row.FederationCode.Trim(), StringComparison.OrdinalIgnoreCase) ? null : row.FisPoints,
                    row.Id is null ? row.FisPoints is not null : row.IsFisPointsChanged || row.IsFederationCodeChanged)).ToArray();
                // The lists the staged points came from are saved with them (identity, validity, penalty rules).
                var listCodes = rows.Where(x => x.FisPointsSpecified && x.FisPoints is not null).Select(x => x.FisPoints!.ListCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var lists = _stagedPointsLists.Values.Where(x => listCodes.Contains(x.Code))
                    .Concat(listCodes.Contains(CompetitorFisPoints.GeneralListCode) && !_stagedPointsLists.ContainsKey(CompetitorFisPoints.GeneralListCode)
                        ? [FisPointsListInfo.General] : []).ToArray();
                var deletes = AllCompetitorRows.Where(x => x.IsPendingDelete && x.Id is not null)
                    .Select(x => x.Id!.Value).ToArray();
                var result = await workspace.ApplyDeskBatchAsync(new DeskBatch(series.Id, series.Revision, rows, deletes, lists), Views.Timing.Command());
                await LoadCompetitorDeskAsync();
                ImportWarnings.Clear();
                Views.Window.SetStatus($"Saved {result.Created} new, {result.Updated} changed and {result.Deleted} deleted competitors.");
            });
        }
        finally { _deskCommitGate.Release(); }
    }

    /// <summary>Asks the view to bring a competitor row into view, for example the row that stopped Save.</summary>
    public event EventHandler<CompetitorGridRow>? CompetitorRowRevealRequested;

    // Save stops at a match the operator has not confirmed: the first such row is selected and shown, so its note and
    // Match checked appear below the grid, and the message names the competitor, the reason and what to do.
    private string RevealUnconfirmedMatch(CompetitorGridRow[] rows)
    {
        var row = rows[0];
        var filtered = !VisibleCompetitors.Contains(row);
        if (filtered)
        {
            _competitorColumnFilters.Clear();
            RefreshVisibleCompetitors();
        }
        SelectedCompetitorRow = row;
        CompetitorRowRevealRequested?.Invoke(this, row);
        var name = $"{row.Surname} {row.FirstName}".Trim();
        var code = row.FederationCode.Trim();
        return $"Not saved: confirm the match of {name}{(code.Length > 0 ? $" ({code})" : "")}. {row.WarningText} "
            + "The row is selected: tick Match checked below the grid, or undo the row's changes."
            + (rows.Length == 2 ? " 1 more row needs the same check." : rows.Length > 2 ? $" {rows.Length - 1} more rows need the same check." : "")
            + (filtered ? " The column filters were cleared to show the row." : "");
    }

    [RelayCommand]
    internal void NewCategoryRule()
    {
        SelectedCategoryRule = null;
        CategoryLabel = CategoryMinYearText = CategoryMaxYearText = string.Empty;
        CategoryGenderText = "Any";
        NewCategoryOrder = CategoryRules.Count.ToString(CultureInfo.InvariantCulture);
        CategoryOrderText = NewCategoryOrder;
        Views.Edits.PublishOpenEdits();
    }

    [RelayCommand]
    private async Task SaveCategoryRuleAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            EnsureDeskClean();
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var series = await Views.Edits.CheckedDeskAsync();
            if (!int.TryParse(CategoryMinYearText, NumberStyles.None, CultureInfo.InvariantCulture, out var min)
                || !int.TryParse(CategoryMaxYearText, NumberStyles.None, CultureInfo.InvariantCulture, out var max)
                || !int.TryParse(CategoryOrderText, NumberStyles.None, CultureInfo.InvariantCulture, out var order))
            {
                throw new DomainValidationException("Category years and order must be whole numbers.");
            }
            var values = new CategoryRuleValues(CategoryLabel, min, max, ParseCategoryGender(CategoryGenderText), order);
            var result = await workspace.SaveCategoryRuleAsync(SelectedCategoryRule?.Id, values, series.Revision, Views.Timing.Command());
            await LoadCompetitorDeskAsync();
            SelectedCategoryRule = CategoryRules.First(x => x.Id == result.Value.Id);
            Views.Window.SetStatus("Category rule saved.");
        });
    }

    [RelayCommand]
    private async Task RemoveCategoryRuleAsync()
    {
        if (SelectedCategoryRule is not { } selected) { return; }
        await Views.Window.GuardAsync(async () =>
        {
            EnsureDeskClean();
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var series = await Views.Edits.CheckedDeskAsync();
            await workspace.RemoveCategoryRuleAsync(selected.Id, series.Revision, Views.Timing.Command());
            await LoadCompetitorDeskAsync();
            NewCategoryRule();
            Views.Window.SetStatus("Category rule removed.");
        });
    }

    internal Task RefreshCategoryPresetsAsync() => Views.Window.GuardAsync(async () =>
    {
        var sets = await CategoryRulePresetStore.ReadAsync();
        CategoryPresetNames.Sync(sets.Select(x => x.Name), immediate: true);
        if (CategoryPresetName == CategoryRulePreset.DefaultName && !CategoryPresetNames.Contains(CategoryPresetName))
        { CategoryPresetName = string.Empty; }
    });

    private void EnsureCategorySaved()
    {
        if (Views.Edits.CategoryDirty())
        { throw new DomainValidationException("Save the edited category rule or choose New rule to discard the edit first."); }
    }

    private string CheckedPresetName()
    {
        EnsureCategorySaved();
        return CategoryRulePreset.CleanName(CategoryPresetName);
    }

    private static void CheckRulesFile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), CategoryRuleFile.Extension, StringComparison.OrdinalIgnoreCase))
        { throw new DomainValidationException($"Choose a category rules file ending in {CategoryRuleFile.Extension}."); }
    }

    private static async Task<byte[]> ReadRulesBytesAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
        var size = stream.Length;
        CategoryRuleFile.CheckSize(size);
        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }

    [RelayCommand]
    private Task SaveCategoryRulesFileAsync() => Views.Window.GuardAsync(async () =>
    {
        EnsureCategorySaved();
        var series = await Views.Edits.CheckedDeskAsync();
        var rules = CategoryRules.Select(x => x.Values).ToArray();
        var bytes = CategoryRuleFile.Write(rules, series.Values.EndDate.Year);
        var name = string.IsNullOrWhiteSpace(CategoryPresetName) ? "Category rules" : SeriesViewModel.SafeFileName(CategoryPresetName);
        var path = await dialogs.ChooseCategoryRulesSaveAsync(name + CategoryRuleFile.Extension);
        if (path is null) { return; }
        CheckRulesFile(path);
        var previous = File.Exists(path) ? await ReadRulesBytesAsync(path) : null;
        if (previous is not null && !await dialogs.ConfirmReplaceCategoryRulesFileAsync(Path.GetFileName(path))) { return; }
        using var writer = previous is null ? null : CategoryRuleFile.TryReserveReplacement(path)
            ?? throw new DomainValidationException("Another save is in progress. Try again or choose a different file name.");
        await ExportFile.WriteReviewedAsync(path, bytes, previous);
        Views.Window.RecordDesktopAction("categories.export", series);
        Views.Window.SetStatus($"Saved {rules.Length} category rules to {Path.GetFileName(path)}.");
    });

    [RelayCommand]
    private Task LoadCategoryRulesFileAsync() => Views.Window.GuardAsync(async () =>
    {
        EnsureCategorySaved();
        EnsureDeskClean();
        await Views.Timing.TimingListeningTask;
        var series = await Views.Edits.CheckedDeskAsync();
        var generation = workspace.Session.Generation;
        var current = CategoryRules.Select(x => x.Values).ToArray();
        async Task<SeriesCopySource> ReadRulesAsync(string path)
        {
            CheckRulesFile(path);
            var bytes = await ReadRulesBytesAsync(path);
            var rules = CategoryRuleFile.Read(bytes, series.Values.EndDate.Year);
            return new(path, $"{rules.Count} category rules", [], rules);
        }
        var preview = new CopyFromViewModel("Replace category rules from file", false, null,
            () => workspace.ReadOpenCopySourceAsync(), ReadRulesAsync, dialogs.ChooseCategoryRulesOpenAsync,
            (source, _) => RaceCopy.CategoryRules(source.CategoryRules, current)) { OtherFileLabel = "Choose another file…" };
        await preview.ChooseOtherFileCommand.ExecuteAsync(null);
        if (!preview.CanApply)
        {
            if (preview.Status.Length > 0) { Views.Window.SetStatus(preview.Status, error: preview.Source is null); }
            return;
        }
        if (!await dialogs.ReviewCategoryRulesAsync(preview) || !preview.CanApply || preview.Source is not { } accepted) { return; }
        EnsureCategorySaved();
        EnsureDeskClean();
        if (workspace.Session.Generation != generation) { throw new SeriesConflictException(); }
        await workspace.ReplaceCategoryRulesAsync(accepted.CategoryRules, series.Revision, Views.Timing.Command());
        await LoadCompetitorDeskAsync();
        NewCategoryRule();
        CategoryPresetName = Path.GetFileNameWithoutExtension(accepted.FilePath);
        Views.Window.SetStatus($"Loaded {accepted.CategoryRules.Count} category rules from {Path.GetFileName(accepted.FilePath)}. Categories updated.");
    });

    internal async Task StoreCategoryPresetAsync(CategoryRulePreset current, IReadOnlyList<CategoryRuleValues> rules)
    {
        await CategoryRulePresetStore.SaveAsync(rules, current.Name, current.Rules);
        if (!CategoryPresetNames.Contains(current.Name)) { CategoryPresetNames.Add(current.Name); }
    }

    [RelayCommand]
    private async Task SaveCategoryRulesPresetAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            var name = CheckedPresetName();
            var rules = CategoryRules.Select(x => x.Values).ToArray();
            var current = CategoryRulePreset.Find(await CategoryRulePresetStore.ReadAsync(), name);
            if (rules.Length > 0 && current.Rules.Count > 0 && !current.Rules.SequenceEqual(rules)
                && !await dialogs.ConfirmReplaceCategoryPresetAsync(current.Name)) { return; }
            await StoreCategoryPresetAsync(current, rules);
            if (CategoryPresetName.Trim() == name) { CategoryPresetName = current.Name; }
            Views.Window.RecordDesktopAction("preferences.categories");
            Views.Window.SetStatus($"Saved {rules.Length} category rules as '{current.Name}' on this computer.");
        });
    }

    [RelayCommand]
    private async Task LoadCategoryRulesPresetAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            var name = CheckedPresetName();
            EnsureDeskClean();
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var series = await Views.Edits.CheckedDeskAsync();
            var rules = await CategoryRulePresetStore.LoadAsync(name);
            await workspace.ReplaceCategoryRulesAsync(rules, series.Revision, Views.Timing.Command());
            await LoadCompetitorDeskAsync();
            NewCategoryRule();
            Views.Window.SetStatus($"Loaded {rules.Count} category rules from '{name}'. Categories updated.");
        });
    }

    [RelayCommand]
    private async Task LoadDefaultCategoriesAsync()
    {
        await Views.Window.GuardAsync(async () =>
        {
            EnsureDeskClean();
            await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
            var series = await Views.Edits.CheckedDeskAsync();
            var rules = DefaultCategories.ForSeason(FisSeason.FromSeries(series.Values.Season, series.Values.StartDate));
            await workspace.ReplaceCategoryRulesAsync(rules, series.Revision, Views.Timing.Command());
            await LoadCompetitorDeskAsync();
            NewCategoryRule();
            Views.Window.SetStatus($"Loaded the {rules.Count} default classes of season {series.Values.Season} (N/M 10–21 and general). Categories updated.");
        });
    }

    private static Gender? ParseCategoryGender(string text) => text.Trim().ToUpperInvariant() switch
    {
        "" or "ANY" => null,
        "F" or "FEMALE" or "WOMAN" or "WOMEN" => Gender.Female,
        "M" or "MALE" or "MAN" or "MEN" => Gender.Male,
        _ => throw new DomainValidationException("Category gender must be Women or Men."),
    };

    private readonly bool _ownsHttpClients = informationHttp is null;

    public void Dispose()
    {
        if (_ownsHttpClients) { FissiApiHttp.Dispose(); PointsHttp.Dispose(); }
        _deskCommitGate.Dispose();
    }

    internal bool IsCommitting => _deskCommitGate.CurrentCount == 0;
}
