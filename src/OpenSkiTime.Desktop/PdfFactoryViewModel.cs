using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Reporting;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

/// <summary>The groups of the PDF Factory list: the reports common to the whole event series, and those of one competition.</summary>
public enum PdfReportScope { Series, Competition }

/// <summary>A folding group of the PDF Factory list, headed "Event series: name" or "Competition: name".</summary>
public sealed record PdfReportGroup(PdfReportScope Scope, string Name)
{
    public string Label => Scope == PdfReportScope.Series ? "Event series" : "Competition";
    // The group header shows the key's text.
    public override string ToString() => Label + ": " + Name;
}

public sealed class PdfFactoryRow : ObservableObject
{
    public PdfReportDescriptor Descriptor { get; }
    public PdfReportGroup Group { get; }
    public string Name => Descriptor.DisplayName;
    public string FileName => Descriptor.FileName;
    /// <summary>The file with its competition subfolder, as listed in the view.</summary>
    public string RelativePath => Descriptor.RelativePath;
    public string OutputPath { get; }
    public string Status { get; }
    public string? Reason => Descriptor.UnavailableReason ?? Descriptor.GenerateAllSkipReason;
    public bool CanGenerate => Descriptor.CanGenerate;
    public bool CanOpen { get; }
    public string GenerateLabel => CanOpen ? "Regenerate" : "Generate";
    public string OpenLabel => Status == "Outdated" ? "Open old" : "Open";
    public bool IsOutdated => Status == "Outdated";
    public bool IsGenerated => Status == "Generated";
    public bool IsNotGenerated => !CanOpen;
    public IAsyncRelayCommand GenerateCommand { get; }
    public IRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand ToggleLiveCommand { get; }
    private bool _live;
    public bool Live { get => _live; internal set => SetProperty(ref _live, value); }
    internal void RefreshLiveCheckBox() => OnPropertyChanged(nameof(Live));
    private string _liveStatus = "";
    public string LiveStatus { get => _liveStatus; internal set => SetProperty(ref _liveStatus, value); }
    public PdfFactoryRow(PdfReportDescriptor descriptor, PdfReportGroup group, string outputPath, PdfReportStatus status, Func<Task> generate, Action open, bool live = false, Func<PdfFactoryRow, Task>? toggleLive = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(group);
        Descriptor = descriptor;
        Group = group;
        OutputPath = outputPath;
        Status = status switch { PdfReportStatus.Generated => "Generated", PdfReportStatus.Outdated => "Outdated", _ => "Not generated" };
        CanOpen = status != PdfReportStatus.NotGenerated;
        GenerateCommand = new AsyncRelayCommand(generate);
        OpenCommand = new RelayCommand(open);
        _live = live;
        ToggleLiveCommand = new AsyncRelayCommand(() => toggleLive?.Invoke(this) ?? Task.CompletedTask);
    }
}

