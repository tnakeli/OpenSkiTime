using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed record BackupMonitorRow(int Bib, string Position, string A, string B, string Difference, string Status)
{
    // A B impulse without an A impulse has no bib.
    public string BibText => Bib == 0 ? "—" : Bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
    // Sort key of the shown difference (full precision, exact decimal): numeric order, negative values included.
    public decimal? DifferenceValue => decimal.TryParse(Difference, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
}

public sealed partial class TimingViewModel
{
    private volatile BackupAlerts? _controlAlerts;
    internal BackupAlerts? ClockAlerts => _controlAlerts;
    private readonly BackupMonitor _backupMonitor = new();
    private IReadOnlyList<AuxiliaryTimingObservation>? _backupObservationSource;
    private TimingObservation[] _backupObservations = [];
    public ObservableCollection<BackupMonitorRow> BackupMonitorRows { get; } = [];
    [ObservableProperty] private bool _canShowBackup;
    // Toggled by the B times button like Hand times: the read-only panel stays open until it is switched off.
    [ObservableProperty] private bool _showBackupTimes;
    partial void OnShowBackupTimesChanged(bool value) { if (value && CanShowBackup) { RefreshBackupMonitor(); } }
    [ObservableProperty] private string _backupWarning = "";
    [ObservableProperty] private string _backupDisplayLabel = "B system · read-only";
    [ObservableProperty] private int _backupStartWarningMilliseconds = 50;
    [ObservableProperty] private int _backupFinishWarningMilliseconds = 100;
    [ObservableProperty] private int _backupMissingGraceSeconds = 5;
    partial void OnBackupStartWarningMillisecondsChanged(int value) => OnTimingSettingChanged();
    partial void OnBackupFinishWarningMillisecondsChanged(int value) => OnTimingSettingChanged();
    partial void OnBackupMissingGraceSecondsChanged(int value) => OnTimingSettingChanged();
    public bool HasBackupWarning => BackupWarning.Length != 0;
    public string BackupButtonText => HasBackupWarning ? "⚠ B times" : "B times";
    partial void OnBackupWarningChanged(string value)
    { OnPropertyChanged(nameof(HasBackupWarning)); OnPropertyChanged(nameof(BackupButtonText)); }

    [RelayCommand]
    private void ShowBackup() => ShowBackupTimes = !ShowBackupTimes && CanShowBackup;

    // Ignores the B warnings shown now (a missing B signal, a B impulse without A, a time difference); A timing is unchanged.
    // A later warning is shown again.
    public bool CanIgnoreBackupWarning => BackupClockHealth is BackupClockHealth.MissingSignal or BackupClockHealth.TimeDifferenceWarning;

    [RelayCommand]
    private void IgnoreBackupWarning()
    {
        if (!CanIgnoreBackupWarning) { return; }
        _backupMonitor.IgnoreCurrentWarnings();
        RefreshBackupMonitor();
        Views.Window.SetStatus("B warnings ignored. A timing is unchanged; a new B warning is shown again.");
    }

    [RelayCommand]
    private void HideBackup() => ShowBackupTimes = false;

    internal void ResetBackupMonitor()
    {
        _controlAlerts = null;
        _backupMonitor.Reset(); BackupMonitorRows.Clear();
        _backupObservationSource = null; _backupObservations = [];
        _backupComparison = null;
        ShowBackupTimes = false; CanShowBackup = false; BackupWarning = "";
    }

    // B comparison is optional evidence. A failure here is shown as a B warning and never reaches A refresh paths.
    internal void RefreshBackupMonitor()
    {
        try { RefreshBackupMonitorCore(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _controlAlerts = null;
            ShowBackupTimes = false; CanShowBackup = false; _backupComparison = null;
            BackupWarning = "B comparison is unavailable: " + ex.Message;
        }
        try { RefreshBackupClockStatus(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { BackupClockHealth = BackupClockHealth.DeviceUnavailable; BackupClockStatusText = "B Clock · status unavailable · " + ex.Message; }
    }

    private void RefreshBackupMonitorCore()
    {
        var now = DateTimeOffset.UtcNow;
        var state = workspace.Auxiliary?.State(AuxiliaryTimingRole.B);
        var a = workspace.Timing?.Snapshot;
        var active = state is { IsActive: true, Live: true } && state.ListId == a?.ListId;
        CanShowBackup = active;
        if (!active)
        {
            ResetBackupMonitor();
            BackupWarning = state is { IsActive: true, Live: true } ? Capture.BackupRunSwitchMessage : "";
            return;
        }
        // Cloud polling/history recovery takes longer than directly attached devices.
        var cloud = state!.AllOptions.Any(x => x.Device.Contains("ALGE Results", StringComparison.Ordinal));
        var grace = Math.Max(cloud ? 10m : 1m, BackupMissingGraceSeconds);
        var policy = new BackupComparisonPolicy(
            (long)(Math.Clamp(BackupStartWarningMilliseconds, 0.01m, 60000m) * TimeSpan.TicksPerMillisecond),
            (long)(Math.Clamp(BackupFinishWarningMilliseconds, 0.01m, 60000m) * TimeSpan.TicksPerMillisecond),
            MissingGraceTicks: (long)(Math.Min(grace, 300m) * TimeSpan.TicksPerSecond));
        if (!ReferenceEquals(_backupObservationSource, state.Observations))
        {
            _backupObservationSource = state.Observations;
            _backupObservations = state.Observations.Select(x => x.Observation)
                .Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null).ToArray();
        }
        var comparison = _backupMonitor.Update(state.SessionId, a, _backupObservations, now, policy);
        _backupComparison = comparison;
        _controlAlerts = comparison.Warnings.Count > 0 && state.Fault is null
            ? new(a!.ListId, state.SessionId, comparison) : null;
        BackupWarning = state.Fault ?? string.Join(" · ", comparison.Warnings.Take(3))
            + (comparison.Warnings.Count > 3 ? $" · +{comparison.Warnings.Count - 3} more" : "");
        if (!ShowBackupTimes) { return; }
        // B-only rows (no bib) each stand alone.
        var rows = comparison.Rows.GroupBy(x => x.Bib == 0 ? "b:" + x.RowKey : x.Bib.ToString(CultureInfo.InvariantCulture))
            .OrderByDescending(g => g.Where(x => !x.IsElapsed).Max(x => x.ATicks ?? x.BTicks ?? 0)).Take(20)
            .SelectMany(g => g.OrderBy(x => x.Position == "Start" ? 0 : x.Position == "Finish" ? 1 : 2))
            .Select(x => new BackupMonitorRow(x.Bib, x.Position, FormatBackupTicks(x.ATicks, x.IsElapsed),
                FormatBackupTicks(x.BTicks, x.IsElapsed), x.DifferenceTicks is { } delta
                    ? (delta / (decimal)TimeSpan.TicksPerSecond).ToString("+0.0000000;-0.0000000;0.0000000", CultureInfo.InvariantCulture) : "—",
                x.Warning.Length != 0 ? x.Warning : x.IgnoredWarning.Length != 0 ? "Ignored · " + x.IgnoredWarning
                    : x.BTicks is null ? "Waiting / unmatched" : "Observed")).ToArray();
        if (!BackupMonitorRows.SequenceEqual(rows))
        { BackupMonitorRows.Clear(); foreach (var row in rows) { BackupMonitorRows.Add(row); } }
    }

    private static string FormatBackupTicks(long? ticks, bool elapsed) => ticks is not { } value ? "—"
        : elapsed ? (value / (decimal)TimeSpan.TicksPerSecond).ToString("0.0000000", CultureInfo.InvariantCulture)
        : TimingTime.FormatTimeOfDay(value);
}
