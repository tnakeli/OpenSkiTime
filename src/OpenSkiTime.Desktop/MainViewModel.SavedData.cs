using System.Globalization;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private DispatcherTimer? _changesTimer;
    private long _seenChanges;
    private bool _pdfRefreshPending;
    private bool _readingChanges;
    private bool _disposed;
    private bool _applyingSavedData;
    private bool _modal;
    private int _viewOperations;
    private SeriesDetails? _shownSeries;
    private readonly Queue<(string Text, Action Saved, Action? Mine, bool CanKeep)> _conflicts = new();
    public bool CanKeepEdit => _conflicts.TryPeek(out var conflict) && conflict.CanKeep;
    public bool HasEditConflict => _conflicts.Count > 0;
    public string EditConflict => _conflicts.TryPeek(out var conflict) ? conflict.Text : "";

    private void Conflict(string field, string mine, string saved, Action useSaved, Action? keep = null, bool canKeep = true)
    {
        _conflicts.Enqueue(($"{field} changed elsewhere. Your edit: {mine}   Saved: {saved}", useSaved, keep, canKeep));
    }

    private void NotifyConflicts()
    {
        OnPropertyChanged(nameof(HasEditConflict));
        OnPropertyChanged(nameof(CanKeepEdit));
        OnPropertyChanged(nameof(EditConflict));
    }

    [RelayCommand]
    private void ResolveEdit(string choice)
    {
        if ((choice != "saved" && !CanKeepEdit) || !_conflicts.TryDequeue(out var conflict)) { return; }
        _applyingSavedData = _suspendDeskChangeLog = true;
        try
        {
            if (choice == "saved") { conflict.Saved(); }
            else { conflict.Mine?.Invoke(); }
        }
        finally { _applyingSavedData = _suspendDeskChangeLog = false; }
        NotifyConflicts();
        RebuildChangeLog();
        if (!HasEditConflict)
        {
            if (_informationKey is { } key && _pendingInformation.ContainsKey(key)) { QueueInformationSave(); }
            SetStatus("Review your edits before saving.");
        }
    }

    private bool SeriesDirty() => IsCreatingNew
        ? Name.Length != 0 || Location.Length != 0 || Organizer.Length != 0 || Nation != "FIN" ||
            StartDateText != TodayText() || EndDateText != TodayText() ||
            Season != FisSeason.SeriesLabel(DateOnly.FromDateTime(DateTime.Today))
        : _shownSeries?.Values is { } values && (Name != values.Name || Location != values.Location ||
            Organizer != values.Organizer || StartDateText != FormatDate(values.StartDate) ||
            EndDateText != FormatDate(values.EndDate) || Nation != values.Nation || Season != values.Season);

    // Timing can advance the revision without changing what the operator saw. Verify the original
    // values before borrowing that revision. IntermediateCount is owned by Timing, never by this form.
    private async Task<SeriesDetails> CheckedSeriesAsync(bool duringCapture = false)
    {
        var known = CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
        if (_shownSeries is not { } shown || shown.Id != known.Id || _shownGeneration != workspace.Session.Generation)
        { throw new SeriesConflictException(); }
        if (!duringCapture && known.Revision == shown.Revision) { return known; }
        var current = await workspace.ReadRaceIndexAsync();
        if (current.Id != shown.Id || current.Values != shown.Values || _shownGeneration != workspace.Session.Generation ||
            (!duringCapture && current.Revision != known.Revision) || current.Competitions.Count != shown.Competitions.Count ||
            shown.Competitions.Any(old => current.Competitions.FirstOrDefault(x => x.Id == old.Id) is not { } race ||
                old.Values != race.Values with { IntermediateCount = old.Values.IntermediateCount }))
        { throw new SeriesConflictException(); }
        return current;
    }

    private async Task<SeriesDetails> CheckedDeskAsync()
    {
        var series = CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
        if (_desk is not { } shown || shown.SeriesId != series.Id || _shownGeneration != workspace.Session.Generation)
        { throw new SeriesConflictException(); }
        if (shown.Revision == series.Revision) { return series; }
        var current = await workspace.ReadCompetitorDeskAsync();
        if (current.SeriesId != shown.SeriesId || current.Revision != series.Revision ||
            _shownGeneration != workspace.Session.Generation || !current.Categories.SequenceEqual(shown.Categories) ||
            !current.Competitors.SequenceEqual(shown.Competitors) || !current.Participations.SequenceEqual(shown.Participations) ||
            current.Competitors.Any(x => shown.FisPointsOf(x.Id) != current.FisPointsOf(x.Id)))
        { throw new SeriesConflictException(); }
        return series;
    }

    private CompetitionValues? _newCompetitionDefaults;

    private bool CompetitionDirty()
    {
        if (!IsCompetitionEditing) { return false; }
        var original = _editingCompetitionId is { } id
            ? Competitions.FirstOrDefault(x => x.Id == id)?.Values : _newCompetitionDefaults;
        return original is null || CompetitionFields(original, original) || SaveCourseToAllRaces || SaveTdToAllRaces;
    }

    private IEnumerable<OpenEdit> OpenEditors()
    {
        if (_modal || HasEditConflict || _viewOperations != 0) { yield return new(EditorKind.Dialog); }
        if (SeriesDirty()) { yield return new(EditorKind.Series); }
        if (CompetitionDirty()) { yield return new(EditorKind.Competition, _editingCompetitionId, _editingCompetitionId); }
        if (CategoryDirty()) { yield return new(EditorKind.Categories, SelectedCategoryRule?.Id); }
        foreach (var row in _allCompetitorRows.Where(x => x.HasPendingChanges))
        { yield return new(EditorKind.Competitor, row.Id ?? row.LocalId); }
        if (HasDrawDraft || IsDrawBusy) { yield return new(EditorKind.StartList, Competition: DrawCompetition?.Id); }
        if (HasTimingReportEdits || IsReportBusy || ReportImportPreview.Count > 0)
        { yield return new(EditorKind.TimingReport, Competition: _reportDraft?.CompetitionId); }
        if (IsPdfBusy || IsPdfFactorySection && HasPdfEdits) { yield return new(EditorKind.Pdf); }
        foreach (var key in _pendingInformation.Keys.Concat(_informationErrors.Keys).Where(x => x.Item1 == workspace.FilePath))
        { yield return new(EditorKind.RaceInformation, Competition: key.Item2); }
        if (IsTimingDevicesOpen) { yield return new(EditorKind.Devices); }
        if (_automaticBackupSettings is { } backup &&
            (AutomaticBackupsEnabled != backup.Enabled || AutomaticBackupFolder != backup.Directory))
        { yield return new(EditorKind.Backup); }
        if (ShowForerunnerEditor) { yield return new(EditorKind.RaceInformation, Competition: TimingCompetition?.Id); }
        if (ShowTimingCorrection || ShowTimingClassificationEditor || ShowManualTimestampEditor)
        { yield return new(EditorKind.Timing, Competition: TimingCompetition?.Id); }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(FirstDrawGroup) or nameof(DrawFirstBib) or nameof(DrawSkippedBibsText))
        { MarkDrawSetupEdited(); }
        if (Requests is null || _applyingSavedData || _viewOperations != 0 || _changingSeriesFile) { return; }
        if (e.PropertyName is nameof(Name) or nameof(Location) or nameof(Organizer) or nameof(Nation) or
            nameof(StartDateText) or nameof(EndDateText) or nameof(Season) or nameof(IsCreatingNew) or
            nameof(IsCompetitionEditing) or nameof(SaveCourseToAllRaces) or nameof(SaveTdToAllRaces) or
            nameof(HasUnsavedRunInput) or nameof(IsDrawBusy) or nameof(ActiveSection) or
            nameof(DrawMoveToPosition) or nameof(DrawMoveReason) or nameof(DrawMoveJuryReference) or nameof(DrawMoveOperator) or
            nameof(HasTimingReportEdits) or nameof(IsReportBusy) or
            nameof(PdfTopMargin) or nameof(PdfBottomMargin) or nameof(PdfLeftMargin) or nameof(PdfRightMargin) or
            nameof(PdfShowCodesInNonFisReports) or nameof(IsPdfBusy) or nameof(CustomPdfTitle) or
            nameof(ShowTimingCorrection) or nameof(ShowTimingClassificationEditor) or nameof(ShowManualTimestampEditor) or
            nameof(ShowForerunnerEditor) or nameof(IsTimingDevicesOpen) or nameof(HasEditConflict) or
            nameof(AutomaticBackupsEnabled) or nameof(AutomaticBackupFolder) ||
            e.PropertyName?.StartsWith("Competition", StringComparison.Ordinal) == true ||
            e.PropertyName?.StartsWith("Category", StringComparison.Ordinal) == true)
        { PublishOpenEdits(); }
    }

    private void PublishOpenEdits()
    {
        if (Requests is not null && !_applyingSavedData) { workspace.Session.Edits.Replace(OpenEditors()); }
    }

    internal void SetDialogOpen(bool open)
    {
        _modal = open;
        PublishOpenEdits();
    }

    internal void StartObservingChanges()
    {
        if (_changesTimer is not null) { return; }
        _changesTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _changesTimer.Tick += ReadSavedChanges;
        _changesTimer.Start();
    }

    internal void StopObservingChanges()
    {
        if (_changesTimer is not { } timer) { return; }
        timer.Stop();
        timer.Tick -= ReadSavedChanges;
        _changesTimer = null;
    }

    private async void ReadSavedChanges(object? sender, EventArgs e)
    {
        PublishOpenEdits();
        try { await RefreshSavedDataAsync(); }
        catch (Exception ex) when (ex is SeriesFileException or ObjectDisposedException or SeriesConflictException or DomainValidationException)
        { if (_changesTimer is not null) { SetStatus("Could not check the saved event for changes. Check access to the file.", true); } }
    }

    private bool CanRefresh => !_disposed && IsEditingSeries && !_changingSeriesFile && !_modal && !HasEditConflict &&
        _viewOperations == 0 && _deskCommitGate.CurrentCount > 0 && _informationSaveGate.CurrentCount > 0 &&
        _desk is not null && _shownSeries is not null;

    internal async Task RefreshSavedDataAsync()
    {
        if (_readingChanges || !CanRefresh) { return; }
        _readingChanges = true;
        var generation = workspace.Session.Generation;
        var previous = _desk!;
        try
        {
            var changes = await Task.Run(() => workspace.ChangesSinceAsync(_seenChanges));
            if (!CanRefresh || workspace.Session.Generation != generation) { return; }
            if (changes.Scopes.HasFlag(SessionScope.Pdf))
            {
                InvalidateLivePdfInputs();
                _pdfRefreshPending = IsPdfFactorySection;
            }
            if (_pdfRefreshPending && IsPdfFactorySection && !IsPdfBusy && !HasPdfEdits)
            {
                await RefreshPdfFactoryAsync(keepEdits: true);
                _pdfRefreshPending = IsPdfFactorySection && (IsPdfBusy || HasPdfEdits);
            }
            if (changes.Sequence == _seenChanges) { return; }
            var latest = await Task.Run(() => workspace.ReadRaceIndexAsync());
            if (!CanRefresh || previous != _desk || generation != workspace.Session.Generation) { return; }
            if (latest.Id != previous.SeriesId || latest.Revision <= Math.Min(previous.Revision, _shownSeries!.Revision))
            { _seenChanges = changes.Sequence; return; }
            var saved = await Task.Run(() => workspace.ReadOverviewAsync());
            var informationKey = _informationKey;
            var race = saved.Series.Competitions.FirstOrDefault(x => x.Id == informationKey?.Item2);
            var information = race is null ? null : await Task.Run(() => workspace.ReadRaceInformationAsync(race.Id));
            if (CanRefresh && generation == workspace.Session.Generation && changes.Scopes.HasFlag(SessionScope.Timing) &&
                workspace.Session.TimingVisible && workspace.Timing?.ListId is not null)
            {
                if (workspace.Timing.ReadProjection() is { } current && _timingList?.Id == current.List.Id &&
                    _timingList != current.List)
                {
                    _timingList = current.List;
                    RefreshTiming();
                    PollLiveTiming();
                }
                await LoadTimingForerunnersAsync(keepEditorDraft: ShowForerunnerEditor);
            }
            if (!CanRefresh || previous != _desk || generation != workspace.Session.Generation ||
                saved.Series.Id != previous.SeriesId || saved.Series.Revision < CurrentSeries?.Revision || _informationKey != informationKey) { return; }
            _applyingSavedData = _suspendDeskChangeLog = true;
            try
            {
                MergeSeries(saved.Series);
                MergeDesk(saved.Desk);
                if (race is not null) { MergeInformation(race, information); }
                else if (informationKey is { } removed)
                {
                    if (_pendingInformation.ContainsKey(removed) || _informationErrors.ContainsKey(removed))
                    { Conflict("Race information", "Open edits", "Competition removed", () => ForgetRaceInformation(removed.Item2), canKeep: false); }
                    else { ForgetRaceInformation(removed.Item2); }
                }
                _shownSeries = saved.Series;
                workspace.Session.Adopt(saved.Series);
                _seenChanges = changes.Sequence;
            }
            finally { _applyingSavedData = _suspendDeskChangeLog = false; }
            NotifyConflicts();
            RebuildChangeLog();
            if (IsDrawSection && DrawCompetition is { } shown && !HasDrawDraft && !IsDrawBusy && !HasEditConflict &&
                _drawDesk?.SeriesRevision != saved.Series.Revision)
            {
                var updated = saved.Series.Competitions.FirstOrDefault(x => x.Id == shown.Id);
                _settingDraw = true;
                try
                {
                    DrawCompetition = updated;
                    if (updated is not null && DrawRun > updated.Values.RunCount) { DrawRun = 1; }
                }
                finally { _settingDraw = false; }
                await LoadDrawAsync();
            }
        }
        finally { _readingChanges = false; }
    }

    private bool CategoryDirty() => SelectedCategoryRule is { } rule
        ? CategoryFields(rule.Values, rule.Values, apply: false)
        : CategoryLabel.Length != 0 || CategoryMinYearText.Length != 0 || CategoryMaxYearText.Length != 0 ||
            CategoryGenderText != "Any" || CategoryOrderText != _newCategoryOrder;

    private bool CategoryFields(CategoryRuleValues a, CategoryRuleValues b, bool apply)
    {
        var dirty = false;
        void Field(string label, string before, string draft, string after, Action<string> assign)
        {
            if (draft != before) { dirty = true; }
            if (!apply || before == after || draft == after) { return; }
            if (draft == before) { assign(after); }
            else { Conflict(label, draft, after, () => assign(after)); }
        }
        static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
        static string Label(Gender? gender) => gender is null ? "Any" : GenderLabels.Format(gender);
        Field("Category", a.Label, CategoryLabel, b.Label, x => CategoryLabel = x);
        Field("First year", Number(a.BirthYearMin), CategoryMinYearText, Number(b.BirthYearMin), x => CategoryMinYearText = x);
        Field("Last year", Number(a.BirthYearMax), CategoryMaxYearText, Number(b.BirthYearMax), x => CategoryMaxYearText = x);
        Field("Gender", Label(a.Gender), CategoryGenderText, Label(b.Gender), x => CategoryGenderText = x);
        Field("Order", Number(a.DisplayOrder), CategoryOrderText, Number(b.DisplayOrder), x => CategoryOrderText = x);
        return dirty;
    }

    private void MergeDesk(CompetitorDeskDetails saved)
    {
        _desk = saved;
        if (!CategoryRules.SequenceEqual(saved.Categories))
        {
            var selected = SelectedCategoryRule;
            var dirty = CategoryDirty();
            CategoryRules.Clear();
            foreach (var rule in saved.Categories) { CategoryRules.Add(rule); }
            SelectedCategoryRule = CategoryRules.FirstOrDefault(x => x.Id == selected?.Id);
            if (selected is not null)
            {
                if (SelectedCategoryRule is { } updated) { CategoryFields(selected.Values, updated.Values, apply: true); }
                else if (dirty) { Conflict(selected.Values.Label, "Keep as a new category", "Removed", NewCategoryRule); }
                else { NewCategoryRule(); }
            }
            else if (!dirty) { NewCategoryRule(); }
        }
        var columns = Competitions.Select(x => (x.Id, x.Values.ShortLabel)).ToArray();
        foreach (var row in _allCompetitorRows)
        {
            if (!row.GridEntries.Select(x => (x.CompetitionId, x.Label)).SequenceEqual(columns))
            {
                var edited = row.GridEntries.Where(x => x.IsChanged).ToDictionary(x => x.CompetitionId);
                FillGridEntries(row);
                foreach (var entry in row.GridEntries)
                {
                    if (edited.Remove(entry.CompetitionId, out var draft)) { entry.IsParticipating = draft.IsParticipating; }
                }
                foreach (var missing in edited.Values)
                {
                    Conflict($"{row.Surname} · {missing.Label}", missing.IsParticipating ? "Enter" : "Withdraw",
                        "Competition removed", () => { }, canKeep: false);
                }
            }
            if (row.Id is null) { UpdateCategory(row); }
        }
        var entries = saved.Participations.ToDictionary(e => (e.CompetitorId, e.CompetitionId));
        var existing = _allCompetitorRows.Where(x => x.Id is not null).ToDictionary(x => x.Id!.Value);
        void Remove(CompetitorGridRow row)
        {
            _allCompetitorRows.Remove(row);
            VisibleCompetitors.Remove(row);
            _selectedExportRows.Remove(row);
            if (SelectedCompetitorRow == row) { SelectedCompetitorRow = null; }
        }
        foreach (var competitor in saved.Competitors)
        {
            var points = saved.FisPointsOf(competitor.Id);
            if (!existing.Remove(competitor.Id, out var row))
            {
                row = CompetitorGridRow.From(competitor, points);
                FillGridEntries(row);
                SubscribeRow(row);
                UpdateCategory(row);
                _allCompetitorRows.Insert(Math.Max(0, _allCompetitorRows.Count - 1), row);
                if (MatchesCompetitorColumnFilters(row)) { VisibleCompetitors.Insert(Math.Max(0, VisibleCompetitors.Count - 1), row); }
                continue;
            }

            var label = row.Surname;
            if (row.IsPendingDelete && (competitor.Values != row.SavedValues || points != row.SavedFisPoints))
            { Conflict(label, "Delete", "Updated competitor", () => row.IsPendingDelete = false); }
            row.RefreshSaved(competitor, points, (field, mine, value, accept) => Conflict($"{label} · {field}", mine, value, accept));
            foreach (var choice in row.GridEntries)
            {
                var item = entries.GetValueOrDefault((competitor.Id, choice.CompetitionId));
                var entered = item?.Participates ?? false;
                if (!choice.IsChanged) { choice.IsParticipating = entered; }
                choice.ResetOriginal(entered, item?.ImportedBib);
            }
            UpdateCategory(row);
        }
        foreach (var missing in existing.Values)
        {
            if (missing.HasPendingChanges && !missing.IsPendingDelete)
            { Conflict(missing.Surname, "Keep as a new competitor", "Removed", () => Remove(missing), missing.KeepAsNew); }
            else { Remove(missing); }
        }
    }

    private void MergeSeries(SeriesDetails saved)
    {
        var old = _shownSeries!;
        if (!IsCreatingNew && saved.Values != old.Values)
        {
            var a = old.Values;
            var b = saved.Values;
            void Field(string label, string before, string draft, string after, Action<string> assign)
            {
                if (before == after || draft == after) { return; }
                if (draft == before) { assign(after); }
                else { Conflict(label, draft, after, () => assign(after)); }
            }
            Field("Event", a.Name, Name, b.Name, x => Name = x);
            Field("Location", a.Location, Location, b.Location, x => Location = x);
            Field("Organizer", a.Organizer, Organizer, b.Organizer, x => Organizer = x);
            Field("Nation", a.Nation, Nation, b.Nation, x => Nation = x);
            Field("Season", a.Season, Season, b.Season, x => Season = x);
            Field("Start date", FormatDate(a.StartDate), StartDateText, FormatDate(b.StartDate), x => StartDateText = x);
            Field("End date", FormatDate(a.EndDate), EndDateText, FormatDate(b.EndDate), x => EndDateText = x);
        }
        // A race without a calendar inherits fields even when its own saved row did not change.
        var selected = _editingCompetitionId;
        if (selected is not null && Competitions.FirstOrDefault(x => x.Id == selected) is { } before)
        {
            if (saved.Competitions.FirstOrDefault(x => x.Id == selected) is { } current)
            { CompetitionFields(before.Values, current.Values, saved.Values); }
            else
            {
                if (CompetitionDirty()) { Conflict(before.Values.ShortLabel, "Keep as a new competition", "Removed", () => IsCompetitionEditing = false); }
                else { IsCompetitionEditing = false; }
                _editingCompetitionId = null;
            }
        }
        if (Competitions.SequenceEqual(saved.Competitions)) { return; }
        var desk = DeskCompetition?.Id;
        IsChangingCompetitionPresentation = true;
        try
        {
            Competitions.Clear();
            FisCompetitions.Clear();
            foreach (var race in saved.Competitions)
            {
                Competitions.Add(race);
                if (race.Values.RaceType == RaceType.Fis) { FisCompetitions.Add(race); }
            }
            SelectedCompetition = Competitions.FirstOrDefault(x => x.Id == selected);
            DeskCompetition = Competitions.FirstOrDefault(x => x.Id == desk) ?? Competitions.FirstOrDefault();
        }
        finally { IsChangingCompetitionPresentation = false; }
        OnPropertyChanged(nameof(ActiveRaceLabel));
        OnPropertyChanged(nameof(ActiveRaceName));
    }

    private bool CompetitionFields(CompetitionValues a, CompetitionValues b, SeriesValues? savedSeries = null)
    {
        var apply = savedSeries is not null;
        var beforeSeries = _shownSeries?.Values;
        var afterSeries = savedSeries ?? beforeSeries;
        var dirty = false;
        var id = _editingCompetitionId;
        void Field<T>(string label, T before, T draft, T after, Action<T> assign)
        {
            if (!Equals(before, draft)) { dirty = true; }
            if (!apply || Equals(before, after) || Equals(draft, after)) { return; }
            if (Equals(before, draft)) { assign(after); }
            else { Conflict(label, draft?.ToString() ?? "", after?.ToString() ?? "", () => { if (_editingCompetitionId == id) { assign(after); } }); }
        }
        static string Number(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "";
        Field("Competition", a.Name, CompetitionName, b.Name, x => CompetitionName = x);
        Field("Short label", a.ShortLabel, CompetitionShortLabel, b.ShortLabel, x => CompetitionShortLabel = x);
        Field("Race date", FormatDate(a.Date), CompetitionDateText, FormatDate(b.Date), x => CompetitionDateText = x);
        Field("Discipline", a.Discipline, CompetitionDiscipline, b.Discipline, x => CompetitionDiscipline = x);
        Field("Race type", a.RaceType, CompetitionRaceType, b.RaceType, x => CompetitionRaceType = x);
        Field("Runs", a.RunCount, CompetitionRunCount, b.RunCount, x => CompetitionRunCount = x);
        Field("Codex", a.FisCode ?? "", CompetitionFisCode, b.FisCode ?? "", x => CompetitionFisCode = x);
        Field("Course", a.CourseName ?? "", CompetitionCourseName, b.CourseName ?? "", x => CompetitionCourseName = x);
        Field("Start", Number(a.StartAltitudeMeters), CompetitionStartAltitude, Number(b.StartAltitudeMeters), x => CompetitionStartAltitude = x);
        Field("Finish", Number(a.FinishAltitudeMeters), CompetitionFinishAltitude, Number(b.FinishAltitudeMeters), x => CompetitionFinishAltitude = x);
        Field("Drop", Number(a.VerticalDropMeters), CompetitionVerticalDrop, Number(b.VerticalDropMeters), x => CompetitionVerticalDrop = x);
        Field("Length", Number(a.CourseLengthMeters), CompetitionCourseLength, Number(b.CourseLengthMeters), x => CompetitionCourseLength = x);
        Field("Homologation", a.HomologationNumber ?? "", CompetitionHomologation, b.HomologationNumber ?? "", x => CompetitionHomologation = x);
        var left = a.Calendar;
        var right = b.Calendar;
        var oldTd = left?.TechnicalDelegate;
        var nextTd = right?.TechnicalDelegate;
        Field("Location", left?.Location ?? beforeSeries?.Location ?? "", CompetitionLocation, right?.Location ?? afterSeries?.Location ?? "", x => CompetitionLocation = x);
        Field("Nation", left?.Nation ?? beforeSeries?.Nation ?? "", CompetitionNation, right?.Nation ?? afterSeries?.Nation ?? "", x => CompetitionNation = x);
        Field("Category", left?.Category ?? "", CompetitionCalendarCategory, right?.Category ?? "", x => CompetitionCalendarCategory = x);
        Field("Field", CompetitionGenderLabels.Format(left?.Gender), CompetitionGender, CompetitionGenderLabels.Format(right?.Gender), x => CompetitionGender = x);
        Field("TD surname", oldTd?.LastName ?? "", CompetitionTdLastName, nextTd?.LastName ?? "", x => CompetitionTdLastName = x);
        Field("TD first name", oldTd?.FirstName ?? "", CompetitionTdFirstName, nextTd?.FirstName ?? "", x => CompetitionTdFirstName = x);
        Field("TD nation", oldTd?.Nation ?? "", CompetitionTdNation, nextTd?.Nation ?? "", x => CompetitionTdNation = x);
        Field("TD number", oldTd?.Number ?? "", CompetitionTdNumber, nextTd?.Number ?? "", x => CompetitionTdNumber = x);
        Field("Season", Number(left?.Season ?? FisSeason.FromSeries(beforeSeries?.Season ?? Season, a.Date)), CompetitionSeason,
            Number(right?.Season ?? FisSeason.FromSeries(afterSeries?.Season ?? Season, b.Date)), x => CompetitionSeason = x);
        if (apply && left != right)
        {
            _competitionCalendarRaceId = right?.RaceId;
            _competitionCalendarSource = right?.Source ?? "";
            CompetitionTdOriginalName = nextTd?.OriginalName ?? "";
        }
        return dirty;
    }
}
