using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public enum CaptureRole { A, B, HandStart, HandFinish }

/// <summary>Operational state only. Device diagnostics and connection settings stay on the desktop.</summary>
public sealed record CaptureRoleStatus(CaptureRole Role, Guid? DesiredRun, Guid? ActualRun, bool SwitchPending,
    bool Receiving, bool Connecting, bool Stopping, int Pending, bool StorageFault, bool Fault, bool Ended)
{
    public string State => StorageFault ? "storageFault" : Stopping ? "stopping" : Connecting ? "connecting"
        : Fault ? "fault" : Receiving ? "receiving" : "disconnected";
    // Retry can finish closing the old session after a failed restart. The role is still
    // expected on A's run even though it no longer has a session or an active fault.
    internal bool CanReconnect => !Receiving && !Connecting && !Stopping && !StorageFault && !SwitchPending &&
        (Ended || Fault || Role != CaptureRole.A && DesiredRun is not null && ActualRun is null);
    public string? Recovery => StorageFault ? "retryStorage" : Connecting || Stopping ? null :
        CanReconnect ? "reconnect" : Fault && Receiving ? "restart" : null;
}

public sealed partial class CaptureService
{
    private volatile bool _primaryConnecting;
    private Guid? _desiredRun;

    private static AuxiliaryTimingRole SupportingRole(CaptureRole role) => role switch
    {
        CaptureRole.B => AuxiliaryTimingRole.B,
        CaptureRole.HandStart => AuxiliaryTimingRole.HandStart,
        CaptureRole.HandFinish => AuxiliaryTimingRole.HandFinish,
        _ => throw new DomainValidationException("Choose a supporting clock.")
    };

    public CaptureRoleStatus RoleStatus(CaptureRole role)
    {
        var timing = workspace.Timing;
        var active = timing?.IsActive == true;
        var selected = timing?.ListId;
        if (role == CaptureRole.A)
        {
            Guid? desired;
            lock (_clockStatus) { desired = _desiredRun; }
            var receiving = timing?.IsReceiving == true;
            var stopping = timing?.IsStopping == true;
            var fault = timing?.Fault is not null;
            return new(role, desired ?? (workspace.Session.TimingVisible ? selected : null), active ? selected : null,
                desired is not null, receiving, _primaryConnecting, stopping, timing?.Pending ?? 0, fault, fault,
                active && !receiving && !stopping);
        }

        var clockRole = SupportingRole(role);
        var state = workspace.Auxiliary?.State(clockRole);
        var backup = role == CaptureRole.B;
        lock (_clockStatus)
        {
            var expected = backup ? _backupClockExpected : _configuredHands.Contains(clockRole);
            var connecting = backup ? _backupClockConnecting : _handClockConnecting.Contains(clockRole);
            var switching = _runSwitches.GetValueOrDefault(clockRole) is { IsCompleted: false };
            var fault = backup ? _backupClockError.Length != 0 || _backupRunSwitchFailed : _handClockErrors.ContainsKey(clockRole);
            return new(role, expected && active ? selected : null, state?.IsActive == true ? state.ListId : null,
                switching, state?.IsReceiving == true, connecting, state?.IsStopping == true, state?.Pending ?? 0,
                state?.Fault is not null, state?.Fault is not null || fault,
                state is { IsActive: true, IsReceiving: false, IsStopping: false });
        }
    }

    // Storage recovery must not depend on the presence of A, or on opening a device or loading credentials.
    public async Task RetryStorageAsync(CaptureRole role)
    {
        if (role == CaptureRole.A)
        {
            if (workspace.Timing is not { Fault: not null } timing) { return; }
            timing.RetryStorage();
            if (timing.IsStopping) { await timing.StopAsync(); }
            return;
        }
        var clockRole = SupportingRole(role);
        if (workspace.Auxiliary is not { } auxiliary || auxiliary.State(clockRole) is not { Fault: not null } state) { return; }
        auxiliary.RetryStorage(clockRole);
        if (state.IsStopping)
        {
            await auxiliary.StopAsync(clockRole);
            lock (_clockStatus)
            {
                if (clockRole == AuxiliaryTimingRole.B && !_backupClockExpected) { _backupClockError = ""; }
                else if (!_handClockExpected) { _handClockErrors.Remove(clockRole); }
            }
        }
        else if (Connected && state.Live && workspace.Timing?.ListId is { } target && target != state.ListId)
        {
            if (clockRole == AuxiliaryTimingRole.B) { QueueLiveBackupRunSwitch(auxiliary, target); }
            else { QueueLiveHandRunSwitch(auxiliary, clockRole, _handClockGeneration); }
        }
        if (clockRole == AuxiliaryTimingRole.B) { BackupStatusChanged?.Invoke(); }
        else { HandStatusChanged?.Invoke(); }
    }

