using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public sealed partial class CaptureService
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
    private readonly List<CaptureOptions> _backupDevices = [];

    public Task BackupClockTask => _backupClockTask;
    public bool BackupClockExpected => _backupClockExpected;
    public bool BackupClockConnecting => _backupClockConnecting;
    public string BackupClockError => _backupClockError;
    public string BackupRunSwitchMessage => _backupRunSwitchMessage;
    public bool BackupRunSwitchFailed => _backupRunSwitchFailed;
    public event Action? BackupStatusChanged;
    public event Action? BackupRunChanged;

    // Called before B work is added to the chain. Devices of finished work are forgotten.
    private void AddBackupDevices(IEnumerable<CaptureOptions> devices)
    {
        if (_backupClockTask.IsCompleted) { _backupDevices.Clear(); }
        _backupDevices.AddRange(devices);
    }

    // Called after A has started capturing. Never throws and never awaits B.
    private void StartBackupClock(CaptureSettings settings, DateOnly date, DateTimeOffset? since)
    {
        var generation = ++_backupClockGeneration;
        _backupClockError = ""; _backupRunSwitchMessage = ""; _backupRunSwitchFailed = false;
        _backupClockDate = date; _backupClockSince = since;
        TimingRoleConfiguration? configuration = null;
        try
        {
            var error = settings.Errors.FirstOrDefault(x => x.Key.IsBackup).Value;
            if (error is not null) { throw new DomainValidationException(error); }
            if (settings.Configuration.HasBackupClock)
            {
                // Hand clock settings, valid or not, never keep the B Clock from starting.
                var candidate = settings.Configuration.WithoutHandClocks();
                candidate.Validate();
                since ??= clock.GetUtcNow();
                configuration = candidate;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { _backupClockError = "settings: " + ex.Message; }
        _backupClockExpected = settings.Configuration.HasBackupClock || _backupClockError.Length != 0;
        if (configuration is null) { BackupStatusChanged?.Invoke(); return; }
        _backupClockConnecting = true;
        BackupStatusChanged?.Invoke();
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
            if (generation != _backupClockGeneration || !Connected || !workspace.Session.TimingVisible) { return; }
            // One live auxiliary session per B device connection (B Start and B Finish may be different devices).
            var devices = configuration.BackupCapture(date, since, workspace.Environment.NewId().ToString("N"));
            foreach (var device in devices) { ValidateAuxiliaryTimingEndpoint(device.Options, AuxiliaryTimingRole.B); }
            var inputs = new List<TimingSourceInput>();
            foreach (var device in devices)
            {
                var created = openSource(device, AuxiliaryTimingRole.B);
                sources.Add(created); inputs.Add(new(created, device.Options with { RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting }));
            }
            if (generation != _backupClockGeneration) { return; }
            await auxiliary.StartAsync(listId, AuxiliaryTimingRole.B, inputs, workspace.Session.Operator, live: true);
            sources.Clear(); // owned by the auxiliary capture from here on
            if (generation != _backupClockGeneration || !Connected || !workspace.Session.TimingVisible)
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
                BackupStatusChanged?.Invoke();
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
        BackupStatusChanged?.Invoke();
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
        if (generation == _backupClockGeneration) { BackupStatusChanged?.Invoke(); }
    }

    private async Task EndBackupClockForCloseAsync()
    {
        _backupClockGeneration++;
        try { await _backupClockTask; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* close continues with StopAllAsync */ }
    }

    public bool RetryBackupClock(Func<CaptureSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Connected || !_backupClockExpected) { return false; }
        var state = workspace.Auxiliary?.State(AuxiliaryTimingRole.B);
        if (state is { IsActive: true } && !string.IsNullOrWhiteSpace(state.Fault))
        {
            // A connected B with a storage fault keeps its raw input queued; retry storage instead of reconnecting.
            workspace.Auxiliary!.RetryStorage(AuxiliaryTimingRole.B);
            BackupStatusChanged?.Invoke();
            return false;
        }
        StartBackupClock(settings(), _backupClockDate, _backupClockSince);
        return true;
    }

    public void ResetBackupClock()
    {
        _backupClockGeneration++;
        _backupClockExpected = false; _backupClockConnecting = false; _backupClockError = "";
        _backupRunSwitchMessage = ""; _backupRunSwitchFailed = false;
        BackupStatusChanged?.Invoke();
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
        BackupRunChanged?.Invoke();
    }
}
