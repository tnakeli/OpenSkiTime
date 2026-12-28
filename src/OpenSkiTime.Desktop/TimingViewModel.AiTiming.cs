using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingViewModel
{
    internal async Task TimingFromClientAsync(TimingControl request, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var target = request.Context.Target!;
            var operation = request.Operation;
            if (Views.Edits._disposed || Views.Control.Requests is null || target.Generation != workspace.Session.Generation ||
                target.SeriesId != workspace.Session.Series?.Id) { throw new SeriesConflictException(); }
            if (operation.Action == TimingAction.RetryStorage)
            {
                if (operation.ListId != (Capture.RoleStatus(operation.Role).ActualRun ?? Guid.Empty))
                { throw new SeriesConflictException(); }
                await Capture.RetryStorageAsync(operation.Role);
                RefreshTiming();
                return;
            }

            var opening = operation.Action == TimingAction.Open;
            Views.Control.CheckWindowForClient(target, leaving: opening, coordinated: true);
            if (IsTimingBusy || _openingTimingRun || !TimingListeningTask.IsCompleted || _timingSettingsChanged ||
                ShowTimingClassificationEditor || ShowTimingCorrection || Views.Control.IsEditingText?.Invoke() == true)
            { throw new TimingBlockedException("Finish the current timing operation or edit first."); }
            var timing = workspace.Timing ?? throw new SeriesConflictException();
            var stamp = request.Stamp!;
            if (opening)
            {
                var saved = SavedCaptureSettings();
                var race = Views.Series.Competitions.FirstOrDefault(x => x.Id == target.CompetitionId) ?? throw new SeriesConflictException();
                timing.ReadSnapshot(out var version);
                if (version != stamp.RunSelection || timing.PositionVersion != stamp.PositionVersion)
                { throw new SeriesConflictException(); }
                _openingTimingRun = true;
                try
                {
                    await ShowTimingRunAsync(new(race, target.Run!.Value), request, saved, ct);
                    if (!Views.Navigation.IsTimingSection || timing.ListId != operation.ListId) { throw new SeriesConflictException(); }
                    await TimingListeningTask;
                    if (!timing.IsActive) { await StartFromClientAsync(request.List!, saved, required: false); }
                }
                finally { _openingTimingRun = false; }
                return;
            }
            if (!Views.Navigation.IsTimingSection || _timingList?.Id != operation.ListId) { throw new SeriesConflictException(); }
            timing.CheckTarget(stamp);
            switch (operation.Action)
            {
                case TimingAction.IgnoreWarning:
                    RefreshBackupMonitor();
                    if (!CanIgnoreBackupWarning || _controlAlerts is not { } alerts ||
                        alerts.ListId != operation.ListId || request.Warnings != alerts.Key)
                    { throw new SeriesConflictException(); }
                    IgnoreBackupWarning();
                    break;
                case TimingAction.Start:
                    if (timing.IsActive) { throw new TimingBlockedException("Timing is already active. Check the clock state."); }
                    await StartFromClientAsync(request.List!, SavedCaptureSettings(), required: true);
                    break;
                case TimingAction.Stop:
                    await Capture.StopFromClientAsync(ct);
                    _timingRetryAt = long.MaxValue;
                    break;
                case TimingAction.Reconnect or TimingAction.Restart:
                    var settings = SavedCaptureSettings() ?? throw new TimingBlockedException("Save timing devices in Settings first.");
                    await Capture.ReconnectFromClientAsync(operation.Role, operation.Action == TimingAction.Restart,
                        settings, timing.LastCaptureOptions?.DeviceDate ?? request.List!.Plan.Competition.Date, FollowTimingOrder, ct);
                    break;
                case TimingAction.SimulationClock:
                    if (_simulator is null || !timing.IsSimulation || !timing.IsReceiving)
                    { throw new TimingBlockedException("Connect the simulator first."); }
                    if (IsSimulationClockRunning != operation.Enabled) { ToggleSimulationClock(); }
                    break;
                case TimingAction.Pulse:
                    await PulseFromClientAsync(operation, timing, ct);
                    break;
                default:
                    await timing.SetPositionFromClientAsync(operation, stamp, ct);
                    if (operation.Action == TimingAction.Follow) { FollowTimingOrder = operation.Enabled!.Value; }
                    break;
            }
            RefreshTiming();
        });
    }

    private CaptureSettings? SavedCaptureSettings()
    {
        CheckDeviceEditors();
        var saved = timingPreferencesStore?.Load();
        if (!TimingPreferencesStore.Matches(saved, Views.TimingSettings._savedTimingPreferences)) { throw new SeriesConflictException(); }
        return saved is null ? null : new(saved) { SavedCredentialsOnly = true };
    }

    private async Task StartFromClientAsync(StartListRevision list, CaptureSettings? settings, bool required)
    {
        _timingRetryAt = long.MaxValue;
        if (settings is null)
        {
            if (required) { throw new TimingBlockedException("Save the timing devices in Settings first."); }
            SetTimingProblem("Choose and save the timing devices in Settings.");
            return;
        }
        CaptureStart result;
        try
        {
            result = await Capture.StartAsync(list.Id, workspace.Timing?.LastCaptureOptions?.DeviceDate ?? list.Plan.Competition.Date,
                settings, FollowTimingOrder);
        }
        catch (DomainValidationException ex) when (!required)
        {
            // Opening succeeded. As in the operator view, report why the clock cannot start here.
            SetTimingProblem(ex.Message);
            RefreshTiming();
            return;
        }
        SetTimingProblem(result.Problem, result.CanSetAside);
        if (!result.Started && required) { throw new TimingBlockedException("Timing could not start. Check the devices in OpenSkiTime."); }
        ConfigureTimingCheckpoints();
        RefreshTiming();
    }

    private async Task PulseFromClientAsync(TimingOperation operation, TimingWorkspace timing, CancellationToken ct)
    {
        var clock = Capture.RoleStatus(operation.Role);
        if (!clock.Receiving || clock.StorageFault || clock.SwitchPending || clock.ActualRun != operation.ListId)
        { throw new TimingBlockedException("Connect the simulator to the selected run and wait for storage."); }
        var role = operation.Role switch
        {
            CaptureRole.B => AuxiliaryTimingRole.B,
            CaptureRole.HandStart => AuxiliaryTimingRole.HandStart,
            CaptureRole.HandFinish => AuxiliaryTimingRole.HandFinish,
            _ => (AuxiliaryTimingRole?)null
        };
        var options = role is null ? timing.ActiveCaptureOptions : workspace.Auxiliary?.State(role.Value).AllOptions;
        var simulator = role switch
        {
            null => _simulator,
            AuxiliaryTimingRole.B => _backupSimulator,
            _ => _handSimulators.GetValueOrDefault(role.Value)
        };
        var channel = options?.FirstOrDefault(x => x.Device == TimingSourceTypes.SimulatorLabel)?.Channel(operation.Position!.Value);
        if (simulator is null || channel is null) { throw new TimingBlockedException("This position is not assigned to a simulator."); }
        try { await simulator.PulseAndSaveAsync(channel.Value, operation.TimeTicks!.Value, ct); }
        catch (System.Threading.Channels.ChannelClosedException) { throw new TimingBlockedException("The simulator has stopped."); }
    }
}
