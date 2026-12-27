using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed record HandTimingDisplayRow(string Bib, string Point, string A, string Hand, string Difference, string Check)
{
    // Sort keys of the shown bib and difference: numeric order ("—" sorts first).
    public int? BibValue => int.TryParse(Bib, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    public decimal? DifferenceValue => decimal.TryParse(Difference, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
}

// Live hand clocks: optional Hand Start and Hand Finish devices that are recorded while Timing is open, like the B Clock.
// Their impulses are saved raw as auxiliary evidence (roles HandStart / HandFinish) for the timing report and shown
// read-only beside A. They never reach A timing, results or live publishing. Every failure is shown as hand clock status.
public sealed partial class MainViewModel
{
    private static readonly AuxiliaryTimingRole[] s_handRoles = [AuxiliaryTimingRole.HandStart, AuxiliaryTimingRole.HandFinish];
    private int _handClockGeneration;
    private Task _handClockTask = Task.CompletedTask;
    private bool _handClockExpected;
    private readonly HashSet<AuxiliaryTimingRole> _handClockConnecting = [];
    private readonly Dictionary<AuxiliaryTimingRole, string> _handClockErrors = [];
    private readonly Dictionary<AuxiliaryTimingRole, Task> _handRunSwitches = [];
    private readonly List<CaptureOptions> _handDevices = [];
    private readonly Dictionary<AuxiliaryTimingRole, SimulatorTimingSource> _handSimulators = [];
    private DateOnly _handClockDate;
    private DateTimeOffset? _handClockSince;
    private TimingSignalMonitor? _handSignalMonitor;
    // Hand times of the shown run that are already saved by earlier sessions (before leaving Timing or a reconnect).
    private (Guid ListId, Guid?[] Sessions, IReadOnlyList<AuxiliaryTimingObservation> Observations)? _handHistory;
    private Task? _handHistoryLoad;
    private object?[] _handShown = [];
    public ObservableCollection<HandTimingDisplayRow> HandTimingRows { get; } = [];
    [ObservableProperty] private string _handClockStatusText = "Hand · not configured";
    [ObservableProperty] private string _handClockStatusDetail = "";
    [ObservableProperty] private bool _hasHandClockProblem;
    [ObservableProperty] private bool _canShowHandTimes;
    [ObservableProperty] private bool _showHandTimes;
    [ObservableProperty] private string _handTimesLabel = "Hand clocks · read-only";
    // A problem is retried while timing runs, and a hand clock that still holds unsaved input is retried at any time.
    public bool CanRetryHandClock => HasHandClockProblem && ((IsTimingConnected && _handClockExpected) || AnyHandCaptureActive);
    public bool ShowHandClockStrip => HasHandClockRoles || HasHandClockProblem;
    public bool IsHandTimingSimulator => HandTimingRoles.Any(x => x.SourceType == TimingSourceType.Simulator);
    public bool IsHandStartSimulatorActive => IsHandSimulatorActive(AuxiliaryTimingRole.HandStart);
    public bool IsHandFinishSimulatorActive => IsHandSimulatorActive(AuxiliaryTimingRole.HandFinish);
    internal Task HandClockTask => _handClockTask;
    partial void OnHasHandClockProblemChanged(bool value) { OnPropertyChanged(nameof(CanRetryHandClock)); OnPropertyChanged(nameof(ShowHandClockStrip)); }
    partial void OnShowHandTimesChanged(bool value) => RefreshHandTimes();

    private bool AnyHandCaptureActive => s_handRoles.Any(x => workspace.Auxiliary?.State(x).IsActive == true);

    private bool IsHandSimulatorActive(AuxiliaryTimingRole role) => workspace.Auxiliary?.State(role) is { IsActive: true, Live: true } state
        && state.AllOptions.Any(x => x.Device == TimingSourceTypes.SimulatorLabel);

    private static AuxiliaryTimingRole HandRole(TimingRole role) => role.Kind == TimingRoleKind.HandFinish
        ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart;

    private static TimingRole HandTimingRole(AuxiliaryTimingRole role) => role == AuxiliaryTimingRole.HandFinish
        ? TimingRole.HandFinish : TimingRole.HandStart;

    private static string HandLabel(AuxiliaryTimingRole role) => role == AuxiliaryTimingRole.HandStart ? "Start" : "Finish";

    // The capture of one hand clock, validated on its own: a wrong setting of the other hand clock or the B Clock never
    // keeps this one from recording. A valid B Clock and a valid other hand clock are included, so a device they will
    // open is refused here already, before any capture starts; devices of live captures are refused again when it opens.
    private static TimingCaptureSource HandCapture(TimingRoleConfiguration configuration, AuxiliaryTimingRole role, DateOnly date, DateTimeOffset? since, string? clockGroup = null)
    {
        var own = configuration.ForHandClock(HandTimingRole(role));
        own.Validate();
        if (configuration.HasBackupClock && IsValid(configuration.WithoutHandClocks()))
        { own = own with { Assignments = own.Assignments.Concat(configuration.Assignments.Where(x => x.Role.IsBackup)).ToArray() }; }
        var other = HandTimingRole(role == AuxiliaryTimingRole.HandStart ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart);
        // The other hand clock counts only when it can open itself (with the same B Clock), so its own conflict never
        // keeps this one from recording.
        if (configuration.Find(other) is { } otherHand
            && IsValid(configuration.ForHandClock(other) with { Assignments = configuration.ForHandClock(other).Assignments.Concat(own.Assignments.Where(x => x.Role.IsBackup)).ToArray() }))
        { own = own.With(otherHand); }
        own.Validate();
        return own.HandCapture(role, date, since, clockGroup);

        static bool IsValid(TimingRoleConfiguration candidate)
        {
            try { candidate.Validate(); return true; }
            catch (DomainValidationException) { return false; }
        }
    }

    // Device sources report an outage through their status while they keep retrying (unplugged cable, missing library,
    // closed port, ALGE Results rate limit): nothing can arrive until it ends.
    private static bool IsTransportOutage(string connection) =>
        connection.StartsWith("Disconnected", StringComparison.Ordinal) || connection.StartsWith("Not receiving", StringComparison.Ordinal)
        || connection.Contains("disconnected", StringComparison.OrdinalIgnoreCase) || connection.Contains("retrying", StringComparison.OrdinalIgnoreCase)
        || connection.Contains("waiting for Timy", StringComparison.OrdinalIgnoreCase) || connection.Contains("refused", StringComparison.OrdinalIgnoreCase);

    // Called after A has started capturing. Never throws and never awaits the hand clocks.
    private void StartHandClocks(DateOnly date, DateTimeOffset? since)
    {
        var generation = ++_handClockGeneration;
        _handClockErrors.Clear(); _handClockConnecting.Clear();
        _handClockDate = date; _handClockSince = since;
        _handClockExpected = HandTimingRoles.Count != 0;
        if (!_handClockExpected) { RefreshHandClockStatus(); return; }
        since ??= Clock.GetUtcNow();
        var configuration = CurrentTimingConfiguration();
        var devices = new List<(AuxiliaryTimingRole Role, TimingCaptureSource Source)>();
        foreach (var role in configuration.HandClocks.Select(x => HandRole(x.Role)))
        {
            try { devices.Add((role, HandCapture(configuration, role, date, since, workspace.Environment.NewId().ToString("N")))); }
            catch (DomainValidationException ex) { _handClockErrors[role] = "settings: " + ex.Message; }
        }
        foreach (var device in devices) { _handClockConnecting.Add(device.Role); }
        AddHandDevices(devices.Select(x => x.Source.Options));
        var previous = _handClockTask;
        _handClockTask = ConnectHandClocksAsync(previous, generation, devices);
        RefreshHandClockStatus();
    }

    private async Task ConnectHandClocksAsync(Task previous, int generation, IReadOnlyList<(AuxiliaryTimingRole Role, TimingCaptureSource Source)> devices)
    {
        // Yield first so the A connect path completes before any hand clock work starts.
        await Task.Yield();
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* earlier hand clock errors were already reported */ }
        foreach (var (role, device) in devices)
        {
            ITimingSource? source = null;
            var error = "";
            try
            {
                if (generation != _handClockGeneration || workspace.Auxiliary is not { } auxiliary
                    || workspace.Timing is not { IsActive: true, ListId: { } listId }) { return; }
                if (auxiliary.State(role).IsActive) { await auxiliary.StopAsync(role); }
                ValidateAuxiliaryTimingEndpoint(device.Options, role);
                source = TimingSourceFactory.Create(device.Connection, device.Options, _timingHttp, AlgePassword, TimyName,
                    () => _handSimulators[role] = new(), live: true);
                if (generation != _handClockGeneration) { return; }
                await auxiliary.StartAsync(listId, role, [new TimingSourceInput(source, device.Options with { RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting })], TimingOperator, live: true);
                source = null; // owned by the auxiliary capture from here on
                if (generation != _handClockGeneration || workspace.Timing?.IsActive != true) { await auxiliary.StopAsync(role); return; }
                if (workspace.Timing?.ListId != listId) { QueueLiveHandRunSwitch(auxiliary, role); }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { error = "connect failed: " + ex.Message; }
            finally
            {
                if (source is not null)
                {
                    try { await source.DisposeAsync(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { /* the unused hand clock source failed to close; A is unaffected */ }
                }
                if (generation == _handClockGeneration)
                {
                    _handClockConnecting.Remove(role);
                    if (error.Length != 0) { _handClockErrors[role] = error; }
                    RefreshHandClockStatus();
                }
            }
        }
    }

    // Stops the hand clocks after A disconnects. Detached so a slow hand clock cannot hold the A disconnect. Both sources
    // stop receiving at once (RequestAuxiliaryStops); only their drains are waited for here, one after the other.
    private void StopHandClocks()
    {
        _handClockGeneration++;
        _handClockExpected = false; _handClockConnecting.Clear(); _handClockErrors.Clear();
        foreach (var role in s_handRoles) { workspace.Auxiliary?.RequestStop(role); }
        AddHandDevices(s_handRoles.SelectMany(x => workspace.Auxiliary?.State(x).AllOptions ?? []));
        var previous = _handClockTask;
        _handClockTask = StopHandClocksAsync(previous, _handClockGeneration);
        RefreshHandClockStatus();
    }

    // Leaving Timing: every auxiliary source stops receiving before any of them is drained, so a slow drain of one never
    // lets another keep recording against the run that was left.
    private void RequestAuxiliaryStops()
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in Enum.GetValues<AuxiliaryTimingRole>()) { auxiliary.RequestStop(role); }
    }

    private async Task StopHandClocksAsync(Task previous, int generation)
    {
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
        foreach (var role in s_handRoles)
        {
            try
            {
                if (workspace.Auxiliary is { } auxiliary && auxiliary.State(role).IsActive) { await auxiliary.StopAsync(role); }
                if (workspace.Auxiliary?.State(role).IsActive != true) { _handSimulators.Remove(role); }
            }
            // Kept also when timing is not restarted: unsaved input stays visible and retryable (RefreshHandClockStatus).
            catch (Exception ex) when (ex is not OutOfMemoryException) { _handClockErrors[role] = "disconnect failed: " + ex.Message; }
        }
        RefreshHandClockStatus();
    }

    private async Task EndHandClocksForCloseAsync()
    {
        _handClockGeneration++;
        try { await _handClockTask; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* close continues with StopAllAsync */ }
    }

    // Called before hand clock work is added to the chain. Devices of finished work are forgotten.
    private void AddHandDevices(IEnumerable<CaptureOptions> devices)
    {
        if (_handClockTask.IsCompleted) { _handDevices.Clear(); }
        _handDevices.AddRange(devices);
    }

    [RelayCommand]
    private void RetryHandClock()
    {
        if (!CanRetryHandClock) { return; }
        var faulted = s_handRoles.Where(x => workspace.Auxiliary?.State(x) is { IsActive: true } state && !string.IsNullOrWhiteSpace(state.Fault)).ToArray();
        if (faulted.Length != 0)
        {
            // A hand clock with a storage fault keeps its raw input queued; retry storage instead of reconnecting.
            foreach (var role in faulted) { workspace.Auxiliary!.RetryStorage(role); }
            // A run change refused during the fault is made now; the queued input stays with its own run.
            if (IsTimingConnected && _handClockExpected) { QueueLiveHandRunSwitches(); }
            RefreshHandClockStatus();
            return;
        }
        if (!IsTimingConnected || !_handClockExpected)
        {
            // Timing has stopped: finish closing the hand clocks that are still open.
            StopHandClocks();
            SetStatus("Closing the hand clocks again.");
            return;
        }
        StartHandClocks(_handClockDate, _handClockSince);
        SetStatus("Reconnecting the hand clocks. A timing continues unchanged.");
    }

    private void ResetHandClocks()
    {
        _handClockGeneration++;
        _handClockExpected = false; _handClockConnecting.Clear(); _handClockErrors.Clear();
        _handShown = []; _handHistory = null; HandTimingRows.Clear(); ShowHandTimes = false;
        RefreshHandClockStatus();
    }

    private void RefreshHandClockStatus()
    {
        foreach (var name in new[] { nameof(IsHandStartSimulatorActive), nameof(IsHandFinishSimulatorActive), nameof(CanRetryHandClock), nameof(ShowHandClockStrip) })
        { OnPropertyChanged(name); }
        var configured = HandTimingRoles.Select(x => HandRole(x.Role)).ToHashSet();
        var timing = IsTimingConnected && _handClockExpected;
        var parts = new List<string>(); var details = new List<string>(); var problem = false; var active = false;
        foreach (var role in s_handRoles)
        {
            var state = workspace.Auxiliary?.State(role);
            var open = state is { IsActive: true };
            var fault = open && !string.IsNullOrWhiteSpace(state!.Fault) ? state.Fault : _handClockErrors.GetValueOrDefault(role);
            // Without timing only what still needs the operator is shown: unsaved input or a failed close.
            if (!timing && !open && fault is not { Length: > 0 }) { continue; }
            if (timing && !configured.Contains(role) && !open) { continue; }
            var onRun = open && state!.ListId == workspace.Timing?.ListId;
            var live = open && state!.Live && timing && onRun;
            active |= live;
            string text;
            if (fault is { Length: > 0 }) { text = open && !timing ? "not closed" : "unavailable"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {fault}"); }
            else if (!timing) { text = "closing…"; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: saving its last input"); }
            else if (!open && _handClockConnecting.Contains(role)) { text = "connecting…"; }
            else if (!open) { text = "unavailable"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: not connected"); }
            else if (!state!.IsReceiving || IsTransportOutage(state.Connection))
            {
                // The source has ended or keeps retrying (unplugged, library missing, refused sign-in): nothing arrives.
                text = "not receiving"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {state.Connection}");
            }
            else if (state.EvidenceHeld)
            {
                // Saved, but not shown until the file says which run each ALGE Results reading belongs to.
                text = "held"; problem = true;
                details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: readings are saved but held until the run windows can be read from the file; check storage");
            }
            else if (!onRun)
            {
                // A device message still in progress holds the hand clock on the run A has left; it follows when complete.
                text = "changing runs…"; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: still on the previous run until its current device message is complete");
            }
            else
            {
                var count = HandTimingComparison.CountHandTimes(state.Observations.Select(x => x.Observation), role == AuxiliaryTimingRole.HandStart ? 0 : 1);
                text = count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " time" : " times");
                details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {state.Connection}");
            }
            parts.Add(HandLabel(role) + " " + text);
        }
        HandClockStatusText = parts.Count != 0 ? "Hand · " + string.Join(" · ", parts)
            : configured.Count == 0 ? "Hand · not configured" : "Hand · starts with timing";
        HandClockStatusDetail = string.Join(Environment.NewLine, details);
        HasHandClockProblem = problem;
        CanShowHandTimes = active;
        OnPropertyChanged(nameof(CanRetryHandClock));
    }

    // Follows the active A run. Switches of one hand clock run one at a time and each reconciles with the run A shows when
    // it ends, so a switch held back by an incomplete device message never leaves the hand clock on a run A has left.
    private void QueueLiveHandRunSwitches()
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in s_handRoles.Where(x => auxiliary.State(x) is { IsActive: true, Live: true }))
        { QueueLiveHandRunSwitch(auxiliary, role); }
    }

    private void QueueLiveHandRunSwitch(AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role)
    {
        // The helper catches its own failures. A fragmented hand clock message must never hold up A.
        var previous = _handRunSwitches.GetValueOrDefault(role) ?? Task.CompletedTask;
        _handRunSwitches[role] = SwitchLiveHandRunAsync(previous, auxiliary, role);
    }

    private async Task SwitchLiveHandRunAsync(Task previous, AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role)
    {
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* reported by that switch */ }
        var error = "";
        // Each pass moves the hand clock to the run A shows now; a run change during a pass is followed by the next one.
        for (var pass = 0; pass < 10; pass++)
        {
            if (!ReferenceEquals(workspace.Auxiliary, auxiliary) || workspace.Timing is not { IsActive: true, ListId: { } target }) { return; }
            var state = auxiliary.State(role);
            if (state is not { IsActive: true, Live: true } || state.ListId == target) { error = ""; break; }
            try { await auxiliary.SwitchRunAsync(role, target); error = ""; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { error = $"did not change runs. Check the hand clock connection: {ex.Message}"; break; }
        }
        if (!ReferenceEquals(workspace.Auxiliary, auxiliary)) { return; }
        if (error.Length != 0) { _handClockErrors[role] = error; }
        else if (_handClockErrors.TryGetValue(role, out var old) && old.StartsWith("did not change runs", StringComparison.Ordinal)) { _handClockErrors.Remove(role); }
        RefreshHandClockStatus();
    }

    [RelayCommand]
    private void ToggleHandTimes() => ShowHandTimes = !ShowHandTimes && CanShowHandTimes;

    // The hand clock check is optional evidence. A failure here is shown in its panel and never reaches A refresh paths.
    internal void RefreshHandTimes()
    {
        try { RefreshHandClockStatus(); RefreshHandTimesCore(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HandTimingRows.Clear(); _handShown = [];
            HandTimesLabel = "Hand clocks · comparison unavailable: " + ex.Message;
        }
    }

    private void RefreshHandTimesCore()
    {
        if (!CanShowHandTimes) { ShowHandTimes = false; }
        if (!ShowHandTimes) { if (HandTimingRows.Count != 0) { HandTimingRows.Clear(); } _handShown = []; return; }
        var a = workspace.Timing?.Snapshot;
        if (a is null) { HandTimingRows.Clear(); _handShown = []; return; }
        var states = s_handRoles.Select(x => workspace.Auxiliary?.State(x)).ToArray();
        var live = states.Select(x => x is { IsActive: true, Live: true } && x.ListId == a.ListId ? x : null).ToArray();
        // Earlier sessions of this run (before leaving Timing or a reconnect) are read once from the file.
        var sessions = live.Select(x => x?.SessionId).ToArray();
        if (_handHistory is not { } history || history.ListId != a.ListId || !history.Sessions.SequenceEqual(sessions))
        {
            if (_handHistoryLoad is null or { IsCompleted: true }) { _handHistoryLoad = LoadHandHistoryAsync(a.ListId, sessions); }
            if (_handHistory?.ListId != a.ListId) { HandTimesLabel = "Hand clocks · reading saved hand times…"; return; }
        }
        var earlier = _handHistory!.Value.Observations;
        var shown = new object?[] { a, earlier, live[0]?.Observations, live[1]?.Observations };
        if (shown.SequenceEqual(_handShown, ReferenceEqualityComparer.Instance)) { return; }
        _handShown = shown;
        var positions = new List<int>();
        var observations = new List<TimingObservation>();
        for (var i = 0; i < s_handRoles.Length; i++)
        {
            if (live[i] is not { } state) { continue; }
            positions.Add(i);
            observations.AddRange(state.Observations.Select(x => x.Observation));
            observations.AddRange(earlier.Where(x => x.Role == s_handRoles[i]).Select(x => x.Observation));
        }
        var rows = HandTimingComparison.Compare(a, observations, positions).Select(ToDisplay).ToArray();
        var hand = positions.Sum(p => HandTimingComparison.CountHandTimes(observations, p));
        var check = rows.Count(x => x.Check != "OK");
        HandTimesLabel = $"Hand clocks · read-only · {hand} hand time(s)" + (check == 0 ? "" : $" · {check} to check");
        if (!HandTimingRows.SequenceEqual(rows)) { HandTimingRows.Clear(); foreach (var row in rows) { HandTimingRows.Add(row); } }
    }

    private async Task LoadHandHistoryAsync(Guid listId, Guid?[] sessions)
    {
        try
        {
            if (workspace.Auxiliary is not { } auxiliary) { return; }
            var data = (await auxiliary.ReadAsync(listId)).ForRun(workspace.Timing?.IsSimulation ?? true);
            var current = sessions.OfType<Guid>().ToHashSet();
            var decoded = await Task.Run(() => (data with { Sessions = data.Sessions.Where(x => x.Role != AuxiliaryTimingRole.B && !current.Contains(x.Capture.Id)).ToArray() })
                .Decode(new AlgeDecoderFactory()));
            if (workspace.Timing?.ListId != listId) { return; }
            _handHistory = (listId, sessions, decoded);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The live hand times are still shown; only earlier sessions are missing.
            _handHistory = (listId, sessions, []);
            SetStatus("Saved hand times of earlier sessions could not be read: " + ex.Message, error: true);
        }
        _handShown = [];
        RefreshHandTimes();
    }

    private static HandTimingDisplayRow ToDisplay(HandTimingRow row) => new(
        row.ForerunnerLetter is { } letter ? $"F · {letter}" : row.Bib?.ToString(CultureInfo.InvariantCulture) ?? "—",
        row.Position == 0 ? "Start" : "Finish",
        row.ATicks is { } a ? TimingTime.FormatTimeOfDay(a) : "—",
        row.HandTicks is { } h ? TimingTime.FormatTimeOfDay(h, row.HandPrecision) : "—",
        row.DifferenceTicks is { } d ? TimingTime.FormatSignedSeconds(d, 2) : "—",
        row.State switch
        {
            HandTimingState.Matched => "OK",
            HandTimingState.Check => "Check · more than 0.5 s from A",
            HandTimingState.Ambiguous => "Several hand times near A",
            HandTimingState.NearSeveralA => "Hand time near several A times",
            HandTimingState.Missing => "No hand time",
            _ => "No A time within 2 s"
        });

    // Hand clock test impulse on the live hand simulator. It feeds the auxiliary hand capture only, never A timing.
    [RelayCommand]
    private async Task SimulateHandPulseAsync(string position)
    {
        await GuardAsync(async () =>
        {
            var role = position == "finish" ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart;
            var state = workspace.Auxiliary?.State(role);
            var options = state is { IsActive: true, Live: true }
                ? state.AllOptions.FirstOrDefault(x => x.Device == TimingSourceTypes.SimulatorLabel) : null;
            if (!_handSimulators.TryGetValue(role, out var simulator) || options is null)
            { throw new DomainValidationException("Connect timing with the hand clock simulator first. Hand clocks connect with timing."); }
            var physical = options.Channel(role == AuxiliaryTimingRole.HandStart ? 0 : 1)
                ?? throw new DomainValidationException("This hand clock is not assigned to the simulator in Settings.");
            await simulator.PulseAsync(physical, SimulationTicks());
        });
    }
}
