using System.Globalization;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class SavedChanges(DesktopViewModels views, SeriesWorkspace workspace) : WorkspaceViewModel(views)
{
    private DispatcherTimer? _changesTimer;
    private long _seenChanges;
    private bool _pdfRefreshPending;
    private bool _readingChanges;
    internal bool _disposed;
    internal bool _applyingSavedData;
    private bool _modal;
    internal int _viewOperations;
    internal SeriesDetails? _shownSeries;
    private readonly Queue<(string Text, Action Saved, Action? Mine, bool CanKeep)> _conflicts = new();
    public bool CanKeepEdit => _conflicts.TryPeek(out var conflict) && conflict.CanKeep;
    public bool HasEditConflict => _conflicts.Count > 0;
    public string EditConflict => _conflicts.TryPeek(out var conflict) ? conflict.Text : "";

    internal void Conflict(string field, string mine, string saved, Action useSaved, Action? keep = null, bool canKeep = true)
    {
        _conflicts.Enqueue(($"{field} changed elsewhere. Your edit: {mine}   Saved: {saved}", useSaved, keep, canKeep));
    }

    internal void NotifyConflicts()
    {
        OnPropertyChanged(nameof(HasEditConflict));
        OnPropertyChanged(nameof(CanKeepEdit));
        OnPropertyChanged(nameof(EditConflict));
    }

    [RelayCommand]
    private void ResolveEdit(string choice)
    {
        if ((choice != "saved" && !CanKeepEdit) || !_conflicts.TryDequeue(out var conflict)) { return; }
        _applyingSavedData = Views.Competitors._suspendDeskChangeLog = true;
        try
        {
            if (choice == "saved") { conflict.Saved(); }
            else { conflict.Mine?.Invoke(); }
        }
        finally { _applyingSavedData = Views.Competitors._suspendDeskChangeLog = false; }
        NotifyConflicts();
        Views.Competitors.RebuildChangeLog();
        if (!HasEditConflict)
        {
            if (Views.RaceSetup._informationKey is { } key && Views.RaceSetup._pendingInformation.ContainsKey(key)) { Views.RaceSetup.QueueInformationSave(); }
            Views.Window.SetStatus("Review your edits before saving.");
        }
    }

    private bool SeriesDirty() => Views.Series.IsCreatingNew
        ? Views.Series.Name.Length != 0 || Views.Series.Location.Length != 0 || Views.Series.Organizer.Length != 0 || Views.Series.Nation != "FIN" ||
            Views.Series.StartDateText != SeriesViewModel.TodayText() || Views.Series.EndDateText != SeriesViewModel.TodayText() ||
            Views.Series.Season != FisSeason.SeriesLabel(DateOnly.FromDateTime(DateTime.Today))
        : _shownSeries?.Values is { } values && (Views.Series.Name != values.Name || Views.Series.Location != values.Location ||
            Views.Series.Organizer != values.Organizer || Views.Series.StartDateText != SeriesViewModel.FormatDate(values.StartDate) ||
            Views.Series.EndDateText != SeriesViewModel.FormatDate(values.EndDate) || Views.Series.Nation != values.Nation || Views.Series.Season != values.Season);

    // Timing can advance the revision without changing what the operator saw. Verify the original
    // values before borrowing that revision. IntermediateCount is owned by Timing, never by this form.
    internal async Task<SeriesDetails> CheckedSeriesAsync(bool duringCapture = false)
    {
        var known = Views.Series.CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
        if (_shownSeries is not { } shown || shown.Id != known.Id || Views.Series._shownGeneration != workspace.Session.Generation)
        { throw new SeriesConflictException(); }
        if (!duringCapture && known.Revision == shown.Revision) { return known; }
        var current = await workspace.ReadRaceIndexAsync();
        if (current.Id != shown.Id || current.Values != shown.Values || Views.Series._shownGeneration != workspace.Session.Generation ||
            (!duringCapture && current.Revision != known.Revision) || current.Competitions.Count != shown.Competitions.Count ||
            shown.Competitions.Any(old => current.Competitions.FirstOrDefault(x => x.Id == old.Id) is not { } race ||
                old.Values != race.Values with { IntermediateCount = old.Values.IntermediateCount }))
        { throw new SeriesConflictException(); }
        return current;
    }

    internal async Task<SeriesDetails> CheckedDeskAsync()
    {
        var series = Views.Series.CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
        if (Views.Competitors._desk is not { } shown || shown.SeriesId != series.Id || Views.Series._shownGeneration != workspace.Session.Generation)
        { throw new SeriesConflictException(); }
        if (shown.Revision == series.Revision) { return series; }
        var current = await workspace.ReadCompetitorDeskAsync();
        if (current.SeriesId != shown.SeriesId || current.Revision != series.Revision ||
            Views.Series._shownGeneration != workspace.Session.Generation || !current.Categories.SequenceEqual(shown.Categories) ||
            !current.Competitors.SequenceEqual(shown.Competitors) || !current.Participations.SequenceEqual(shown.Participations) ||
            current.Competitors.Any(x => shown.FisPointsOf(x.Id) != current.FisPointsOf(x.Id)))
        { throw new SeriesConflictException(); }
        return series;
    }

    internal CompetitionValues? _newCompetitionDefaults;

    private bool CompetitionDirty()
    {
        if (!Views.Competitions.IsCompetitionEditing) { return false; }
        var original = Views.Competitions._editingCompetitionId is { } id
            ? Views.Series.Competitions.FirstOrDefault(x => x.Id == id)?.Values : _newCompetitionDefaults;
        return original is null || CompetitionFields(original, original) || Views.Competitions.SaveCourseToAllRaces || Views.Competitions.SaveTdToAllRaces;
    }

    internal IEnumerable<OpenEdit> OpenEditors()
    {
        if (_modal || HasEditConflict || _viewOperations != 0) { yield return new(EditorKind.Dialog); }
        if (SeriesDirty()) { yield return new(EditorKind.Series); }
        if (CompetitionDirty()) { yield return new(EditorKind.Competition, Views.Competitions._editingCompetitionId, Views.Competitions._editingCompetitionId); }
        if (CategoryDirty()) { yield return new(EditorKind.Categories, Views.Competitors.SelectedCategoryRule?.Id); }
        foreach (var row in Views.Competitors._allCompetitorRows.Where(x => x.HasPendingChanges))
        { yield return new(EditorKind.Competitor, row.Id ?? row.LocalId); }
        if (Views.Draw.HasDrawDraft || Views.Draw.IsDrawBusy) { yield return new(EditorKind.StartList, Competition: Views.Draw.DrawCompetition?.Id); }
        if (Views.TimingReport.HasTimingReportEdits || Views.TimingReport.IsReportBusy || Views.TimingReport.ReportImportPreview.Count > 0)
        { yield return new(EditorKind.TimingReport, Competition: Views.TimingReport._reportDraft?.CompetitionId); }
        if (Views.PdfFactory.IsPdfBusy || Views.Navigation.IsPdfFactorySection && Views.PdfFactory.HasPdfEdits) { yield return new(EditorKind.Pdf); }
        foreach (var key in Views.RaceSetup._pendingInformation.Keys.Concat(Views.RaceSetup._informationErrors.Keys).Where(x => x.Item1 == workspace.FilePath))
        { yield return new(EditorKind.RaceInformation, Competition: key.Item2); }
        if (Views.Timing.IsTimingDevicesOpen) { yield return new(EditorKind.Devices); }
        if (Views.Window._automaticBackupSettings is { } backup &&
            (Views.Window.AutomaticBackupsEnabled != backup.Enabled || Views.Window.AutomaticBackupFolder != backup.Directory))
        { yield return new(EditorKind.Backup); }
        if (Views.Timing.ShowForerunnerEditor) { yield return new(EditorKind.RaceInformation, Competition: Views.Timing.TimingCompetition?.Id); }
        if (Views.Timing.ShowTimingCorrection || Views.Timing.ShowTimingClassificationEditor || Views.Timing.ShowManualTimestampEditor)
        { yield return new(EditorKind.Timing, Competition: Views.Timing.TimingCompetition?.Id); }
    }

    internal void OnEditorChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DrawViewModel.FirstDrawGroup) or nameof(DrawViewModel.DrawFirstBib) or nameof(DrawViewModel.DrawSkippedBibsText))
        { Views.Draw.MarkDrawSetupEdited(); }
        if (Views.Control.Requests is null || _applyingSavedData || _viewOperations != 0 || Views.Window._changingSeriesFile) { return; }
        if (e.PropertyName is nameof(SeriesViewModel.Name) or nameof(SeriesViewModel.Location) or nameof(SeriesViewModel.Organizer) or nameof(SeriesViewModel.Nation) or
            nameof(SeriesViewModel.StartDateText) or nameof(SeriesViewModel.EndDateText) or nameof(SeriesViewModel.Season) or nameof(SeriesViewModel.IsCreatingNew) or
            nameof(CompetitionsViewModel.IsCompetitionEditing) or nameof(CompetitionsViewModel.SaveCourseToAllRaces) or nameof(CompetitionsViewModel.SaveTdToAllRaces) or
            nameof(DrawViewModel.HasUnsavedRunInput) or nameof(DrawViewModel.IsDrawBusy) or nameof(MainViewModel.ActiveSection) or
            nameof(DrawViewModel.DrawMoveToPosition) or nameof(DrawViewModel.DrawMoveReason) or nameof(DrawViewModel.DrawMoveJuryReference) or nameof(DrawViewModel.DrawMoveOperator) or
            nameof(TimingReportViewModel.HasTimingReportEdits) or nameof(TimingReportViewModel.IsReportBusy) or
            nameof(PdfFactoryViewModel.PdfTopMargin) or nameof(PdfFactoryViewModel.PdfBottomMargin) or nameof(PdfFactoryViewModel.PdfLeftMargin) or nameof(PdfFactoryViewModel.PdfRightMargin) or
            nameof(PdfFactoryViewModel.PdfShowCodesInNonFisReports) or nameof(PdfFactoryViewModel.IsPdfBusy) or nameof(PdfFactoryViewModel.CustomPdfTitle) or
            nameof(TimingViewModel.ShowTimingCorrection) or nameof(TimingViewModel.ShowTimingClassificationEditor) or nameof(TimingViewModel.ShowManualTimestampEditor) or
            nameof(TimingViewModel.ShowForerunnerEditor) or nameof(TimingViewModel.IsTimingDevicesOpen) or nameof(HasEditConflict) or
            nameof(WindowViewModel.AutomaticBackupsEnabled) or nameof(WindowViewModel.AutomaticBackupFolder) ||
            e.PropertyName?.StartsWith("Competition", StringComparison.Ordinal) == true ||
            e.PropertyName?.StartsWith("Category", StringComparison.Ordinal) == true)
        { PublishOpenEdits(); }
    }

    internal void PublishOpenEdits()
    {
        if (Views.Control.Requests is not null && !_applyingSavedData) { workspace.Session.Edits.Replace(OpenEditors()); }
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
        { if (_changesTimer is not null) { Views.Window.SetStatus("Could not check the saved event for changes. Check access to the file.", true); } }
    }

    private bool CanRefresh => !_disposed && Views.Series.IsEditingSeries && !Views.Window._changingSeriesFile && !_modal && !HasEditConflict &&
        _viewOperations == 0 && Views.Competitors._deskCommitGate.CurrentCount > 0 && Views.RaceSetup._informationSaveGate.CurrentCount > 0 &&
        Views.Competitors._desk is not null && _shownSeries is not null;

    internal async Task RefreshSavedDataAsync()
    {
        if (_readingChanges || !CanRefresh) { return; }
        _readingChanges = true;
        var generation = workspace.Session.Generation;
        var previous = Views.Competitors._desk!;
        try
        {
            var changes = await Task.Run(() => workspace.ChangesSinceAsync(_seenChanges));
            if (!CanRefresh || workspace.Session.Generation != generation) { return; }
            if (changes.Scopes.HasFlag(SessionScope.Pdf))
            {
                Views.PdfFactory.InvalidateLivePdfInputs();
                _pdfRefreshPending = Views.Navigation.IsPdfFactorySection;
            }
            if (_pdfRefreshPending && Views.Navigation.IsPdfFactorySection && !Views.PdfFactory.IsPdfBusy && !Views.PdfFactory.HasPdfEdits)
            {
                await Views.PdfFactory.RefreshPdfFactoryAsync(keepEdits: true);
                _pdfRefreshPending = Views.Navigation.IsPdfFactorySection && (Views.PdfFactory.IsPdfBusy || Views.PdfFactory.HasPdfEdits);
            }
            if (changes.Sequence == _seenChanges) { return; }
            var latest = await Task.Run(() => workspace.ReadRaceIndexAsync());
            if (!CanRefresh || previous != Views.Competitors._desk || generation != workspace.Session.Generation) { return; }
            if (latest.Id != previous.SeriesId || latest.Revision <= Math.Min(previous.Revision, _shownSeries!.Revision))
            { _seenChanges = changes.Sequence; return; }
            var saved = await Task.Run(() => workspace.ReadOverviewAsync());
            var informationKey = Views.RaceSetup._informationKey;
            var race = saved.Series.Competitions.FirstOrDefault(x => x.Id == informationKey?.Item2);
            var information = race is null ? null : await Task.Run(() => workspace.ReadRaceInformationAsync(race.Id));
            if (CanRefresh && generation == workspace.Session.Generation && changes.Scopes.HasFlag(SessionScope.Timing) &&
                workspace.Session.TimingVisible && workspace.Timing?.ListId is not null)
            {
                if (workspace.Timing.ReadProjection() is { } current && Views.Timing._timingList?.Id == current.List.Id &&
                    Views.Timing._timingList != current.List)
                {
                    Views.Timing._timingList = current.List;
                    Views.Timing.RefreshTiming();
                    Views.Live.PollLiveTiming();
                }
                await Views.Timing.LoadTimingForerunnersAsync(keepEditorDraft: Views.Timing.ShowForerunnerEditor);
            }
            if (!CanRefresh || previous != Views.Competitors._desk || generation != workspace.Session.Generation ||
                saved.Series.Id != previous.SeriesId || saved.Series.Revision < Views.Series.CurrentSeries?.Revision || Views.RaceSetup._informationKey != informationKey) { return; }
            _applyingSavedData = Views.Competitors._suspendDeskChangeLog = true;
            try
            {
                MergeSeries(saved.Series);
                MergeDesk(saved.Desk);
                if (race is not null) { Views.RaceSetup.MergeInformation(race, information); }
                else if (informationKey is { } removed)
                {
                    if (Views.RaceSetup._pendingInformation.ContainsKey(removed) || Views.RaceSetup._informationErrors.ContainsKey(removed))
                    { Conflict("Race information", "Open edits", "Competition removed", () => Views.RaceSetup.ForgetRaceInformation(removed.Item2), canKeep: false); }
                    else { Views.RaceSetup.ForgetRaceInformation(removed.Item2); }
                }
                _shownSeries = saved.Series;
                workspace.Session.Adopt(saved.Series);
                _seenChanges = changes.Sequence;
            }
            finally { _applyingSavedData = Views.Competitors._suspendDeskChangeLog = false; }
            NotifyConflicts();
            Views.Competitors.RebuildChangeLog();
            if (Views.Navigation.IsDrawSection && Views.Draw.DrawCompetition is { } shown && !Views.Draw.HasDrawDraft && !Views.Draw.IsDrawBusy && !HasEditConflict &&
                Views.Draw._drawDesk?.SeriesRevision != saved.Series.Revision)
            {
                var updated = saved.Series.Competitions.FirstOrDefault(x => x.Id == shown.Id);
                Views.Draw._settingDraw = true;
                try
                {
                    Views.Draw.DrawCompetition = updated;
                    if (updated is not null && Views.Draw.DrawRun > updated.Values.RunCount) { Views.Draw.DrawRun = 1; }
                }
                finally { Views.Draw._settingDraw = false; }
                await Views.Draw.LoadDrawAsync();
            }
        }
        finally { _readingChanges = false; }
    }

    private bool CategoryDirty() => Views.Competitors.SelectedCategoryRule is { } rule
        ? CategoryFields(rule.Values, rule.Values, apply: false)
        : Views.Competitors.CategoryLabel.Length != 0 || Views.Competitors.CategoryMinYearText.Length != 0 || Views.Competitors.CategoryMaxYearText.Length != 0 ||
            Views.Competitors.CategoryGenderText != "Any" || Views.Competitors.CategoryOrderText != Views.Competitors._newCategoryOrder;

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
        Field("Category", a.Label, Views.Competitors.CategoryLabel, b.Label, x => Views.Competitors.CategoryLabel = x);
        Field("First year", Number(a.BirthYearMin), Views.Competitors.CategoryMinYearText, Number(b.BirthYearMin), x => Views.Competitors.CategoryMinYearText = x);
        Field("Last year", Number(a.BirthYearMax), Views.Competitors.CategoryMaxYearText, Number(b.BirthYearMax), x => Views.Competitors.CategoryMaxYearText = x);
        Field("Gender", Label(a.Gender), Views.Competitors.CategoryGenderText, Label(b.Gender), x => Views.Competitors.CategoryGenderText = x);
        Field("Order", Number(a.DisplayOrder), Views.Competitors.CategoryOrderText, Number(b.DisplayOrder), x => Views.Competitors.CategoryOrderText = x);
        return dirty;
    }

    private void MergeDesk(CompetitorDeskDetails saved)
    {
        Views.Competitors._desk = saved;
        if (!Views.Competitors.CategoryRules.SequenceEqual(saved.Categories))
        {
            var selected = Views.Competitors.SelectedCategoryRule;
            var dirty = CategoryDirty();
            Views.Competitors.CategoryRules.Clear();
            foreach (var rule in saved.Categories) { Views.Competitors.CategoryRules.Add(rule); }
            Views.Competitors.SelectedCategoryRule = Views.Competitors.CategoryRules.FirstOrDefault(x => x.Id == selected?.Id);
            if (selected is not null)
            {
                if (Views.Competitors.SelectedCategoryRule is { } updated) { CategoryFields(selected.Values, updated.Values, apply: true); }
                else if (dirty) { Conflict(selected.Values.Label, "Keep as a new category", "Removed", Views.Competitors.NewCategoryRule); }
                else { Views.Competitors.NewCategoryRule(); }
            }
            else if (!dirty) { Views.Competitors.NewCategoryRule(); }
        }
        var columns = Views.Series.Competitions.Select(x => (x.Id, x.Values.ShortLabel)).ToArray();
        foreach (var row in Views.Competitors._allCompetitorRows)
        {
            if (!row.GridEntries.Select(x => (x.CompetitionId, x.Label)).SequenceEqual(columns))
            {
                var edited = row.GridEntries.Where(x => x.IsChanged).ToDictionary(x => x.CompetitionId);
                Views.Competitors.FillGridEntries(row);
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
            if (row.Id is null) { Views.Competitors.UpdateCategory(row); }
        }
        var entries = saved.Participations.ToDictionary(e => (e.CompetitorId, e.CompetitionId));
        var existing = Views.Competitors._allCompetitorRows.Where(x => x.Id is not null).ToDictionary(x => x.Id!.Value);
        void Remove(CompetitorGridRow row)
        {
            Views.Competitors._allCompetitorRows.Remove(row);
            Views.Competitors.VisibleCompetitors.Remove(row);
            Views.Competitors._selectedExportRows.Remove(row);
            if (Views.Competitors.SelectedCompetitorRow == row) { Views.Competitors.SelectedCompetitorRow = null; }
        }
        foreach (var competitor in saved.Competitors)
        {
            var points = saved.FisPointsOf(competitor.Id);
            if (!existing.Remove(competitor.Id, out var row))
            {
                row = CompetitorGridRow.From(competitor, points);
                Views.Competitors.FillGridEntries(row);
                Views.Competitors.SubscribeRow(row);
                Views.Competitors.UpdateCategory(row);
                Views.Competitors._allCompetitorRows.Insert(Math.Max(0, Views.Competitors._allCompetitorRows.Count - 1), row);
                if (Views.Competitors.MatchesCompetitorColumnFilters(row)) { Views.Competitors.VisibleCompetitors.Insert(Math.Max(0, Views.Competitors.VisibleCompetitors.Count - 1), row); }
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
            Views.Competitors.UpdateCategory(row);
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
        if (!Views.Series.IsCreatingNew && saved.Values != old.Values)
        {
            var a = old.Values;
            var b = saved.Values;
            void Field(string label, string before, string draft, string after, Action<string> assign)
            {
                if (before == after || draft == after) { return; }
                if (draft == before) { assign(after); }
                else { Conflict(label, draft, after, () => assign(after)); }
            }
            Field("Event", a.Name, Views.Series.Name, b.Name, x => Views.Series.Name = x);
            Field("Location", a.Location, Views.Series.Location, b.Location, x => Views.Series.Location = x);
            Field("Organizer", a.Organizer, Views.Series.Organizer, b.Organizer, x => Views.Series.Organizer = x);
            Field("Nation", a.Nation, Views.Series.Nation, b.Nation, x => Views.Series.Nation = x);
            Field("Season", a.Season, Views.Series.Season, b.Season, x => Views.Series.Season = x);
            Field("Start date", SeriesViewModel.FormatDate(a.StartDate), Views.Series.StartDateText, SeriesViewModel.FormatDate(b.StartDate), x => Views.Series.StartDateText = x);
            Field("End date", SeriesViewModel.FormatDate(a.EndDate), Views.Series.EndDateText, SeriesViewModel.FormatDate(b.EndDate), x => Views.Series.EndDateText = x);
        }
        // A race without a calendar inherits fields even when its own saved row did not change.
        var selected = Views.Competitions._editingCompetitionId;
        if (selected is not null && Views.Series.Competitions.FirstOrDefault(x => x.Id == selected) is { } before)
        {
            if (saved.Competitions.FirstOrDefault(x => x.Id == selected) is { } current)
            { CompetitionFields(before.Values, current.Values, saved.Values); }
            else
            {
                if (CompetitionDirty()) { Conflict(before.Values.ShortLabel, "Keep as a new competition", "Removed", () => Views.Competitions.IsCompetitionEditing = false); }
                else { Views.Competitions.IsCompetitionEditing = false; }
                Views.Competitions._editingCompetitionId = null;
            }
        }
        if (Views.Series.Competitions.SequenceEqual(saved.Competitions)) { return; }
        var desk = Views.Competitors.DeskCompetition?.Id;
        Views.Competitions.IsChangingCompetitionPresentation = true;
        try
        {
            Views.Series.Competitions.Clear();
            Views.Series.FisCompetitions.Clear();
            foreach (var race in saved.Competitions)
            {
                Views.Series.Competitions.Add(race);
                if (race.Values.RaceType == RaceType.Fis) { Views.Series.FisCompetitions.Add(race); }
            }
            Views.Competitions.SelectedCompetition = Views.Series.Competitions.FirstOrDefault(x => x.Id == selected);
            Views.Competitors.DeskCompetition = Views.Series.Competitions.FirstOrDefault(x => x.Id == desk) ?? Views.Series.Competitions.FirstOrDefault();
        }
        finally { Views.Competitions.IsChangingCompetitionPresentation = false; }
        Views.Navigation.Notify(nameof(MainViewModel.ActiveRaceLabel));
        Views.Navigation.Notify(nameof(MainViewModel.ActiveRaceName));
    }

    private bool CompetitionFields(CompetitionValues a, CompetitionValues b, SeriesValues? savedSeries = null)
    {
        var apply = savedSeries is not null;
        var beforeSeries = _shownSeries?.Values;
        var afterSeries = savedSeries ?? beforeSeries;
        var dirty = false;
        var id = Views.Competitions._editingCompetitionId;
        void Field<T>(string label, T before, T draft, T after, Action<T> assign)
        {
            if (!Equals(before, draft)) { dirty = true; }
            if (!apply || Equals(before, after) || Equals(draft, after)) { return; }
            if (Equals(before, draft)) { assign(after); }
            else { Conflict(label, draft?.ToString() ?? "", after?.ToString() ?? "", () => { if (Views.Competitions._editingCompetitionId == id) { assign(after); } }); }
        }
        static string Number(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "";
        Field("Competition", a.Name, Views.Competitions.CompetitionName, b.Name, x => Views.Competitions.CompetitionName = x);
        Field("Short label", a.ShortLabel, Views.Competitions.CompetitionShortLabel, b.ShortLabel, x => Views.Competitions.CompetitionShortLabel = x);
        Field("Race date", SeriesViewModel.FormatDate(a.Date), Views.Competitions.CompetitionDateText, SeriesViewModel.FormatDate(b.Date), x => Views.Competitions.CompetitionDateText = x);
        Field("Discipline", a.Discipline, Views.Competitions.CompetitionDiscipline, b.Discipline, x => Views.Competitions.CompetitionDiscipline = x);
        Field("Race type", a.RaceType, Views.Competitions.CompetitionRaceType, b.RaceType, x => Views.Competitions.CompetitionRaceType = x);
        Field("Runs", a.RunCount, Views.Competitions.CompetitionRunCount, b.RunCount, x => Views.Competitions.CompetitionRunCount = x);
        Field("Codex", a.FisCode ?? "", Views.Competitions.CompetitionFisCode, b.FisCode ?? "", x => Views.Competitions.CompetitionFisCode = x);
        Field("Course", a.CourseName ?? "", Views.Competitions.CompetitionCourseName, b.CourseName ?? "", x => Views.Competitions.CompetitionCourseName = x);
        Field("Start", Number(a.StartAltitudeMeters), Views.Competitions.CompetitionStartAltitude, Number(b.StartAltitudeMeters), x => Views.Competitions.CompetitionStartAltitude = x);
        Field("Finish", Number(a.FinishAltitudeMeters), Views.Competitions.CompetitionFinishAltitude, Number(b.FinishAltitudeMeters), x => Views.Competitions.CompetitionFinishAltitude = x);
        Field("Drop", Number(a.VerticalDropMeters), Views.Competitions.CompetitionVerticalDrop, Number(b.VerticalDropMeters), x => Views.Competitions.CompetitionVerticalDrop = x);
        Field("Length", Number(a.CourseLengthMeters), Views.Competitions.CompetitionCourseLength, Number(b.CourseLengthMeters), x => Views.Competitions.CompetitionCourseLength = x);
        Field("Homologation", a.HomologationNumber ?? "", Views.Competitions.CompetitionHomologation, b.HomologationNumber ?? "", x => Views.Competitions.CompetitionHomologation = x);
        var left = a.Calendar;
        var right = b.Calendar;
        var oldTd = left?.TechnicalDelegate;
        var nextTd = right?.TechnicalDelegate;
        Field("Location", left?.Location ?? beforeSeries?.Location ?? "", Views.Competitions.CompetitionLocation, right?.Location ?? afterSeries?.Location ?? "", x => Views.Competitions.CompetitionLocation = x);
        Field("Nation", left?.Nation ?? beforeSeries?.Nation ?? "", Views.Competitions.CompetitionNation, right?.Nation ?? afterSeries?.Nation ?? "", x => Views.Competitions.CompetitionNation = x);
        Field("Category", left?.Category ?? "", Views.Competitions.CompetitionCalendarCategory, right?.Category ?? "", x => Views.Competitions.CompetitionCalendarCategory = x);
        Field("Field", CompetitionGenderLabels.Format(left?.Gender), Views.Competitions.CompetitionGender, CompetitionGenderLabels.Format(right?.Gender), x => Views.Competitions.CompetitionGender = x);
        Field("TD surname", oldTd?.LastName ?? "", Views.Competitions.CompetitionTdLastName, nextTd?.LastName ?? "", x => Views.Competitions.CompetitionTdLastName = x);
        Field("TD first name", oldTd?.FirstName ?? "", Views.Competitions.CompetitionTdFirstName, nextTd?.FirstName ?? "", x => Views.Competitions.CompetitionTdFirstName = x);
        Field("TD nation", oldTd?.Nation ?? "", Views.Competitions.CompetitionTdNation, nextTd?.Nation ?? "", x => Views.Competitions.CompetitionTdNation = x);
        Field("TD number", oldTd?.Number ?? "", Views.Competitions.CompetitionTdNumber, nextTd?.Number ?? "", x => Views.Competitions.CompetitionTdNumber = x);
        Field("Season", Number(left?.Season ?? FisSeason.FromSeries(beforeSeries?.Season ?? Views.Series.Season, a.Date)), Views.Competitions.CompetitionSeason,
            Number(right?.Season ?? FisSeason.FromSeries(afterSeries?.Season ?? Views.Series.Season, b.Date)), x => Views.Competitions.CompetitionSeason = x);
        if (apply && left != right)
        {
            Views.Competitions._competitionCalendarRaceId = right?.RaceId;
            Views.Competitions._competitionCalendarSource = right?.Source ?? "";
            Views.Competitions.CompetitionTdOriginalName = nextTd?.OriginalName ?? "";
        }
        return dirty;
    }
}
