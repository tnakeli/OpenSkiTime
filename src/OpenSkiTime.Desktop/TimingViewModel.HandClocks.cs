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
public sealed partial class TimingViewModel
{
    private static readonly AuxiliaryTimingRole[] s_handRoles = [AuxiliaryTimingRole.HandStart, AuxiliaryTimingRole.HandFinish];
    private readonly Dictionary<AuxiliaryTimingRole, SimulatorTimingSource> _handSimulators = [];
    internal TimingSignalMonitor? HandSignalMonitor { get; private set; }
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
    public bool CanRetryHandClock => HasHandClockProblem && ((IsTimingConnected && Capture.HandClockExpected) || AnyHandCaptureActive);
    public bool ShowHandClockStrip => Views.TimingSettings.HasHandClockRoles || HasHandClockProblem;
    public bool IsHandTimingSimulator => Views.TimingSettings.HandTimingRoles.Any(x => x.SourceType == TimingSourceType.Simulator);
    public bool IsHandStartSimulatorActive => IsHandSimulatorActive(AuxiliaryTimingRole.HandStart);
    public bool IsHandFinishSimulatorActive => IsHandSimulatorActive(AuxiliaryTimingRole.HandFinish);
    internal Task HandClockTask => Capture.HandClockTask;
    partial void OnHasHandClockProblemChanged(bool value) { OnPropertyChanged(nameof(CanRetryHandClock)); OnPropertyChanged(nameof(ShowHandClockStrip)); }
    partial void OnShowHandTimesChanged(bool value) => RefreshHandTimes();

    private bool AnyHandCaptureActive => s_handRoles.Any(x => workspace.Auxiliary?.State(x).IsActive == true);

    private bool IsHandSimulatorActive(AuxiliaryTimingRole role) => workspace.Auxiliary?.State(role) is { IsActive: true, Live: true } state
        && state.AllOptions.Any(x => x.Device == TimingSourceTypes.SimulatorLabel);

    private static AuxiliaryTimingRole HandRole(TimingRole role) => role.Kind == TimingRoleKind.HandFinish
        ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart;

    private static string HandLabel(AuxiliaryTimingRole role) => role == AuxiliaryTimingRole.HandStart ? "Start" : "Finish";

    // Device sources report an outage through their status while they keep retrying (unplugged cable, missing library,
    // closed port, ALGE Results rate limit): nothing can arrive until it ends.
    private static bool IsTransportOutage(string connection) =>
        connection.StartsWith("Disconnected", StringComparison.Ordinal) || connection.StartsWith("Not receiving", StringComparison.Ordinal)
        || connection.Contains("disconnected", StringComparison.OrdinalIgnoreCase) || connection.Contains("retrying", StringComparison.OrdinalIgnoreCase)
        || connection.Contains("waiting for Timy", StringComparison.OrdinalIgnoreCase) || connection.Contains("refused", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void RetryHandClock()
    {
        if (!CanRetryHandClock) { return; }
        var result = Capture.RetryHandClock(Views.TimingSettings.CaptureConfiguration);
        if (result == HandClockRetry.Closing) { Views.Window.SetStatus("Closing the hand clocks again."); }
        if (result == HandClockRetry.Reconnecting) { Views.Window.SetStatus("Reconnecting the hand clocks. A timing continues unchanged."); }
    }

    private void ResetHandClocks()
    {
        _handShown = []; _handHistory = null; HandTimingRows.Clear(); ShowHandTimes = false;
        Capture.ResetHandClocks();
    }

    internal void RefreshHandClockStatus()
    {
        foreach (var name in new[] { nameof(IsHandStartSimulatorActive), nameof(IsHandFinishSimulatorActive), nameof(CanRetryHandClock), nameof(ShowHandClockStrip) })
        { OnPropertyChanged(name); }
        var configured = Views.TimingSettings.HandTimingRoles.Select(x => HandRole(x.Role)).ToHashSet();
        var timing = IsTimingConnected && Capture.HandClockExpected;
        var parts = new List<string>(); var details = new List<string>(); var problem = false; var active = false;
        foreach (var role in s_handRoles)
        {
            var state = workspace.Auxiliary?.State(role);
            var open = state is { IsActive: true };
            var fault = open && !string.IsNullOrWhiteSpace(state!.Fault) ? state.Fault : Capture.HandClockError(role);
            // Without timing only what still needs the operator is shown: unsaved input or a failed close.
            if (!timing && !open && fault is not { Length: > 0 }) { continue; }
            if (timing && !configured.Contains(role) && !open) { continue; }
            var onRun = open && state!.ListId == workspace.Timing?.ListId;
            var live = open && state!.Live && timing && onRun;
            active |= live;
            string text;
            if (fault is { Length: > 0 }) { text = open && !timing ? "not closed" : "unavailable"; problem = true; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: {fault}"); }
            else if (!timing) { text = "closing…"; details.Add($"Hand {HandLabel(role).ToLowerInvariant()}: saving its last input"); }
            else if (!open && Capture.HandClockConnecting(role)) { text = "connecting…"; }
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
            Views.Window.SetStatus("Saved hand times of earlier sessions could not be read: " + ex.Message, error: true);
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
        await Views.Window.GuardAsync(async () =>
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
