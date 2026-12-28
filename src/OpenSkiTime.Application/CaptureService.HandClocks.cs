using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public enum HandClockRetry { Storage, Closing, Reconnecting }

public sealed partial class CaptureService
{
    private static readonly AuxiliaryTimingRole[] s_handRoles = [AuxiliaryTimingRole.HandStart, AuxiliaryTimingRole.HandFinish];
    private volatile int _handClockGeneration;
    private volatile Task _handClockTask = Task.CompletedTask;
    private volatile bool _handClockExpected;
    private readonly HashSet<AuxiliaryTimingRole> _handClockConnecting = [];
    private readonly HashSet<AuxiliaryTimingRole> _configuredHands = [];
    private readonly Dictionary<AuxiliaryTimingRole, string> _handClockErrors = [];
    private readonly List<CaptureOptions> _handDevices = [];
    private DateOnly _handClockDate;
    private DateTimeOffset? _handClockSince;

    public Task HandClockTask => _handClockTask;
    public bool HandClockExpected => _handClockExpected;
    public bool HandClockConnecting(AuxiliaryTimingRole role) { lock (_clockStatus) { return _handClockConnecting.Contains(role); } }
    public string? HandClockError(AuxiliaryTimingRole role) { lock (_clockStatus) { return _handClockErrors.GetValueOrDefault(role); } }
    public event Action? HandStatusChanged;
    public event Action<AuxiliaryTimingRole>? HandClosed;

    private static AuxiliaryTimingRole HandRole(TimingRole role) => role.Kind == TimingRoleKind.HandFinish
        ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart;

    // Called after A has started capturing. Never throws and never awaits the hand clocks.
    private void StartHandClocks(CaptureSettings settings, DateOnly date, DateTimeOffset? since)
    {
        _handClockDate = date; _handClockSince = since;
        var configuration = settings.Configuration;
        int generation;
        lock (_clockStatus)
        {
            generation = ++_handClockGeneration;
            _handClockErrors.Clear(); _handClockConnecting.Clear();
            foreach (var (role, error) in settings.Errors.Where(x => x.Key.IsHand))
            { _handClockErrors[HandRole(role)] = "settings: " + error; }
            _configuredHands.Clear();
            _configuredHands.UnionWith(configuration.HandClocks.Select(x => HandRole(x.Role)));
            _configuredHands.UnionWith(_handClockErrors.Keys);
            _handClockExpected = _configuredHands.Count != 0;
        }
        if (!_handClockExpected) { HandStatusChanged?.Invoke(); return; }
        since ??= clock.GetUtcNow();
        var devices = new List<(AuxiliaryTimingRole Role, TimingCaptureSource Source)>();
        foreach (var role in configuration.HandClocks.Select(x => HandRole(x.Role)))
        {
            try
            {
                var device = HandCapture(configuration, role, date, since, workspace.Environment.NewId().ToString("N"));
                devices.Add((role, device with { SavedCredentialsOnly = settings.SavedCredentialsOnly }));
            }
            catch (DomainValidationException ex) { lock (_clockStatus) { _handClockErrors[role] = "settings: " + ex.Message; } }
        }
        lock (_clockStatus) { foreach (var device in devices) { _handClockConnecting.Add(device.Role); } }
        AddHandDevices(devices.Select(x => x.Source.Options));
        var previous = _handClockTask;
        _handClockTask = ConnectHandClocksAsync(previous, generation, devices);
        HandStatusChanged?.Invoke();
    }

