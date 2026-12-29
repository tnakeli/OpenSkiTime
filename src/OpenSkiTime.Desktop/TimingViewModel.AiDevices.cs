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
        var devices = await AlgeResultsSource.ListDevicesAsync(TimingHttp, username, password, ct);
        return devices.Select(d => new AccountDevice(d.Id, d.Name, d.Type)).ToArray();
    }

    internal void CheckClientReplay(TimingConnection connection)
    {
        if (connection.Source != TimingSourceType.ReplayFile) { return; }
        try
        {
            var files = new ControlFiles(Views.AuditTrail.UiPreferences.LocalDirectory, () => workspace.FilePath, Views.Control.SavedBackupDirectory);
            _ = files.CheckReplay(connection.ReplayPath);
        }
        catch (ControlException) { throw new DomainValidationException("Choose a local replay file outside protected folders."); }
    }

    internal void CheckDeviceEditors()
    {
        if (IsTimingDevicesOpen || _timingSettingsChanged || Views.TimingSettings.TimingSettingsNotSaved || Views.TimingSettings.HasTimingMigrationNotes ||
            Views.TimingSettings.AlgeAccounts.Any(account => account.IsFetching || account.Password.Length > 0))
        { throw new TimingBlockedException("Finish editing and leave Timing devices first."); }
    }

    private TimingPreferencesStore CheckDeviceChange(DeviceChange change, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Views.Control.CheckWindowForClient(change.Target, leaving: false);
        CheckDeviceEditors();
        if (timingPreferencesStore is null || IsTimingBusy || OpeningTimingRun || !TimingListeningTask.IsCompleted ||
            !BackupClockTask.IsCompleted || !HandClockTask.IsCompleted || !Views.TimingSettings.TimyIdentificationTask.IsCompleted ||
            SignalMonitor is not null || BackupSignalMonitor is not null || HandSignalMonitor is not null ||
            Views.Control.ClientReportRead is not null || Views.TimingReport.IsReportDeviceReading || !Views.TimingReport.ReportDeviceStopping.IsCompleted || !Views.TimingReport.ReportDeviceReadTask.IsCompleted ||
            workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true ||
            Enum.GetValues<CaptureRole>().Select(Capture.RoleStatus).Any(x =>
                x.Receiving || x.Connecting || x.Stopping || x.SwitchPending || x.Fault || x.Pending != 0))
        { throw new TimingBlockedException("Stop every clock and device read and resolve storage faults before editing the devices."); }
        return timingPreferencesStore;
    }

    internal async Task SetDevicesFromClientAsync(DeviceChange change, CancellationToken ct)
    {
        IReadOnlyList<TimyUsbDeviceInfo>? timys = null;
        var request = 0;
        (int Row, TimingReportDevice Value)[] drafts = [];
        (int Row, TimingReportDevice Value)[] CheckReportEditor()
        {
            var current = Views.Settings.TimerEquipmentDrafts();
            if (current.Length != 0 && Views.Settings.IsReportEquipmentVisible)
            { throw new TimingBlockedException("Save the edited timer rows in the Timing report tab before changing devices."); }
            return current;
        }
        if (change.Settings.Assignments.Any(x => x.Connection.Source == TimingSourceType.TimyUsb))
        {
            var identification = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                CheckDeviceChange(change, ct);
                drafts = CheckReportEditor();
                return Views.TimingSettings.StartClientIdentification(ct);
            }, DispatcherPriority.Normal, ct);
            request = identification.Request;
            // Do not require a UI continuation to cancel a USB wait during shutdown.
            timys = await identification.Read.WaitAsync(ct).ConfigureAwait(false);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // The operator may have opened an editor or started a clock while the Timys answered.
            var store = CheckDeviceChange(change, ct);
            var configuration = change.Settings;
            if (timys is not null)
            {
                if (!CheckReportEditor().SequenceEqual(drafts))
                { throw new TimingBlockedException("Timer details changed during USB identification. Check the report equipment and retry."); }
                configuration = Views.TimingSettings.ResolveClientTimys(request, configuration, timys);
            }
            foreach (var assignment in configuration.Assignments) { CheckClientReplay(assignment.Connection); }
            store.Save(configuration, change.Expected);
            if (timys is not null) { Views.TimingSettings.RememberTimys(timys, fromClient: true); }
            Views.TimingSettings.SavedTimingPreferences = configuration;
            Views.TimingSettings.ApplyTimingConfiguration(configuration, primary: true, backup: true);
            TimingConfigured = true;
            TimingSettingsSaved(fromClient: true);
        }, DispatcherPriority.Normal, ct);
    }
}
