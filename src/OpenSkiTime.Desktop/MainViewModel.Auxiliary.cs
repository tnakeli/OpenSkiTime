using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

// Live B Clock: an optional, independent auxiliary capture that follows the active A run.
// Strict isolation: B work runs detached from A connect, capture and run switching. Every B failure is caught and shown
// as B Clock status only. B observations go to the auxiliary tables and the read-only comparison, never to A timing.
public sealed partial class MainViewModel
{
    private int _backupClockGeneration;
    private Task _backupClockTask = Task.CompletedTask;
    private bool _backupClockExpected;
    private bool _backupClockConnecting;
    private string _backupClockError = "";
    private string _backupRunSwitchMessage = "";
    private bool _backupRunSwitchFailed;
    private DateOnly _backupClockDate;
    private DateTimeOffset? _backupClockSince;
    private BackupMonitorSnapshot? _backupComparison;
    [ObservableProperty] private string _backupClockStatusText = "B Clock · not configured";
    [ObservableProperty] private BackupClockHealth _backupClockHealth = BackupClockHealth.NotConfigured;
    [ObservableProperty] private bool _isBackupClockActive;
    public bool HasBackupClockProblem => BackupClockHealth is BackupClockHealth.MissingSignal
        or BackupClockHealth.TimeDifferenceWarning or BackupClockHealth.DeviceUnavailable;
    public bool CanRetryBackupClock => IsTimingConnected && _backupClockExpected;
    internal Task BackupClockTask => _backupClockTask;
    partial void OnBackupClockHealthChanged(BackupClockHealth value)
    { OnPropertyChanged(nameof(HasBackupClockProblem)); OnPropertyChanged(nameof(CanIgnoreBackupWarning)); OnPropertyChanged(nameof(HasBackupDeviceProblem)); }
    // Only an unavailable device or storage fault is retried; a missing signal or a time difference is ignored instead.
    public bool HasBackupDeviceProblem => BackupClockHealth == BackupClockHealth.DeviceUnavailable;

