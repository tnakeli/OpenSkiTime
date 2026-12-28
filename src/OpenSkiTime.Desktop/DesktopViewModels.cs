using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

/// <summary>One set of views per window, all observing the same race session.</summary>
public sealed class DesktopViewModels : IDisposable
{
    public DesktopViewModels(SeriesWorkspace workspace, IFileDialogs dialogs,
        IEntryExchange? entryExchange = null, FisLocalStore? fisStore = null,
        CategoryRulePresetStore? categoryRulePresetStore = null,
        RecentSeriesStore? recentSeriesStore = null, TimingPreferencesStore? timingPreferencesStore = null,
        HttpClient? informationHttp = null, TimingReportDefaultsStore? reportDefaultsStore = null,
        FisTimingDeviceCache? timingDeviceCache = null, HttpClient? submissionHttp = null,
        Reporting.ReportGenerationService? pdfGenerator = null, Reporting.IPdfOpener? pdfOpener = null,
        TimeProvider? timeProvider = null, UiPreferencesStore? uiPreferencesStore = null,
        IAuditTrailReader? auditReader = null, DebugBundleExporter? debugBundleExporter = null,
        UpdateClient? updateClient = null, bool installedCopy = false, AutomaticBackupPreferencesStore? backupPreferencesStore = null,
        IAlgeDriverSetup? algeDriverSetup = null, Devices.ITimingDeviceCatalog? deviceCatalog = null)
    {
        Navigation = new(this, workspace, dialogs);
        Window = new(this, workspace, dialogs, timeProvider, backupPreferencesStore);
        Series = new(this, workspace, dialogs, recentSeriesStore);
        Competitions = new(this, workspace, dialogs);
        Competitors = new(this, workspace, dialogs, entryExchange, fisStore, categoryRulePresetStore, informationHttp);
        RaceSetup = new(this, workspace, dialogs, informationHttp);
        Draw = new(this, workspace, dialogs, entryExchange);
        Timing = new(this, workspace, dialogs, timingPreferencesStore);
        TimingSettings = new(this, workspace, timingPreferencesStore, algeDriverSetup, deviceCatalog);
        Results = new(this, workspace, dialogs, submissionHttp);
        TimingReport = new(this, workspace, dialogs);
        PdfFactory = new(this, workspace, pdfGenerator, pdfOpener);
        Live = new(this, workspace);
        Settings = new(this, workspace, reportDefaultsStore, timingDeviceCache, updateClient, installedCopy);
        AuditTrail = new(this, workspace, dialogs, uiPreferencesStore, auditReader, debugBundleExporter);
        Control = new(this, workspace, timingPreferencesStore);
        Edits = new(this, workspace);
    }

    public MainViewModel Navigation { get; }
    public WindowViewModel Window { get; }
    public SeriesViewModel Series { get; }
    public CompetitionsViewModel Competitions { get; }
    public CompetitorsViewModel Competitors { get; }
    public RaceSetupViewModel RaceSetup { get; }
    public DrawViewModel Draw { get; }
    public TimingViewModel Timing { get; }
    public TimingSettingsViewModel TimingSettings { get; }
    public ResultsViewModel Results { get; }
    public TimingReportViewModel TimingReport { get; }
    public PdfFactoryViewModel PdfFactory { get; }
    public LiveViewModel Live { get; }
    public SettingsViewModel Settings { get; }
    public AuditTrailViewModel AuditTrail { get; }
    public ClientControl Control { get; }
    public SavedChanges Edits { get; }

    public void Dispose()
    {
        Edits.IsDisposed = true;
        Edits.StopObservingChanges();
        Control.Dispose();
        Window.DetachSeriesBackup()?.Dispose();
        Settings.Dispose();
        AuditTrail.Dispose();
        Timing.Dispose();
        TimingReport.Dispose();
        RaceSetup.Dispose();
        Results.Dispose();
        PdfFactory.Dispose();
        Competitors.Dispose();
        Timing.TimingDetailsSaving.GetAwaiter().GetResult();
        Window.LocalHistorySaved.GetAwaiter().GetResult();
    }
}

/// <summary>Publish open edits after the view has reacted to a property change.</summary>
public abstract class WorkspaceViewModel(DesktopViewModels views) : ObservableObject
{
    public DesktopViewModels Views { get; } = views;

    internal void Notify(string property) => OnPropertyChanged(property);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);
        Views.Edits.OnEditorChanged(e);
    }
}
