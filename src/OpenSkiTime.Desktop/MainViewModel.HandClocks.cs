using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed record HandTimingDisplayRow(string Bib, string Point, string A, string Hand, string Difference, string Check);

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
    private readonly List<CaptureOptions> _handDevices = [];
    private readonly Dictionary<AuxiliaryTimingRole, SimulatorTimingSource> _handSimulators = [];
    private DateOnly _handClockDate;
    private DateTimeOffset? _handClockSince;
    private TimingSignalMonitor? _handSignalMonitor;
    private (TimingSnapshot? A, IReadOnlyList<AuxiliaryTimingObservation>? Start, IReadOnlyList<AuxiliaryTimingObservation>? Finish) _handShown;
    public ObservableCollection<HandTimingDisplayRow> HandTimingRows { get; } = [];
    [ObservableProperty] private string _handClockStatusText = "Hand · not configured";
    [ObservableProperty] private string _handClockStatusDetail = "";
    [ObservableProperty] private bool _hasHandClockProblem;
    [ObservableProperty] private bool _canShowHandTimes;
    [ObservableProperty] private bool _showHandTimes;
    [ObservableProperty] private string _handTimesLabel = "Hand clocks · read-only";
    public bool CanRetryHandClock => IsTimingConnected && _handClockExpected;
    public bool IsHandTimingSimulator => HandTimingRoles.Any(x => x.SourceType == TimingSourceType.Simulator);
    public bool IsHandStartActive => IsHandRoleActive(AuxiliaryTimingRole.HandStart);
    public bool IsHandFinishActive => IsHandRoleActive(AuxiliaryTimingRole.HandFinish);
    internal Task HandClockTask => _handClockTask;
    partial void OnHasHandClockProblemChanged(bool value) => OnPropertyChanged(nameof(CanRetryHandClock));
    partial void OnShowHandTimesChanged(bool value) => RefreshHandTimes();

    private bool IsHandRoleActive(AuxiliaryTimingRole role) => workspace.Auxiliary?.State(role) is { IsActive: true, Live: true };

    private static AuxiliaryTimingRole HandRole(TimingRole role) => role.Kind == TimingRoleKind.HandFinish
        ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart;

    private static string HandLabel(AuxiliaryTimingRole role) => role == AuxiliaryTimingRole.HandStart ? "Start" : "Finish";

    // Called after A has started capturing. Never throws and never awaits the hand clocks.
    private void StartHandClocks(DateOnly date, DateTimeOffset? since)
    {
        var generation = ++_handClockGeneration;
        _handClockErrors.Clear(); _handClockConnecting.Clear();
        _handClockDate = date; _handClockSince = since;
        _handClockExpected = HandTimingRoles.Count != 0;
        if (!_handClockExpected) { RefreshHandClockStatus(); return; }
        var devices = new List<(AuxiliaryTimingRole Role, TimingCaptureSource Source)>();
        try
        {
            var configuration = CurrentTimingConfiguration();
            configuration.Validate();
            since ??= DateTimeOffset.UtcNow;
            foreach (var hand in configuration.HandClocks)
            { devices.Add((HandRole(hand.Role), configuration.HandCapture(HandRole(hand.Role), date, since))); }
        }
        catch (DomainValidationException ex)
        {
            foreach (var role in HandTimingRoles.Select(x => HandRole(x.Role))) { _handClockErrors[role] = "settings: " + ex.Message; }
            RefreshHandClockStatus();
            return;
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
                source = TimingSourceFactory.Create(device.Connection, device.Options, _timingHttp, AlgePassword,
                    () => _handSimulators[role] = new(), live: true);
                if (generation != _handClockGeneration) { return; }
                await auxiliary.StartAsync(listId, role, [new TimingSourceInput(source, device.Options)], TimingOperator, live: true);
                source = null; // owned by the auxiliary capture from here on
                if (generation != _handClockGeneration || workspace.Timing?.IsActive != true) { await auxiliary.StopAsync(role); return; }
                if (workspace.Timing?.ListId is { } current && current != listId) { QueueLiveHandRunSwitch(auxiliary, role, current); }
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

    // Stops the hand clocks after A disconnects. Detached so a slow hand clock cannot hold the A disconnect.
    private void StopHandClocks()
    {
        _handClockGeneration++;
        _handClockExpected = false; _handClockConnecting.Clear(); _handClockErrors.Clear();
        AddHandDevices(s_handRoles.SelectMany(x => workspace.Auxiliary?.State(x).AllOptions ?? []));
        var previous = _handClockTask;
        _handClockTask = StopHandClocksAsync(previous, _handClockGeneration);
        RefreshHandClockStatus();
    }

    private async Task StopHandClocksAsync(Task previous, int generation)
    {
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
        foreach (var role in s_handRoles)
        {
            try
            {
                if (workspace.Auxiliary is { } auxiliary && auxiliary.State(role).IsActive) { await auxiliary.StopAsync(role); }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (generation == _handClockGeneration) { _handClockErrors[role] = "disconnect failed: " + ex.Message; } }
        }
        foreach (var role in s_handRoles) { _handSimulators.Remove(role); }
        if (generation == _handClockGeneration) { RefreshHandClockStatus(); }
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
            // A connected hand clock with a storage fault keeps its raw input queued; retry storage instead of reconnecting.
            foreach (var role in faulted) { workspace.Auxiliary!.RetryStorage(role); }
            RefreshHandClockStatus();
            return;
        }
        StartHandClocks(_handClockDate, _handClockSince);
        SetStatus("Reconnecting the hand clocks. A timing continues unchanged.");
    }

    private void ResetHandClocks()
    {
        _handClockGeneration++;
        _handClockExpected = false; _handClockConnecting.Clear(); _handClockErrors.Clear();
        _handShown = default; HandTimingRows.Clear(); ShowHandTimes = false;
        RefreshHandClockStatus();
    }

    private void RefreshHandClockStatus()
    {
        OnPropertyChanged(nameof(IsHandStartActive)); OnPropertyChanged(nameof(IsHandFinishActive)); OnPropertyChanged(nameof(CanRetryHandClock));
        var configured = HandTimingRoles.Select(x => HandRole(x.Role)).Distinct().Order().ToArray();
        if (configured.Length == 0)
        {
            HandClockStatusText = "Hand · not configured"; HandClockStatusDetail = ""; HasHandClockProblem = false; CanShowHandTimes = false;
            return;
        }
        if (!IsTimingConnected || !_handClockExpected)
        {
            HandClockStatusText = "Hand · starts with timing"; HandClockStatusDetail = ""; HasHandClockProblem = false; CanShowHandTimes = false;
            return;
        }
        var parts = new List<string>(); var details = new List<string>(); var problem = false; var active = false;
        foreach (var role in configured)
        {
            var state = workspace.Auxiliary?.State(role);
            var live = state is { IsActive: true, Live: true };
            active |= live;
            var fault = live && !string.IsNullOrWhiteSpace(state!.Fault) ? state.Fault : _handClockErrors.GetValueOrDefault(role);
            string text;
            if (fault is { Length: > 0 }) { text = "unavailable"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {fault}"); }
            else if (!live && _handClockConnecting.Contains(role)) { text = "connecting…"; }
            else if (!live) { text = "unavailable"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: not connected"); }
            else
            {
                var count = state!.Observations.Count(x => x.Observation.Kind == ObservationKind.Impulse && x.Observation.Channel is 0 or 1);
                text = count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " time" : " times");
                details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {state.Connection}");
            }
            parts.Add(HandLabel(role) + " " + text);
        }
        HandClockStatusText = "Hand · " + string.Join(" · ", parts);
        HandClockStatusDetail = string.Join(Environment.NewLine, details);
        HasHandClockProblem = problem;
        CanShowHandTimes = active;
    }

    private void QueueLiveHandRunSwitches(Guid listId)
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in s_handRoles.Where(x => auxiliary.State(x) is { IsActive: true, Live: true }))
        { QueueLiveHandRunSwitch(auxiliary, role, listId); }
    }

    private void QueueLiveHandRunSwitch(AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role, Guid listId)
    {
        // The helper catches its own failures. A fragmented hand clock message must never hold up A.
        _ = SwitchLiveHandRunAsync(auxiliary, role, listId);
    }

    private async Task SwitchLiveHandRunAsync(AuxiliaryTimingWorkspace auxiliary, AuxiliaryTimingRole role, Guid listId)
    {
        var error = "";
        try { await auxiliary.SwitchRunAsync(role, listId); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { error = $"did not change runs. Check the hand clock connection: {ex.Message}"; }
        if (!ReferenceEquals(workspace.Auxiliary, auxiliary) || workspace.Timing?.ListId != listId) { return; }
        if (error.Length != 0) { _handClockErrors[role] = error; } else { _handClockErrors.Remove(role); }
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
            HandTimingRows.Clear(); _handShown = default;
            HandTimesLabel = "Hand clocks · comparison unavailable: " + ex.Message;
        }
    }

    private void RefreshHandTimesCore()
    {
        if (!CanShowHandTimes) { ShowHandTimes = false; }
        if (!ShowHandTimes) { if (HandTimingRows.Count != 0) { HandTimingRows.Clear(); } _handShown = default; return; }
        var a = workspace.Timing?.Snapshot;
        var start = workspace.Auxiliary?.State(AuxiliaryTimingRole.HandStart);
        var finish = workspace.Auxiliary?.State(AuxiliaryTimingRole.HandFinish);
        static IReadOnlyList<AuxiliaryTimingObservation>? Live(AuxiliaryCaptureState? state, Guid? listId)
            => state is { IsActive: true, Live: true } && state.ListId == listId ? state.Observations : null;
        var shown = (a, Live(start, a?.ListId), Live(finish, a?.ListId));
        if (ReferenceEquals(shown.a, _handShown.A) && ReferenceEquals(shown.Item2, _handShown.Start) && ReferenceEquals(shown.Item3, _handShown.Finish)) { return; }
        _handShown = shown;
        if (a is null) { HandTimingRows.Clear(); return; }
        var positions = new List<int>();
        var observations = new List<TimingObservation>();
        if (shown.Item2 is { } s) { positions.Add(0); observations.AddRange(s.Select(x => x.Observation)); }
        if (shown.Item3 is { } f) { positions.Add(1); observations.AddRange(f.Select(x => x.Observation)); }
        var rows = HandTimingComparison.Compare(a, observations, positions).Select(ToDisplay).ToArray();
        var hand = rows.Count(x => x.Hand != "—");
        var check = rows.Count(x => x.Check != "OK");
        HandTimesLabel = $"Hand clocks · read-only · {hand} hand time(s)" + (check == 0 ? "" : $" · {check} to check");
        if (!HandTimingRows.SequenceEqual(rows)) { HandTimingRows.Clear(); foreach (var row in rows) { HandTimingRows.Add(row); } }
    }

    private static HandTimingDisplayRow ToDisplay(HandTimingRow row) => new(
        row.Bib?.ToString(CultureInfo.InvariantCulture) ?? "—",
        row.Position == 0 ? "Start" : "Finish",
        row.ATicks is { } a ? TimingTime.FormatTimeOfDay(a) : "—",
        row.HandTicks is { } h ? TimingTime.FormatTimeOfDay(h, row.HandPrecision) : "—",
        row.DifferenceTicks is { } d ? TimingTime.FormatSignedSeconds(d, 2) : "—",
        row.State switch
        {
            HandTimingState.Matched => "OK",
            HandTimingState.Check => "Check · more than 0.5 s from A",
            HandTimingState.Ambiguous => "Several hand times near A",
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