    private async Task ConnectHandClocksAsync(Task previous, int generation, IReadOnlyList<(AuxiliaryTimingRole Role, TimingCaptureSource Source)> devices)
    {
        // Yield first so the A connect path completes before any hand clock work starts.
        await Task.Yield();
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* earlier hand clock errors were already reported */ }
        try
        {
            foreach (var (role, device) in devices)
            {
                if (generation != _handClockGeneration || !Connected || !workspace.Session.TimingVisible) { break; }
                await ConnectHandClockAsync(generation, role, device);
            }
        }
        finally
        {
            // Leaving the view during the first connection cancels the rest of the batch.
            bool changed;
            lock (_clockStatus)
            {
                changed = generation == _handClockGeneration && _handClockConnecting.Count != 0;
                if (changed) { _handClockConnecting.Clear(); }
            }
            if (changed) { HandStatusChanged?.Invoke(); }
        }
    }

    private async Task ConnectHandClockAsync(int generation, AuxiliaryTimingRole role, TimingCaptureSource device)
    {
        ITimingSource? source = null;
        var error = "";
        try
        {
            if (generation != _handClockGeneration || workspace.Auxiliary is not { } auxiliary
                || workspace.Timing is not { IsActive: true, ListId: { } listId }) { return; }
            if (auxiliary.State(role).IsActive) { await auxiliary.StopAsync(role); }
            if (generation != _handClockGeneration || !Connected || !workspace.Session.TimingVisible) { return; }
            ValidateAuxiliaryTimingEndpoint(device.Options, role);
            source = openSource(device, role);
            if (generation != _handClockGeneration || !Connected || !workspace.Session.TimingVisible) { return; }
            await auxiliary.StartAsync(listId, role, [new TimingSourceInput(source, device.Options with { RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting })], workspace.Session.Operator, live: true);
            source = null; // owned by the auxiliary capture from here on
            if (generation != _handClockGeneration || !Connected || !workspace.Session.TimingVisible) { await auxiliary.StopAsync(role); return; }
            if (workspace.Timing?.ListId != listId) { QueueLiveHandRunSwitch(auxiliary, role, generation); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = "connect failed: " + ex.Message; }
        finally
        {
            if (source is not null)
            {
                try { await source.DisposeAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* the unused hand clock source failed to close; A is unaffected */ }
            }
            lock (_clockStatus)
            {
                if (generation == _handClockGeneration)
                {
                    _handClockConnecting.Remove(role);
                    if (error.Length != 0) { _handClockErrors[role] = error; }
                }
            }
            if (generation == _handClockGeneration) { HandStatusChanged?.Invoke(); }
        }
    }

    // Stops the hand clocks after A disconnects. Detached so a slow hand clock cannot hold the A disconnect. Both sources
    // stop receiving at once (RequestAuxiliaryStops); only their drains are waited for here, one after the other.
    private void StopHandClocks()
    {
        ClearHandStatus();
        foreach (var role in s_handRoles) { workspace.Auxiliary?.RequestStop(role); }
        AddHandDevices(s_handRoles.SelectMany(x => workspace.Auxiliary?.State(x).AllOptions ?? []));
        var previous = _handClockTask;
        _handClockTask = StopHandClocksAsync(previous, _handClockGeneration, workspace.Auxiliary);
        HandStatusChanged?.Invoke();
    }

    // Leaving Timing: every auxiliary source stops receiving before any of them is drained, so a slow drain of one never
    // lets another keep recording against the run that was left.
    private void RequestAuxiliaryStops()
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in Enum.GetValues<AuxiliaryTimingRole>()) { auxiliary.RequestStop(role); }
    }

    private async Task StopHandClocksAsync(Task previous, int generation, AuxiliaryTimingWorkspace? auxiliary)
    {
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
        foreach (var role in s_handRoles)
        {
            try
            {
                if (auxiliary?.State(role).IsActive == true) { await auxiliary.StopAsync(role); }
                if (generation == _handClockGeneration && auxiliary?.State(role).IsActive != true) { HandClosed?.Invoke(role); }
            }
            // Kept also when timing is not restarted: unsaved input stays visible and retryable (RefreshHandClockStatus).
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (_clockStatus)
                {
                    if (generation == _handClockGeneration) { _handClockErrors[role] = "disconnect failed: " + ex.Message; }
                }
            }
        }
        if (generation == _handClockGeneration) { HandStatusChanged?.Invoke(); }
    }

    private void ClearHandStatus()
    {
        lock (_clockStatus)
        {
            _handClockGeneration++;
            _handClockExpected = false; _handClockConnecting.Clear(); _handClockErrors.Clear(); _configuredHands.Clear();
        }
    }

    // Called before hand clock work is added to the chain. Devices of finished work are forgotten.
    private void AddHandDevices(IEnumerable<CaptureOptions> devices)
    {
        if (_handClockTask.IsCompleted) { _handDevices.Clear(); }
        _handDevices.AddRange(devices);
    }

    public HandClockRetry RetryHandClock(Func<CaptureSettings> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var faulted = s_handRoles.Where(x => workspace.Auxiliary?.State(x) is { IsActive: true } state && !string.IsNullOrWhiteSpace(state.Fault)).ToArray();
        if (faulted.Length != 0)
        {
            // A hand clock with a storage fault keeps its raw input queued; retry storage instead of reconnecting.
            foreach (var role in faulted) { workspace.Auxiliary!.RetryStorage(role); }
            // A run change refused during the fault is made now; the queued input stays with its own run.
            if (Connected && _handClockExpected) { QueueLiveHandRunSwitches(); }
            HandStatusChanged?.Invoke();
            return HandClockRetry.Storage;
        }
        if (!Connected || !_handClockExpected)
        {
            // Timing has stopped: finish closing the hand clocks that are still open.
            StopHandClocks();
            return HandClockRetry.Closing;
        }
        StartHandClocks(configuration(), _handClockDate, _handClockSince);
        return HandClockRetry.Reconnecting;
    }

    public void ResetHandClocks()
    {
        ClearHandStatus();
        HandStatusChanged?.Invoke();
    }

    // Follows the active A run. Switches of one hand clock run one at a time and each reconciles with the run A shows when
    // it ends, so a switch held back by an incomplete device message never leaves the hand clock on a run A has left.
    private void QueueLiveHandRunSwitches()
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in s_handRoles.Where(x => auxiliary.State(x) is { IsActive: true, Live: true }))
        { QueueLiveHandRunSwitch(auxiliary, role, _handClockGeneration); }
    }

    private void QueueLiveHandRunSwitch(AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role, int generation)
    {
        // The helper catches its own failures. A fragmented hand clock message must never hold up A.
        QueueRunSwitch(role, () => SwitchLiveHandRunAsync(generation, auxiliary, role));
    }

    private async Task SwitchLiveHandRunAsync(int generation, AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role)
    {
        var error = "";
        // Each pass moves the hand clock to the run A shows now; a run change during a pass is followed by the next one.
        for (var pass = 0; pass < 10; pass++)
        {
            if (generation != _handClockGeneration || !ReferenceEquals(workspace.Auxiliary, auxiliary) || workspace.Timing is not { IsActive: true, ListId: { } target }) { return; }
            var state = auxiliary.State(role);
            if (state is not { IsActive: true, Live: true } || state.ListId == target) { error = ""; break; }
            try { await auxiliary.SwitchRunAsync(role, target); error = ""; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { error = $"did not change runs. Check the hand clock connection: {ex.Message}"; break; }
        }
        if (!ReferenceEquals(workspace.Auxiliary, auxiliary)) { return; }
        lock (_clockStatus)
        {
            if (generation != _handClockGeneration) { return; }
            if (error.Length != 0) { _handClockErrors[role] = error; }
            else if (_handClockErrors.TryGetValue(role, out var old) && old.StartsWith("did not change runs", StringComparison.Ordinal)) { _handClockErrors.Remove(role); }
        }
        HandStatusChanged?.Invoke();
    }
}