    // Called after A has started capturing. Never throws and never awaits B.
    private void StartBackupClock(DateOnly date, DateTimeOffset? since)
    {
        var generation = ++_backupClockGeneration;
        _backupClockError = ""; _backupRunSwitchMessage = ""; _backupRunSwitchFailed = false;
        _backupClockDate = date; _backupClockSince = since;
        TimingRoleConfiguration? configuration = null;
        try
        {
            if (BackupTimingRoles.Count != 0)
            {
                // Hand clock settings, valid or not, never keep the B Clock from starting.
                var candidate = CurrentTimingConfiguration().WithoutHandClocks();
                candidate.Validate();
                since ??= Clock.GetUtcNow();
                configuration = candidate;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { _backupClockError = "settings: " + ex.Message; }
        _backupClockExpected = BackupTimingRoles.Count != 0;
        if (configuration is null) { RefreshBackupClockStatus(); return; }
        _backupClockConnecting = true;
        RefreshBackupClockStatus();
        try { AddBackupDevices(configuration.BackupCapture(date, since).Select(x => x.Options)); }
        catch (DomainValidationException) { /* reported when B connects */ }
        var previous = _backupClockTask;
        _backupClockTask = ConnectBackupClockAsync(previous, generation, configuration, date, since);
    }

    private async Task ConnectBackupClockAsync(Task previous, int generation, TimingRoleConfiguration configuration,
        DateOnly date, DateTimeOffset? since)
    {
        // Yield first so the A connect path completes before any B work starts.
        await Task.Yield();
        var sources = new List<ITimingSource>();
        var error = "";
        try
        {
            try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* earlier B errors were already reported */ }
            if (generation != _backupClockGeneration || workspace.Auxiliary is not { } auxiliary
                || workspace.Timing is not { IsActive: true, ListId: { } listId }) { return; }
            if (auxiliary.State(AuxiliaryTimingRole.B).IsActive) { await auxiliary.StopAsync(AuxiliaryTimingRole.B); }
            // One live auxiliary session per B device connection (B Start and B Finish may be different devices).
            var devices = configuration.BackupCapture(date, since, workspace.Environment.NewId().ToString("N"));
            foreach (var device in devices) { ValidateAuxiliaryTimingEndpoint(device.Options, AuxiliaryTimingRole.B); }
            var inputs = new List<TimingSourceInput>();
            foreach (var device in devices)
            {
                var created = TimingSourceFactory.Create(device.Connection, device.Options, _timingHttp, AlgePassword, TimyName, () => _backupSimulator = new(), live: true);
                sources.Add(created); inputs.Add(new(created, device.Options with { RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting }));
            }
            if (generation != _backupClockGeneration) { return; }
            await auxiliary.StartAsync(listId, AuxiliaryTimingRole.B, inputs, TimingOperator, live: true);
            sources.Clear(); // owned by the auxiliary capture from here on
            if (generation != _backupClockGeneration || workspace.Timing?.IsActive != true)
            { await auxiliary.StopAsync(AuxiliaryTimingRole.B); return; }
            if (workspace.Timing?.ListId is { } current && current != listId) { QueueLiveBackupRunSwitch(auxiliary, current); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = "connect failed: " + ex.Message; }
        finally
        {
            foreach (var unused in sources)
            {
                try { await unused.DisposeAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* the unused B source failed to close; A is unaffected */ }
            }
            if (generation == _backupClockGeneration)
            {
                _backupClockConnecting = false;
                if (error.Length != 0) { _backupClockError = error; }
                RefreshBackupClockStatus();
            }
        }
    }

    // Stops B after A disconnects. Detached so a slow B source cannot hold the A disconnect.
    private void StopBackupClock()
    {
        _backupClockGeneration++;
        _backupClockExpected = false; _backupClockConnecting = false; _backupClockError = "";
        _backupRunSwitchMessage = ""; _backupRunSwitchFailed = false;
        AddBackupDevices(workspace.Auxiliary?.State(AuxiliaryTimingRole.B).AllOptions ?? []);
        var previous = _backupClockTask;
        _backupClockTask = StopBackupClockAsync(previous, _backupClockGeneration);
        RefreshBackupClockStatus();
    }

    private async Task StopBackupClockAsync(Task previous, int generation)
    {
        try
        {
            try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
            if (workspace.Auxiliary is { } auxiliary && auxiliary.State(AuxiliaryTimingRole.B).IsActive)
            { await auxiliary.StopAsync(AuxiliaryTimingRole.B); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (generation == _backupClockGeneration) { _backupClockError = "disconnect failed: " + ex.Message; } }
        if (generation == _backupClockGeneration) { RefreshBackupClockStatus(); }
    }

    private async Task EndBackupClockForCloseAsync()
    {
        _backupClockGeneration++;
        try { await _backupClockTask; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* close continues with StopAllAsync */ }
    }

    [RelayCommand]
    private void RetryBackupClock()
    {
        if (!CanRetryBackupClock) { return; }
        var state = workspace.Auxiliary?.State(AuxiliaryTimingRole.B);
        if (state is { IsActive: true } && !string.IsNullOrWhiteSpace(state.Fault))
        {
            // A connected B with a storage fault keeps its raw input queued; retry storage instead of reconnecting.
            workspace.Auxiliary!.RetryStorage(AuxiliaryTimingRole.B);
            RefreshBackupClockStatus();
            return;
        }
        StartBackupClock(_backupClockDate, _backupClockSince);
        SetStatus("Reconnecting B Clock. A timing continues unchanged.");
    }

    private void ResetBackupClock()
    {
        _backupClockGeneration++;
        _backupClockExpected = false; _backupClockConnecting = false; _backupClockError = "";
        _backupRunSwitchMessage = ""; _backupRunSwitchFailed = false; _backupComparison = null;
        RefreshBackupClockStatus();
    }

    private void RefreshBackupClockStatus()
    {
        var state = workspace.Auxiliary?.State(AuxiliaryTimingRole.B);
        IsBackupClockActive = state is { IsActive: true, Live: true };
        BackupClockStatus status;
        if (!IsTimingConnected || !_backupClockExpected)
        {
            status = IsTimingConnected || BackupTimingRoles.Count == 0
                ? BackupClockStatus.Evaluate(false, false, null, null)
                : new(BackupClockHealth.NotConfigured, "B Clock · starts with timing");
        }
        else if (_backupClockConnecting && !IsBackupClockActive) { status = new(BackupClockHealth.WaitingForB, "B Clock · connecting…"); }
        else
        {
            var fault = !string.IsNullOrWhiteSpace(state?.Fault) ? state!.Fault
                : _backupClockError.Length != 0 ? _backupClockError
                : _backupRunSwitchFailed ? _backupRunSwitchMessage : null;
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

    private void QueueLiveBackupRunSwitch(AuxiliaryTimingWorkspace auxiliary, Guid listId)
    {
        _backupRunSwitchMessage = "B is changing runs. Backup comparison is unavailable until the new run is connected.";
        _backupRunSwitchFailed = false;
        // The helper catches its own failures. Optional backup storage or a fragmented B message must never hold up A.
        _ = SwitchLiveBackupRunAsync(auxiliary, listId);
    }

    private async Task SwitchLiveBackupRunAsync(AuxiliaryTimingWorkspace auxiliary, Guid listId)
    {
        string error = "";
        try { await auxiliary.SwitchRunAsync(AuxiliaryTimingRole.B, listId); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { error = "B did not change runs. Check the B Clock connection: " + ex.Message; }
        if (!ReferenceEquals(workspace.Auxiliary, auxiliary) || workspace.Timing?.ListId != listId) { return; }
        _backupRunSwitchMessage = error; _backupRunSwitchFailed = error.Length != 0;
        RefreshBackupMonitor();
    }

    private void ValidateAuthoritativeTimingEndpoint(CaptureOptions options)
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in Enum.GetValues<AuxiliaryTimingRole>())
        {
            var state = auxiliary.State(role);
            if (state.IsActive && state.AllOptions.Any(active => SameLocalTimingEndpoint(options, active)))
            { throw new DomainValidationException($"The selected device is already connected as {role}. Choose a different physical device with its own port or device ID."); }
        }
    }

    private void ValidateAuxiliaryTimingEndpoint(CaptureOptions options, AuxiliaryTimingRole role)
    {
        if (workspace.Timing is { IsActive: true } timing && timing.ActiveCaptureOptions.Any(activeA => SameLocalTimingEndpoint(options, activeA)))
        { throw new DomainValidationException("The selected device is already connected as A. Choose a different physical device with its own port or device ID."); }
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var other in Enum.GetValues<AuxiliaryTimingRole>().Where(x => x != role))
        {
            var state = auxiliary.State(other);
            // The hand clocks may share a device. Only a COM port cannot be opened twice.
            var shares = role != AuxiliaryTimingRole.B && other != AuxiliaryTimingRole.B && !IsSerial(options);
            if (!shares && state.IsActive && state.AllOptions.Any(active => SameLocalTimingEndpoint(options, active)))
            { throw new DomainValidationException($"The selected device is already connected as {other}. Disconnect that role before reusing its device."); }
        }
    }

    internal static bool SameLocalTimingEndpoint(CaptureOptions left, CaptureOptions right)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        var leftUsb = left.Device.Contains("Timy", StringComparison.Ordinal) && left.Device.Contains("USB", StringComparison.Ordinal);
        var rightUsb = right.Device.Contains("Timy", StringComparison.Ordinal) && right.Device.Contains("USB", StringComparison.Ordinal);
        if (leftUsb && rightUsb)
        {
            var leftId = left.Endpoint.Replace("Timy USB", "", StringComparison.Ordinal).Trim();
            var rightId = right.Endpoint.Replace("Timy USB", "", StringComparison.Ordinal).Trim();
            return TimyUsbIdentity.MayBeSame(leftId, rightId);
        }
        if (left.Device.Contains("ALGE Results", StringComparison.Ordinal) && right.Device.Contains("ALGE Results", StringComparison.Ordinal))
        {
            static IEnumerable<string> Devices(CaptureOptions o) => (o.Routes is { } routes ? routes.Select(x => x.DeviceId?.Trim())
                : new[] { o.StartDeviceId?.Trim(), o.FinishDeviceId?.Trim() }).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!);
            return Devices(left).Intersect(Devices(right), StringComparer.Ordinal).Any();
        }
        return IsSerial(left) && IsSerial(right) && string.Equals(left.Endpoint.Trim(), right.Endpoint.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSerial(CaptureOptions options) => options.Device.Contains("serial", StringComparison.OrdinalIgnoreCase);
}
