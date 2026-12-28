using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingViewModel
{
    internal static string SavedAlgePassword(string username) => new AlgeAccountEditor(username).PeekPassword();

    internal async Task<IReadOnlyList<AccountDevice>> FetchDevicesFromClientAsync(string username, CancellationToken ct)
    {
        var password = SavedAlgePassword(username);
        if (password.Length == 0) { throw new DomainValidationException("Save the account password in Settings first."); }
        var devices = await AlgeResultsSource.ListDevicesAsync(_timingHttp, username, password, ct);
        return devices.Select(d => new AccountDevice(d.Id, d.Name, d.Type)).ToArray();
    }

    internal void CheckClientReplay(TimingConnection connection)
    {
        if (connection.Source != TimingSourceType.ReplayFile) { return; }
        try
        {
            var files = new ControlFiles(Views.AuditTrail._uiPreferences.LocalDirectory, () => workspace.FilePath, Views.Control.SavedBackupDirectory);
            _ = files.CheckReplay(connection.ReplayPath);
        }
        catch (ControlException) { throw new DomainValidationException("Choose a local replay file outside protected folders."); }
    }

    internal void CheckDeviceEditors()
    {
        if (IsTimingDevicesOpen || _timingSettingsChanged || Views.TimingSettings._timingSettingsNotSaved || Views.TimingSettings.HasTimingMigrationNotes ||
            Views.TimingSettings.AlgeAccounts.Any(account => account.IsFetching || account.Password.Length > 0))
        { throw new TimingBlockedException("Finish editing and leave Timing devices first."); }
    }

    internal async Task SetDevicesFromClientAsync(DeviceChange change, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            Views.Control.CheckWindowForClient(change.Target, leaving: false);
            CheckDeviceEditors();
            if (timingPreferencesStore is null || IsTimingBusy || _openingTimingRun || !TimingListeningTask.IsCompleted ||
                !BackupClockTask.IsCompleted || !HandClockTask.IsCompleted || !Views.TimingSettings.TimyIdentificationTask.IsCompleted ||
                _signalMonitor is not null || _backupSignalMonitor is not null || _handSignalMonitor is not null ||
                Views.Control._clientReportRead is not null || Views.TimingReport.IsReportDeviceReading || !Views.TimingReport._reportDeviceStopping.IsCompleted || !Views.TimingReport.ReportDeviceReadTask.IsCompleted ||
                workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true ||
                Enum.GetValues<CaptureRole>().Select(Capture.RoleStatus).Any(x =>
                    x.Receiving || x.Connecting || x.Stopping || x.SwitchPending || x.Fault || x.Pending != 0))
            { throw new TimingBlockedException("Stop every clock and device read and resolve storage faults before editing the devices."); }

            foreach (var assignment in change.Settings.Assignments) { CheckClientReplay(assignment.Connection); }
            timingPreferencesStore.Save(change.Settings, change.Expected);
            Views.TimingSettings._savedTimingPreferences = change.Settings;
            Views.TimingSettings.ApplyTimingConfiguration(change.Settings, primary: true, backup: true);
            _timingConfigured = true;
            TimingSettingsStatus = "Timing settings saved on this computer.";
            RefreshBackupClockStatus();
            RefreshHandClockStatus();
        });
    }
}
