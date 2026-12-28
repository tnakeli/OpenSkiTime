using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

// Live B Clock: an optional, independent auxiliary capture that follows the active A run.
// Strict isolation: B work runs detached from A connect, capture and run switching. Every B failure is caught and shown
// as B Clock status only. B observations go to the auxiliary tables and the read-only comparison, never to A timing.
public sealed partial class TimingViewModel
{
    private BackupMonitorSnapshot? _backupComparison;
    [ObservableProperty] private string _backupClockStatusText = "B Clock · not configured";
    [ObservableProperty] private BackupClockHealth _backupClockHealth = BackupClockHealth.NotConfigured;
    [ObservableProperty] private bool _isBackupClockActive;
    public bool HasBackupClockProblem => BackupClockHealth is BackupClockHealth.MissingSignal
        or BackupClockHealth.TimeDifferenceWarning or BackupClockHealth.DeviceUnavailable;
    public bool CanRetryBackupClock => IsTimingConnected && Capture.BackupClockExpected;
    internal Task BackupClockTask => Capture.BackupClockTask;
    partial void OnBackupClockHealthChanged(BackupClockHealth value)
    { OnPropertyChanged(nameof(HasBackupClockProblem)); OnPropertyChanged(nameof(CanIgnoreBackupWarning)); OnPropertyChanged(nameof(HasBackupDeviceProblem)); }
    // Only an unavailable device or storage fault is retried; a missing signal or a time difference is ignored instead.
    public bool HasBackupDeviceProblem => BackupClockHealth == BackupClockHealth.DeviceUnavailable;

    [RelayCommand]
    private void RetryBackupClock()
    {
        if (CanRetryBackupClock && Capture.RetryBackupClock(Views.TimingSettings.CaptureConfiguration))
        { Views.Window.SetStatus("Reconnecting B Clock. A timing continues unchanged."); }
    }

    private void ResetBackupClock()
    {
        _backupComparison = null;
        Capture.ResetBackupClock();
    }

    private void RefreshBackupClockStatus()
    {
        var state = workspace.Auxiliary?.State(AuxiliaryTimingRole.B);
        IsBackupClockActive = state is { IsActive: true, Live: true };
        BackupClockStatus status;
        if (!IsTimingConnected || !Capture.BackupClockExpected)
        {
            status = IsTimingConnected || Views.TimingSettings.BackupTimingRoles.Count == 0
                ? BackupClockStatus.Evaluate(false, false, null, null)
                : new(BackupClockHealth.NotConfigured, "B Clock · starts with timing");
        }
        else if (Capture.BackupClockConnecting && !IsBackupClockActive) { status = new(BackupClockHealth.WaitingForB, "B Clock · connecting…"); }
        else
        {
            var fault = !string.IsNullOrWhiteSpace(state?.Fault) ? state!.Fault
                : Capture.BackupClockError.Length != 0 ? Capture.BackupClockError
                : Capture.BackupRunSwitchFailed ? Capture.BackupRunSwitchMessage : null;
            status = BackupClockStatus.Evaluate(true, IsBackupClockActive, fault, _backupComparison);
            // ALGE Results readings are saved but not compared while the file cannot tell which run they belong to; a
            // missing-signal warning would blame the device.
            if (fault is null && IsBackupClockActive && state!.EvidenceHeld)
            { status = new(BackupClockHealth.DeviceUnavailable, "B Clock · readings held · the run windows cannot be read from the file; check storage"); }
        }
        BackupClockHealth = status.Health;
        BackupClockStatusText = status.Text;
        OnPropertyChanged(nameof(CanRetryBackupClock));
    }

    internal static bool SameLocalTimingEndpoint(CaptureOptions left, CaptureOptions right)
        => CaptureService.SameLocalTimingEndpoint(left, right);
}