public sealed partial class PdfFactoryViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    Reporting.ReportGenerationService? pdfGenerator, Reporting.IPdfOpener? pdfOpener)
    : WorkspaceViewModel(views), IDisposable
{
    private readonly ReportGenerationService _pdfGenerator = pdfGenerator ?? new(new QuestPdfRenderer(), new PdfTraceLogger());
    internal IPdfOpener PdfOpener { get; } = pdfOpener ?? new SystemPdfOpener();
    private EventPrintProfile _pdfProfile = new();
    private PdfFactorySettings? _shownPdfSettings;
    private int _pdfLoad;
    internal List<string> TemporaryPdfs { get; } = [];
    public ObservableCollection<PdfFactoryRow> PdfReports { get; } = [];
    private DataGridCollectionView? _pdfReportsView;
    /// <summary>
    /// The report list in its folding groups: the event series reports first, then the competition's, whatever column the
    /// operator sorts by.
    /// </summary>
    public DataGridCollectionView PdfReportsView => _pdfReportsView ??= CreatePdfReportsView();
    private DataGridCollectionView CreatePdfReportsView()
    {
        var view = new DataGridCollectionView(PdfReports);
        view.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(PdfFactoryRow.Group)));
        return view;
    }
    // The groups the operator folded, remembered with the local UI preferences rather than the series file.
    internal HashSet<PdfReportScope> CollapsedPdfGroups { get; } = [];
    public bool IsPdfGroupExpanded(PdfReportGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return !CollapsedPdfGroups.Contains(group.Scope);
    }
    /// <summary>Remembers a group the operator folded or opened; the next competition, refresh or start shows it the same way.</summary>
    public void RememberPdfGroupExpanded(PdfReportGroup group, bool expanded)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!(expanded ? CollapsedPdfGroups.Remove(group.Scope) : CollapsedPdfGroups.Add(group.Scope))) { return; }
        try { Views.AuditTrail.UiPreferences.SaveCollapsedPdfGroups(CollapsedPdfGroups); Views.Window.RecordDesktopAction("preferences.pdfGroups"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Views.Window.SetStatus("PDF Factory could not remember the folded groups. Check local application data permissions.", error: true); }
    }
    // Explicit group keys keep the series group first: a group made from the rows alone would follow the column sort. The
    // keys are set once the rows are in, and the view is built again in one pass: the grid shows a group that was created
    // empty as folded, even after rows arrive in it.
    private void SetPdfReportGroups(params PdfReportGroup[] groups)
    {
        var keys = PdfReportsView.GroupDescriptions[0].GroupKeys;
        keys.Clear();
        keys.AddRange(groups);
        if (groups.Length > 0) { PdfReportsView.Refresh(); }
    }
    [ObservableProperty] private CompetitionDetails? _pdfCompetition;
    [ObservableProperty] private bool _isPdfBusy;
    [ObservableProperty] private string _pdfLiveNotice = "";
    [ObservableProperty] private string _pdfSummary = "Save an event series as an .ost file first.";
    [ObservableProperty] private string _pdfTemplateLabel = "Default OpenSkiTime styling";
    [ObservableProperty] private decimal _pdfTopMargin = 15;
    // Competitor codes (Sportti ID) in club race reports; FIS reports always show them.
    [ObservableProperty] private bool _pdfShowCodesInNonFisReports;
    [ObservableProperty] private decimal _pdfBottomMargin = 15;
    [ObservableProperty] private decimal _pdfLeftMargin = 12;
    [ObservableProperty] private decimal _pdfRightMargin = 12;
    [RelayCommand]
    internal async Task ShowPdfFactoryAsync()
    {
        if (IsPdfBusy || !await Views.Navigation.ConfirmLeavingTimingAsync()) { return; }
        if (!await Views.RaceSetup.FlushRaceInformationAsync() || !await Views.TimingReport.FlushTimingReportAsync()) { return; }
        Views.Navigation.SwitchSection(WorkspaceSection.PdfFactory);
        if (!Views.Navigation.IsPdfFactorySection) { return; }
        await SelectPdfCompetitionAsync(Views.Series.Competitions.FirstOrDefault(x => x.Id == Views.Navigation.ActiveRaceId) ?? Views.Series.Competitions.FirstOrDefault());
    }
    internal async Task SelectPdfCompetitionAsync(CompetitionDetails? competition)
    {
        PdfCompetition = competition;
        if (competition is not null)
        { Views.Navigation.SelectCompetition(competition); }
        await RefreshPdfFactoryAsync();
    }
    internal async Task RefreshPdfFactoryAsync(bool keepEdits = false)
    {
        var load = keepEdits ? _pdfLoad : ++_pdfLoad;
        var shown = _shownPdfSettings;
        if (!workspace.IsOpen)
        {
            _shownPdfSettings = null;
            SetPdfReportGroups();
            PdfReports.Clear();
            ClearCustomPdfs();
            PdfSummary = "Save an event series as an .ost file first.";
            return;
        }
        var competitionId = PdfCompetition?.Id;
        try
        {
            var source = await Task.Run(() => new PdfReportSourceBuilder(new Devices.AlgeDecoderFactory()).BuildAsync(workspace, competitionId));
            // A file notification can describe the very state displayed already. Replacing rows
            // then would discard the focused checkbox or folded group while the operator uses it.
            if (keepEdits && shown is not null && SamePdfSettings(shown, source.Settings)) { return; }
            var rows = await Task.Run(() => ReportCatalog.GetAvailableReports(source).Select(d => (Descriptor: d, Status: ReportStatusService.GetStatus(source, d))).ToArray());
            if (load != _pdfLoad || workspace.FilePath != source.FilePath ||
                keepEdits && (!ReferenceEquals(shown, _shownPdfSettings) || !Views.Navigation.IsPdfFactorySection || IsPdfBusy ||
                    HasPdfEdits)) { return; }
            _shownPdfSettings = source.Settings;
            _pdfProfile = source.Settings.Profile;
            PdfTopMargin = _pdfProfile.TopMm; PdfBottomMargin = _pdfProfile.BottomMm;
            PdfLeftMargin = _pdfProfile.LeftMm; PdfRightMargin = _pdfProfile.RightMm;
            PdfShowCodesInNonFisReports = _pdfProfile.ShowCodesInNonFisReports;
            PdfTemplateLabel = _pdfProfile.TemplatePdf is { Length: > 0 } ? "Embedded background: " + _pdfProfile.TemplateName
                : _pdfProfile.TemplateName is null ? "Default OpenSkiTime styling" : "Background unavailable; using default styling";
            var seriesGroup = new PdfReportGroup(PdfReportScope.Series, source.Series.Values.Name);
            var competitionGroup = source.Competition is { } race ? new PdfReportGroup(PdfReportScope.Competition, race.Values.Name) : null;
            SetPdfReportGroups();
            PdfReports.Clear();
            foreach (var row in rows)
            {
                var descriptor = row.Descriptor;
                var outputPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source.FilePath)!, descriptor.RelativePath));
                var group = descriptor.CompetitionId is null ? seriesGroup : competitionGroup ?? seriesGroup;
                PdfReports.Add(new(descriptor, group, outputPath, row.Status, () => GeneratePdfAsync(descriptor.Id), () => OpenPdf(outputPath),
                    source.Settings.LiveReports.Contains(descriptor.Id), row => TogglePdfLiveAsync(source.FilePath, row)));
            }
            SetPdfReportGroups(competitionGroup is null ? [seriesGroup] : [seriesGroup, competitionGroup]);
            RebuildCustomPdfs(source.Settings, source.FilePath);
            UpdatePdfLiveStatuses(Views.Live.LivePanel?.State);
            PdfSummary = $"{rows.Length} reports | PDFs are stored beside {Path.GetFileName(source.FilePath)}.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError("PDF Factory refresh failed: {0}", ex.GetType().Name);
            PdfSummary = "PDF Factory could not read this series. Check the file and reopen this view.";
            Views.Window.SetStatus(PdfSummary, true);
        }
    }
    private static bool SamePdfSettings(PdfFactorySettings a, PdfFactorySettings b) =>
        a.Profile with { TemplatePdf = null } == b.Profile with { TemplatePdf = null } &&
        a.Profile.TemplatePdf.AsSpan().SequenceEqual(b.Profile.TemplatePdf) &&
        a.Reports.SequenceEqual(b.Reports) && a.LiveReports.SequenceEqual(b.LiveReports) && a.CustomPdfs.SequenceEqual(b.CustomPdfs);

    private async Task TogglePdfLiveAsync(string file, PdfFactoryRow row)
    {
        if (IsPdfBusy) { return; }
        try
        {
            var selected = !row.Live;
            await Task.Run(() => workspace.SetPdfLiveForFileAsync(file, row.Descriptor.Id, selected, expectedSha256: null, Views.Timing.Command()));
            row.Live = selected;
            if (workspace.FilePath == file && PdfReports.FirstOrDefault(x => x.Descriptor.Id == row.Descriptor.Id) is { } current)
            { current.Live = selected; }
            UpdatePdfLiveStatuses(null);
            InvalidateLivePdfInputs();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            row.RefreshLiveCheckBox();
            row.LiveStatus = "Could not save Live selection. Check the series file and retry.";
            Views.Window.SetStatus(row.LiveStatus, true);
        }
    }

    private static string LivePdfName(PdfReportDescriptor report) =>
        report.Type + (report.RunNumber is { } run ? "-" + run.ToString(System.Globalization.CultureInfo.InvariantCulture) : "") + ".pdf";

    internal static LivePdfSelection BuildPdfSelection(PdfReportSource source, Guid competitionId)
    {
        var reports = ReportCatalog.GetAvailableReports(source)
            .Where(x => source.Settings.LiveReports.Contains(x.Id))
            .Take(LiveDocuments.MaxReportSelections)
            .Select(report =>
            {
                var receipt = source.Settings.Reports.FirstOrDefault(x => x.ReportId == report.Id && x.FileName == report.RelativePath);
                var path = receipt is null ? null : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source.FilePath)!, report.RelativePath));
                // Each message has at most 40 entries, with room for JSON escaping within the 2 MiB limit.
                if (path?.Length > LiveDocuments.MaxLocalPath) { path = ""; }
                var hash = receipt is null ? null : receipt.PdfHash is { Length: 64 } value ? value.ToLowerInvariant() : "";
                return new LivePdfSource(LivePdfName(report), report.DisplayName, path, hash,
                    receipt?.GeneratedAt, receipt?.SourceVersion == ReportStatusService.VersionFor(source, report));
            }).ToArray();
        return new(competitionId, reports);
    }

    private DateTimeOffset _nextPdfOffer;
    private bool _preparingLivePdfs;
    private LivePdfSelection? _lastPdfOffer;
    private LivePdfInputs? _preparedPdfInputs;
    private bool _livePdfUsesTiming;
    private long _pdfSettingsRevision;

    private sealed record LivePdfInputs(string File, Guid Competition, long? SeriesRevision,
        TimingWorkspace? Timing, TimingSnapshot? Snapshot, long SettingsRevision);

    internal void InvalidateLivePdfInputs()
    {
        _pdfSettingsRevision++;
        _nextPdfOffer = default;
    }

    // The competition whose live session receives documents: the one published before its draw, or the one open in Timing.
    private Guid? LivePdfCompetition => Views.Live.PreDrawCompetition?.Id ?? Views.Timing.TimingCompetition?.Id;

    // Offers the selected PDFs to the panel while a Local or Cloud session runs (or is stopped but still public), at most every
    // five seconds and only when the series, PDF settings or (for run reports) timing changed.
    internal void OfferLivePdfsWhenDue(Guid competition, TimingWorkspace? timing, TimingSnapshot? snapshot)
    {
        if (_preparingLivePdfs || Views.Live.LivePanel is not { } panel || workspace.FilePath is not { } file || DateTimeOffset.UtcNow < _nextPdfOffer
            || !panel.State.Channels.Any(x => x.Kind is PublisherKind.Local or PublisherKind.Cloud
                && (x.Health.State is PublisherState.Starting or PublisherState.Running or PublisherState.Reconnecting
                    || x.Health.State == PublisherState.Stopped && x.Health.PublicUrl is not null))) { return; }
        var inputs = new LivePdfInputs(file, competition, Views.Series.CurrentSeries?.Revision, timing, snapshot, _pdfSettingsRevision);
        var comparableInputs = _livePdfUsesTiming ? inputs : inputs with { Snapshot = null };
        if (comparableInputs == _preparedPdfInputs) { return; }
        _nextPdfOffer = DateTimeOffset.UtcNow.AddSeconds(5);
        _ = DesktopFailures.ObserveAsync(OfferLivePdfsAsync(inputs, panel));
    }

    private async Task OfferLivePdfsAsync(LivePdfInputs inputs, LiveTiming.Client.ControlPanelProcess panel)
    {
        _preparingLivePdfs = true;
        var competition = inputs.Competition;
        bool IsCurrentWorkspace() => !Views.Live.LiveDisposed && Views.Live.LivePanel == panel && Views.Live.LiveCompetitionId == competition
            && LivePdfCompetition == competition && workspace.FilePath == inputs.File && workspace.Timing == inputs.Timing;
        try
        {
            var (selection, usesTiming) = await Task.Run(async () =>
            {
                var settings = await workspace.ReadPdfFactoryAsync();
                if (settings.LiveReports.Count == 0) { return (new LivePdfSelection(competition, []), false); }
                // Series-only selections don't need competition replay.
                var scope = competition.ToString("N") + "/";
                Guid? sourceRace = settings.LiveReports.Any(x => x.StartsWith(scope, StringComparison.Ordinal)) ? competition : null;
                var source = await new PdfReportSourceBuilder(new Devices.AlgeDecoderFactory()).BuildAsync(workspace, sourceRace);
                var generated = BuildPdfSelection(source, competition);
                // Embedded custom PDFs become staged files; only their path and hash go to the worker, never the bytes.
                var staged = new Dictionary<Guid, string?>();
                foreach (var (info, _) in LiveCustomPdfs(settings, competition))
                {
                    try
                    {
                        staged[info.Id] = await _customPdfStaging.StageForLiveAsync(info, async () =>
                            (await workspace.ReadCustomPdfForFileAsync(inputs.File, info.Id)).Bytes);
                    }
                    catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException
                        or IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning("Custom PDF could not be staged for live: {0}", ex.GetType().Name);
                        staged[info.Id] = null;
                    }
                }
                return (AddCustomPdfs(generated, settings, x => staged.GetValueOrDefault(x.Id)), sourceRace is not null);
            });
            if (!IsCurrentWorkspace() || _pdfSettingsRevision != inputs.SettingsRevision || Views.Series.CurrentSeries?.Revision != inputs.SeriesRevision) { return; }
            _livePdfUsesTiming = usesTiming;
            _preparedPdfInputs = usesTiming ? inputs : inputs with { Snapshot = null };
            if (_lastPdfOffer?.CompetitionId == competition && _lastPdfOffer.Reports.SequenceEqual(selection.Reports)) { return; }
            _lastPdfOffer = selection;
            panel.OfferDocuments(selection);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsCurrentWorkspace())
            { PdfSummary = "Could not prepare live PDFs. Check the series file. Live results continue."; }
        }
        finally { _preparingLivePdfs = false; }
    }

    internal void UpdatePdfLiveStatuses(ControlPanelOutput? panel)
    {
        var active = panel?.Channels.Where(x => x.Kind is PublisherKind.Local or PublisherKind.Cloud
            && x.Health.State is PublisherState.Starting or PublisherState.Running or PublisherState.Reconnecting).ToArray() ?? [];
        PdfLiveNotice = string.Join(" | ", (panel?.Channels ?? []).Where(x =>
                x.Kind is PublisherKind.Local or PublisherKind.Cloud && x.Health.PdfCompetitionId == Views.Live.LiveCompetitionId
                && x.Health.PdfError is not null && (x.Health.PublicUrl is not null || x.Health.State == PublisherState.Starting))
            .Select(x => x.Kind + " · " + x.Health.PdfError));
        foreach (var row in PdfReports)
        {
            if (!row.Live) { row.LiveStatus = ""; continue; }
            var name = LivePdfName(row.Descriptor);
            if (active.Length == 0 || (row.Descriptor.CompetitionId is { } race && race != Views.Live.LiveCompetitionId))
            {
                row.LiveStatus = row.IsOutdated ? "Outdated. Regenerate to update the live copy."
                    : row.CanOpen ? "Selected for Local / Cloud" : "Generate this report to share it.";
                continue;
            }
            row.LiveStatus = string.Join(" | ", active.Select(channel => channel.Kind + " · "
                + (channel.Health.PdfCompetitionId == Views.Live.LiveCompetitionId
                    ? channel.Health.PdfStatus?.FirstOrDefault(x => x.FileName == name)?.Message ?? channel.Health.PdfError ?? "Waiting to publish"
                    : "Waiting to publish")));
        }
        var offered = Views.Live.LiveCompetitionId is { } live
            ? CustomPdfRules.LiveNames(CustomPdfs.Where(x => x.Live && CustomPdfRules.IsOfferedTo(x.Info, live)).Select(x => x.Info), GeneratedLiveNames())
            : new Dictionary<Guid, string>();
        foreach (var row in CustomPdfs)
        {
            if (!row.Live) { row.LiveStatus = ""; continue; }
            if (active.Length == 0 || !offered.TryGetValue(row.Info.Id, out var name))
            { row.LiveStatus = "Selected for Local / Cloud"; continue; }
            row.LiveStatus = string.Join(" | ", active.Select(channel => channel.Kind + " · "
                + (channel.Health.PdfCompetitionId == Views.Live.LiveCompetitionId
                    ? channel.Health.PdfStatus?.FirstOrDefault(x => x.FileName == name)?.Message ?? channel.Health.PdfError ?? "Waiting to publish"
                    : "Waiting to publish")));
        }
    }

    private void OpenPdf(string outputPath)
    {
        try { PdfOpener.Open(outputPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceError("Opening PDF failed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("Could not open the PDF. Check that it exists and a default PDF reader is installed.", true);
        }
    }
    private async Task GeneratePdfAsync(string? id)
    {
        if (IsPdfBusy || !workspace.IsOpen) { return; }
        IsPdfBusy = true;
        try
        {
            // Capture fresh immutable data before rendering. Rendering never holds the workspace gate.
            var competitionId = PdfCompetition?.Id;
            var source = await Task.Run(() => new PdfReportSourceBuilder(new Devices.AlgeDecoderFactory()).BuildAsync(workspace, competitionId));
            async Task SaveMetadata(GeneratedPdf metadata)
            {
                await Task.Run(() => workspace.SaveGeneratedPdfForFileAsync(source.FilePath, metadata, Views.Timing.Command()));
            }
            IReadOnlyList<PdfGenerationOutcome> outcomes;
            if (id is null) { outcomes = await _pdfGenerator.GenerateAllAsync(source, SaveMetadata, Views.Window.Clock.GetLocalNow()); }
            else
            {
                var descriptor = ReportCatalog.GetAvailableReports(source).FirstOrDefault(x => x.Id == id);
                if (descriptor is null) { return; }
                outcomes = [await _pdfGenerator.GenerateAsync(source, descriptor, SaveMetadata, Views.Window.Clock.GetLocalNow())];
            }
            InvalidateLivePdfInputs();
            var failures = outcomes.Where(x => !x.Success).ToArray();
            var reports = id is null ? ReportCatalog.GetAvailableReports(source) : [];
            var unavailable = reports.Count(x => !x.CanGenerate);
            var waiting = reports.Count(x => x.Type == PdfReportType.RefereeReport && x.CanGenerate && x.GenerateAllSkipReason is not null);
            await RefreshPdfFactoryAsync();
            PdfSummary = $"{outcomes.Count(x => x.Success)} report(s) generated; {unavailable} unavailable skipped; {failures.Length} failed."
                + (waiting == 0 ? "" : $" {waiting} referee report(s) skipped until the run is complete.")
                + string.Join("", failures.Select(x => " " + ReportCatalog.GetAvailableReports(source).First(d => d.Id == x.ReportId).DisplayName + ": " + x.Error));
            Views.Window.SetStatus(PdfSummary, failures.Length > 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError("PDF Factory generation failed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("Could not prepare PDF data. Check the series file and retry.", true);
        }
        finally { IsPdfBusy = false; }
    }
    [RelayCommand] private Task GenerateAllPdfsAsync() => GeneratePdfAsync(null);
    private EventPrintProfile CurrentPdfProfile() => _pdfProfile with
    { TopMm = PdfTopMargin, BottomMm = PdfBottomMargin, LeftMm = PdfLeftMargin, RightMm = PdfRightMargin, ShowCodesInNonFisReports = PdfShowCodesInNonFisReports };
    [RelayCommand]
    private async Task PreviewPdfProfileAsync()
    {
        if (IsPdfBusy) { return; }
        IsPdfBusy = true;
        try
        {
            var profile = CurrentPdfProfile();
            profile.Validate();
            var path = Path.Combine(Path.GetTempPath(), "OpenSkiTime-PrintProfile-" + Guid.NewGuid().ToString("N") + ".pdf");
            TemporaryPdfs.Add(path);
            await Task.Run(() => QuestPdfRenderer.RenderPrintProfilePreview(profile, path));
            PdfOpener.Open(path);
            Views.Window.SetStatus("Print profile preview opened. The red box shows the current margins; save the profile to apply them.");
        }
        catch (DomainValidationException ex) { Views.Window.SetStatus(ex.Message, true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError("Print profile preview failed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("Could not open the print profile preview. Check the background, temporary folder permissions and default PDF reader, then retry.", true);
        }
        finally { IsPdfBusy = false; }
    }
    public void Dispose()
    {
        foreach (var path in TemporaryPdfs)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Trace.TraceWarning("Temporary PDF cleanup failed: {0}", ex.GetType().Name); }
        }
        _customPdfStaging.Dispose();
    }
    [RelayCommand]
    private async Task SavePdfProfileAsync()
    {
        if (!workspace.IsOpen || IsPdfBusy) { return; }
        await Views.Window.GuardAsync(async () =>
        {
            var profile = CurrentPdfProfile();
            profile.Validate();
            await Task.Run(() => workspace.SavePrintProfileAsync(profile, Views.Timing.Command()));
            InvalidateLivePdfInputs();
            await RefreshPdfFactoryAsync();
            Views.Window.SetStatus("Print profile saved. Existing PDFs can be regenerated with this profile.");
        });
    }
    public async Task SetPdfTemplateAsync(string path)
    {
        if (!workspace.IsOpen || IsPdfBusy) { return; }
        try
        {
            if (new FileInfo(path).Length > 20_000_000) { throw new DomainValidationException("The PDF background must be at most 20 MB."); }
            var bytes = await File.ReadAllBytesAsync(path);
            await Task.Run(() => QuestPdfRenderer.ValidateTemplate(bytes));
            _pdfProfile = _pdfProfile with { TemplateName = Path.GetFileName(path), TemplatePdf = bytes };
            await SavePdfProfileAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceError("PDF background import failed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("The background could not be loaded. Use an unencrypted A4 PDF of at most 20 MB.", true);
        }
    }
    [RelayCommand]
    private async Task RemovePdfTemplateAsync()
    {
        _pdfProfile = _pdfProfile with { TemplateName = null, TemplatePdf = null };
        await SavePdfProfileAsync();
    }

    internal void ResetLiveOffer()
    {
        _lastPdfOffer = null;
        _preparedPdfInputs = null;
        _nextPdfOffer = default;
    }
}
