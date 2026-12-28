using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private static string SavedAlgePassword(string username) => new AlgeAccountEditor(username).PeekPassword();

    private async Task<IReadOnlyList<AccountDevice>> FetchDevicesFromClientAsync(string username, CancellationToken ct)
    {
        var password = SavedAlgePassword(username);
        if (password.Length == 0) { throw new DomainValidationException("Save the account password in Settings first."); }
        var devices = await AlgeResultsSource.ListDevicesAsync(_timingHttp, username, password, ct);
        return devices.Select(d => new AccountDevice(d.Id, d.Name, d.Type)).ToArray();
    }

    private void CheckClientReplay(TimingConnection connection)
    {
        if (connection.Source != TimingSourceType.ReplayFile) { return; }
        try
        {
            var files = new ControlFiles(_uiPreferences.LocalDirectory, () => workspace.FilePath, SavedBackupDirectory);
            _ = files.CheckReplay(connection.ReplayPath);
        }
        catch (ControlException) { throw new DomainValidationException("Choose a local replay file outside protected folders."); }
    }

    private void CheckDeviceEditors()
    {
        if (IsTimingDevicesOpen || _timingSettingsChanged || _timingSettingsNotSaved || HasTimingMigrationNotes ||
            AlgeAccounts.Any(account => account.IsFetching || account.Password.Length > 0))
        { throw new TimingBlockedException("Finish editing and leave Timing devices first."); }
    }

    private async Task SetDevicesFromClientAsync(DeviceChange change, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            CheckWindowForClient(change.Target, leaving: false);
            CheckDeviceEditors();
            if (timingPreferencesStore is null || IsTimingBusy || _openingTimingRun || !TimingListeningTask.IsCompleted ||
                !BackupClockTask.IsCompleted || !HandClockTask.IsCompleted || !TimyIdentificationTask.IsCompleted ||
                _signalMonitor is not null || _backupSignalMonitor is not null || _handSignalMonitor is not null ||
                _clientReportRead is not null || IsReportDeviceReading || !_reportDeviceStopping.IsCompleted || !ReportDeviceReadTask.IsCompleted ||
                workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true ||
                Enum.GetValues<CaptureRole>().Select(Capture.RoleStatus).Any(x =>
                    x.Receiving || x.Connecting || x.Stopping || x.SwitchPending || x.Fault || x.Pending != 0))
            { throw new TimingBlockedException("Stop every clock and device read and resolve storage faults before editing the devices."); }

            foreach (var assignment in change.Settings.Assignments) { CheckClientReplay(assignment.Connection); }
            timingPreferencesStore.Save(change.Settings, change.Expected);
            _savedTimingPreferences = change.Settings;
            ApplyTimingConfiguration(change.Settings, primary: true, backup: true);
            _timingConfigured = true;
            TimingSettingsStatus = "Timing settings saved on this computer.";
            RefreshBackupClockStatus();
            RefreshHandClockStatus();
        });
    }
}