    public async Task ReconnectFromClientAsync(CaptureRole role, bool restart, CaptureSettings settings, DateOnly date,
        bool followOrder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings = settings with { SavedCredentialsOnly = true };
        var timing = VisibleTiming();
        if (timing.ListId is not { } list || !Connected || _primaryConnecting)
        { throw new TimingBlockedException("Start timing for the selected run first."); }
        var status = RoleStatus(role);
        if (status.SwitchPending || status.Connecting || status.Stopping || status.StorageFault)
        { throw new TimingBlockedException("The selected clock is busy or needs storage recovery."); }
        if (restart != status.Receiving)
        { throw new TimingBlockedException(restart ? "This clock is not receiving. Use reconnect." : "This clock is still receiving. Use restart."); }
        if (role == CaptureRole.A)
        {
            _ = Primary(settings.Configuration);
            if (restart) { await timing.StopFromClientAsync(ct); }
            else { await timing.StopAsync(); } // Every reader already ended. Only the journal remains to be drained.
            CheckRun(timing, list);
            var result = await StartPrimaryAsync(list, date, settings, followOrder, startSupportingClocks: false);
            if (!result.Started) { throw new TimingBlockedException("Timing did not restart. Check the devices in OpenSkiTime."); }
            return;
        }

        var clockRole = SupportingRole(role);
        var auxiliary = workspace.Auxiliary ?? throw new TimingBlockedException("Supporting clocks are unavailable.");
        var state = auxiliary.State(clockRole);
        if (state is { IsActive: true, Live: false } || !restart && !status.CanReconnect)
        { throw new TimingBlockedException("Only a disconnected live clock can be reconnected."); }
        var backup = role == CaptureRole.B;
        if (!(backup ? _backupClockTask : _handClockTask).IsCompleted)
        { throw new TimingBlockedException("Wait for the current connection to finish."); }
        TimingCaptureSource? device = null;
        if (backup)
        {
            var configuration = settings.Configuration.WithoutHandClocks();
            configuration.Validate();
            if (!configuration.HasBackupClock) { throw new DomainValidationException("Configure the B Clock first."); }
        }
        else { device = HandCapture(settings.Configuration, clockRole, date, _handClockSince, workspace.Environment.NewId().ToString("N")); }
        if (restart)
        {
            await timing.AtClientBoundaryAsync(() =>
            {
                if (auxiliary.State(clockRole).SessionId != state.SessionId) { throw new SeriesConflictException(); }
                auxiliary.RequestStop(clockRole);
                return Task.CompletedTask;
            }, ct);
        }
        if (state.IsActive) { await auxiliary.StopAsync(clockRole); }
        CheckRun(timing, list);
        if (!Connected) { throw new SeriesConflictException(); }
        if (backup)
        {
            StartBackupClock(settings, date, _backupClockSince);
            await _backupClockTask;
        }
        else
        {
            lock (_clockStatus)
            {
                _handClockConnecting.Add(clockRole);
                _handClockErrors.Remove(clockRole);
            }
            AddHandDevices([device!.Options]);
            _handClockTask = ConnectHandClocksAsync(_handClockTask, _handClockGeneration, [(clockRole, device with { SavedCredentialsOnly = true })]);
            HandStatusChanged?.Invoke();
            await _handClockTask;
        }
        if (!auxiliary.State(clockRole).IsActive)
        { throw new TimingBlockedException("The clock did not connect. Check the device in OpenSkiTime."); }
    }
}
