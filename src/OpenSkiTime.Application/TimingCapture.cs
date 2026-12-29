using System.Threading.Channels;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public sealed record CaptureOptions(string Device, string Endpoint, DateOnly DeviceDate,
    int StartChannel = 0, int FinishChannel = 1, bool Simulation = false, string Firmware = "Not queried",
    string? StartDeviceId = null, string? FinishDeviceId = null, DateTimeOffset? FromUtc = null,
    string CalculationVersion = "alpine-net-hundredths/v1")
{
    public string Operator { get; init; } = string.Empty;
    public int BaudRate { get; init; } = 38400;
    public int[] IntermediateChannels { get; init; } = [];
    // Explicit role routing for one device connection of a multi-device capture: physical channel (and ALGE Results
    // device ID) to timing position (0 start, 1 finish, 2.. intermediates). Null keeps the original single-device
    // Start/Finish/IntermediateChannels mapping used by earlier sessions.
    public CaptureChannelRoute[]? Routes { get; init; }
    // Device sessions started together for one capture share this group: their clocks are set to the same time, so
    // elapsed times may span devices. Null keeps the original per-session clock context.
    public string? ClockGroup { get; init; }
    // This session may continue the clock of the run's previous session on the same device, once the device clock is
    // verified to have run on (ClockContinuity). False keeps every session in its own clock context, as in earlier files.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ContinuesClock { get; init; }
    // Continuity rule 2 (from 0.6.0): a reading that arrives late decides nothing until a later reading of the session
    // confirms either the previous clock or a changed one (ClockContinuity). False keeps the first rule, so sessions of
    // earlier files replay exactly as they were recorded.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LateReadingsWait { get; init; }
    // A Timy that prints its memory sends every stored record as well (from 0.8.0). They are told from new impulses by the
    // device's running time of day (DeviceMemoryListing) and never used as such. False keeps reading them as impulses, so
    // sessions of earlier files replay exactly as they were recorded.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecognizesDeviceMemory { get; init; }
    // Old sessions stored every USB display, even just before an unclean shutdown.
    // New reconnect decisions cannot assume that the last saved display was the last received.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckInterruptedDisplay { get; init; }

    // Physical channel that this session maps to a timing position (0 start, 1 finish, 2.. intermediates), if any.
    public int? Channel(int position) => Routes is not null ? Routes.FirstOrDefault(x => x.Position == position)?.Channel
        : position == 0 ? StartChannel : position == 1 ? FinishChannel
        : position - 2 < IntermediateChannels.Length && position >= 2 ? IntermediateChannels[position - 2] : null;

    // Timing position for a received physical channel, or null when this session does not map it.
    public int? Position(int channel, string? deviceId = null)
    {
        if (Routes is not null)
        {
            return Routes.FirstOrDefault(x => x.Channel == channel
                && (x.DeviceId is null || string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal)))?.Position;
        }
        if (channel == StartChannel && (StartDeviceId is null || deviceId is null || deviceId == StartDeviceId)) { return 0; }
        if (channel == FinishChannel && (FinishDeviceId is null || deviceId is null || deviceId == FinishDeviceId)) { return 1; }
        var intermediate = Array.IndexOf(IntermediateChannels, channel);
        return intermediate >= 0 ? intermediate + 2 : null;
    }

    public void Validate()
    {
        if (CalculationVersion != "alpine-net-hundredths/v1") { throw new DomainValidationException("Unsupported timing calculation version."); }
        if (BaudRate is < 1200 or > 115200) { throw new DomainValidationException("Unsupported serial baud rate."); }
        if (Routes is not null)
        {
            if (string.IsNullOrWhiteSpace(Device) || string.IsNullOrWhiteSpace(Endpoint) || Routes.Length == 0
                || Routes.Any(x => x is null || x.Channel is < 0 or > 8 || x.Position is < 0 or > 21)
                || Routes.Select(x => x.Position).Distinct().Count() != Routes.Length
                || Routes.Select(x => (x.Channel, x.DeviceId)).Distinct().Count() != Routes.Length)
            { throw new DomainValidationException("Each timing position needs its own device channel (C0–C8)."); }
            return;
        }
        if (string.IsNullOrWhiteSpace(Device) || string.IsNullOrWhiteSpace(Endpoint)
            || StartChannel is < 0 or > 8 || FinishChannel is < 0 or > 8
            || (StartChannel == FinishChannel && (StartDeviceId is null || StartDeviceId == FinishDeviceId)))
        { throw new DomainValidationException("Choose a device and two different start/finish channels (0–8)."); }
        if (IntermediateChannels is null || IntermediateChannels.Any(x => x is < 0 or > 8 || x == StartChannel || x == FinishChannel)
            || IntermediateChannels.Distinct().Count() != IntermediateChannels.Length)
        { throw new DomainValidationException("Intermediate channels must be distinct (0–8), separate from start and finish."); }
    }
}

public sealed record CaptureChannelRoute(int Channel, int Position, string? DeviceId = null);

public sealed record CaptureSession(Guid Id, Guid ListId, CaptureOptions Options, DateTimeOffset StartedAt,
    DateTimeOffset? StoppedAt, bool CleanStop);
public sealed record TransportPacket(string Protocol, string Source, string Stream, byte[] Bytes, DateTimeOffset? ReceivedAt = null)
{
    /// <summary>When the input was received on the system-wide monotonic counter (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>).
    /// Orders input against a run change whatever the wall clock does; never journalled. Capture stamps it on arrival
    /// when the source does not.</summary>
    public long? Monotonic { get; init; }
    // Set only by the Timy USB source for an intact, standalone running display.
    public TimeOnly? TimyDisplay { get; init; }
    // Optional acknowledgement for a simulated impulse. Never part of the journal.
    public TaskCompletionSource? Processed { get; init; }
}
public sealed record RawTimingPacket(Guid SessionId, long Sequence, DateTimeOffset ReceivedAt,
    string Protocol, string Source, string Stream, byte[] Bytes);
// Forerunners: the run's forerunners saved in the race information, so every replay (timing, results, reports, the
// next run's start list) sees their impulses and review state the same way; they never enter the results.
public sealed record TimingReplayData(StartListRevision List, IReadOnlyList<CaptureSession> Sessions,
    IReadOnlyList<RawTimingPacket> Packets, IReadOnlyList<TimingAudit> Audit, IReadOnlyList<TimingForerunner>? Forerunners = null)
{
    // When timing system A was timing each start list of the series. Only tells which run a record of a device's memory
    // belongs to (DeviceMemory). Empty: none is set aside as another run's.
    public IReadOnlyList<RunWindow> Windows { get; init; } = [];
}
public sealed record TimingAuditChange(TimingDecision Before, TimingDecision After, long? ReversesId = null)
{
    public Guid? BatchId { get; init; }
}

public sealed record TimestampIgnoreTarget(ObservationReview Review, long? ObservationAuditId);

public interface ITimingStore
{
    Task<TimingReplayData> ReadTimingAsync(Guid listId, CancellationToken ct = default);
    Task<CaptureSession> BeginCaptureAsync(Guid listId, CaptureOptions options, string operatorName, DateTimeOffset at, CancellationToken ct = default);
    Task<CaptureSession> SwitchCaptureAsync(Guid previousSessionId, Guid listId, CaptureOptions options, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => throw new NotSupportedException("This timing store cannot switch runs during capture.");
    // Several device connections of one capture begin, and switch runs, atomically: all sessions or none.
    async Task<IReadOnlyList<CaptureSession>> BeginCaptureGroupAsync(Guid listId, IReadOnlyList<CaptureOptions> options,
        string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => options?.Count == 1 ? [await BeginCaptureAsync(listId, options[0], operatorName, at, ct)]
            : throw new NotSupportedException("This timing store cannot capture several devices.");
    async Task<IReadOnlyList<CaptureSession>> SwitchCaptureGroupAsync(IReadOnlyList<Guid> previousSessionIds, Guid listId,
        IReadOnlyList<CaptureOptions> options, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => options?.Count == 1 && previousSessionIds?.Count == 1
            ? [await SwitchCaptureAsync(previousSessionIds[0], listId, options[0], operatorName, at, ct)]
            : throw new NotSupportedException("This timing store cannot switch several devices.");
    // Continues a training run with real timing on a new revision of the same starting order. The training sessions,
    // impulses and decisions stay unchanged with the earlier revision.
    Task SetTrainingAsideAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => throw new NotSupportedException("This timing store cannot set training times aside.");
    Task AppendRawAsync(RawTimingPacket packet, CancellationToken ct = default);
    Task EndCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default);
    // Context: who asked for the decision; null for the automatic assignment of an impulse, which only the timing audit holds.
    Task<TimingAudit> AppendTimingAuditAsync(Guid listId, long expectedVersion, TimingDecision before,
        TimingDecision after, string operatorName, string reason, DateTimeOffset at, CommandContext? context, long? reversesId = null,
        bool startsRun = false, CancellationToken ct = default);
    Task<IReadOnlyList<TimingAudit>> AppendTimingAuditBatchAsync(Guid listId, long expectedVersion,
        IReadOnlyList<TimingAuditChange> changes, string operatorName, string reason, DateTimeOffset at, CommandContext? context,
        bool startsRun = false, CancellationToken ct = default)
        => throw new NotSupportedException("This timing store cannot save a timestamp transfer atomically.");
}

public interface ITimingSource : IAsyncDisposable
{
    // Only sources that identify complete TimyDisplay packets can have a buffered clock reference.
    bool ProvidesTimyDisplays => false;
    Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct);
}

/// <summary>The inner cause of a run change refused because a source did not deliver the input it had already received
/// (it was interrupted, or did not answer): the run stays as it is, and stopping capture to change it anyway would lose the
/// order of that input.</summary>
public sealed class TimingInputUndeliveredException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>A source that may hold input it already received (for example a device helper's buffer) and can deliver it
/// on request, so a run change waits for input that belongs to the run being left.</summary>
public interface IOrderedTimingSource
{
    /// <summary>Completes when every input this source received before the call has been passed to its receive callback.</summary>
    Task DeliverReceivedAsync(CancellationToken ct);
}

public interface ITimingDecoder
{
    bool HasPendingInput => false;
    // The device is listing its memory (a printout); its last line is still to come, so HasPendingInput is true as well.
    bool IsReceivingMemory => false;
    IReadOnlyList<TimingObservation> Feed(RawTimingPacket packet);
    IReadOnlyList<TimingObservation> Complete();
}

public interface ITimingDecoderFactory
{
    ITimingDecoder Create(CaptureSession session, string protocol, string source, string stream);
}

public sealed record TimingSourceInput(ITimingSource Source, CaptureOptions Options);

// Latest impulse per physical device channel, for the Settings signal monitor. Diagnostics only; never used for timing.
public sealed record TimingSignal(string Device, int Channel, long DeviceTicks, int Precision, DateTimeOffset ReceivedAt);

public static class TimingSignals
{
    // ALGE Results observations name their MT1 device; other sources are identified by their connection.
    public static string DeviceKey(CaptureOptions options, string observationSource)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Device == TimingSourceTypes.AlgeResultsLabel ? "alge:" + observationSource : options.Device + "|" + options.Endpoint;
    }

    public static string DeviceKey(TimingConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.Source == TimingSourceType.AlgeResults ? "alge:" + connection.AlgeDeviceId.Trim() : connection.SourceLabel + "|" + connection.Endpoint;
    }

    internal static void Record(System.Collections.Concurrent.ConcurrentDictionary<(string, int), TimingSignal> signals,
        CaptureOptions options, IEnumerable<TimingObservation> observations, DateTimeOffset receivedAt)
    {
        foreach (var o in observations)
        {
            if (o.Memory is not null || o.PhysicalChannel is not { } channel || o.DeviceTicks is not { } ticks || o.Kind is not (ObservationKind.Impulse or ObservationKind.Information)) { continue; }
            var device = DeviceKey(options, o.Source);
            // History pages arrive newest first; keep the latest device time per channel, not the last one processed.
            signals.AddOrUpdate((device, channel), new TimingSignal(device, channel, ticks, o.Precision, receivedAt),
                (_, old) => ticks >= old.DeviceTicks ? new TimingSignal(device, channel, ticks, o.Precision, receivedAt) : old);
        }
    }
}

// This object belongs to exactly one series session. Device work never uses the UI synchronization context.
// One capture may read several device connections. Each has its own session and raw journal; one writer loop
// commits every packet durably, in arrival order, before decoding and automatic assignment.
public sealed partial class TimingWorkspace(ITimingStore store, ITimingDecoderFactory decoders, RaceEnvironment? environment = null) : IAsyncDisposable
{
    private readonly RaceEnvironment _environment = environment ?? RaceEnvironment.System;
    private sealed record CaptureInput(TransportPacket? Packet = null, int Source = 0, RunChange? Change = null, ClientBoundary? Boundary = null) : IQueuedTimingInput
    {
        public bool Displayed { get; set; }
    }
    private sealed record RunChange(Guid ListId, TaskCompletionSource Completion);
    private readonly RunningTimingClock _runningClock = new((environment ?? RaceEnvironment.System).Clock);
    private readonly OrderedGate _state = new(GateLevel.Timing);
    private readonly List<TimingObservation> _observations = [];
    private readonly List<TimingAudit> _audit = [];
    private readonly StreamDecoders _decoders = new();
    private ClockContinuity _continuity = new();
    private DeviceMemory _memory = new();
    private bool _receivingMemory;
    // A run change waits until the listing has ended: the rest of it would reach the new run without the time of day that
    // tells it from new impulses.
    public bool IsReceivingDeviceMemory => Volatile.Read(ref _receivingMemory);
    private readonly List<CaptureSession> _sessions = [];
    private StartListRevision? _list;
    private long _runSelectionVersion;
    private sealed record TimingProjection(StartListRevision List, TimingSnapshot Snapshot, long RunSelectionVersion);
    private TimingProjection? _projection;
    internal SessionChanges? Changes { get; init; }
    private TimingSnapshot? _snapshot => Snapshot;
    private ITimingSource[] _sources = [];
    private string[] _labels = [];
    private string[] _connections = [];
    private CaptureOptions[] _activeOptions = [];
    private bool _hasTrainingInput;
    // Sessions that delivered device input, whatever it decodes to.
    private readonly HashSet<Guid> _delivered = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), TimingSignal> _signals = new();
    private CancellationTokenSource? _readCancellation;
    private Channel<CaptureInput>? _queue;
    private Task? _producer;
    private Task? _writer;
    private TaskCompletionSource _retry = NewSignal();
    private TaskCompletionSource _failed = NewSignal();
    private string? _fault;
    private string _connection = "Disconnected";
    private int _pending;
    private long _saved;
    private readonly int[] _expected = new int[22];
    private readonly bool[] _held = new bool[22];
    // Newest device time per clock received before a live run change. Input at or before it belongs to the previous
    // run (for example ALGE Results history read again after the change) and is never assigned automatically.
    private readonly Dictionary<string, long> _previousRunInput = new(StringComparer.Ordinal);
    // When the last live run change took effect. A packet the source received before it (its ReceivedAt is earlier) was
    // still on its way, for example in a device helper's buffer, and belongs to the previous run: never assigned automatically.
    private long _runChangedAt = long.MinValue; // monotonic (Stopwatch) instant of the last live run change
    // Receive time of recent live packets. An observation is as old as the packet where its line began (its PacketSequence),
    // also when a later packet completes it.
    private readonly Dictionary<(Guid Session, long Sequence), long> _packetReceived = [];
    private const int ReceiveTimeWindow = 4096;
    // Forerunners of the selected run (from its race information). Timed before the competitors, never ranked.
    private IReadOnlyList<TimingForerunner> _forerunners = [];
    private readonly object _stopGate = new();
    private Task? _stopping;
    private bool _followOrder;
    private bool _stopRequested;
    public bool IsActive => _producer is not null;
    public bool IsReceiving => _producer is { IsCompleted: false } && !IsStopping;
    // Stop was requested and could not finish yet (for example while storage needs attention). Nothing more is received.
    public bool IsStopping => IsActive && Volatile.Read(ref _stopRequested);
    public string Connection
    {
        get
        {
            var connections = Volatile.Read(ref _connections);
            if (!IsActive || connections.Length == 0) { return Volatile.Read(ref _connection); }
            if (connections.Length == 1) { return Volatile.Read(ref connections[0]); }
            return string.Join(" · ", connections.Select((x, i) => $"{_labels[i]}: {Volatile.Read(ref connections[i])}"));
        }
    }
    public string? Fault => Volatile.Read(ref _fault);
    public int Pending => Volatile.Read(ref _pending);
    public long SavedPackets => Interlocked.Read(ref _saved);
    public TimingSnapshot? Snapshot => Volatile.Read(ref _projection)?.Snapshot;
    public (StartListRevision List, TimingSnapshot Snapshot)? ReadProjection()
        => Volatile.Read(ref _projection) is { } projection ? (projection.List, projection.Snapshot) : null;
    // Read the displayed observations and their run selection together. A live switch can publish a new run at any time.
    public TimingSnapshot? ReadSnapshot(out long runSelectionVersion)
    {
        var projection = Volatile.Read(ref _projection);
        runSelectionVersion = projection?.RunSelectionVersion ?? 0;
        return projection?.Snapshot;
    }
    public bool IsSimulation => HasTrainingInput || (IsActive && ActiveCaptureOptions.Any(x => x.Simulation));
    // The selected run holds training input (TimingReplay.HasTrainingInput); an opened session alone does not count.
    public bool HasTrainingInput => Volatile.Read(ref _hasTrainingInput);
    public bool HasCaptureHistory => _sessions.Count != 0;
    public CaptureOptions? LastCaptureOptions => _sessions.LastOrDefault()?.Options;
    // Options of every device session in the running capture (one per physical connection).
    public IReadOnlyList<CaptureOptions> ActiveCaptureOptions => IsActive ? Volatile.Read(ref _activeOptions) : [];
    // Latest impulse per physical device channel received by the running capture (Settings signal monitor).
    public IReadOnlyList<TimingSignal> RecentSignals => IsActive ? _signals.Values.ToArray() : [];
    // The device sessions of the most recent capture start in this run, for restoring settings without preferences.
    public IReadOnlyList<CaptureOptions> LastCaptureGroup
    {
        get
        {
            var last = _sessions.LastOrDefault();
            if (last is null) { return []; }
            if (last.Options.ClockGroup is not { } group) { return [last.Options]; }
            return _sessions.Where(x => x.Options.ClockGroup == group)
                .GroupBy(x => (x.Options.Device, x.Options.Endpoint)).Select(x => x.Last().Options).ToArray();
        }
    }
    public Guid? ListId => _list?.Id;
    public int? ArmedStart => ExpectedBib(0);
    public int? ArmedFinish => ExpectedBib(1);
    public int? ExpectedBib(int channel) => _expected[channel] is > 0 and var bib ? bib : null;
    public bool IsHeld(int channel) => _held[channel];
    public long? LiveDeviceTicks => _runningClock.DeviceNowTicks(TimeSpan.FromSeconds(5));
    // Approximate clock difference between devices of the running capture (devices heard from in the last 30 minutes).
    public DeviceClockDifference? DeviceClockDifference => IsActive ? _runningClock.LargestDifference(TimeSpan.FromMinutes(30)) : null;
    public long? RunningHundredths(string? startKey)
    {
        var start = Snapshot?.Observations.FirstOrDefault(x => x.Observation.Key == startKey)?.Observation;
        return start is null ? null : _runningClock.ElapsedHundredths(start);
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task DeliverReceivedAsync(ITimingSource[] sources, CancellationToken ct)
    {
        // Input a source already received (a device helper's buffer) belongs to the run being left: it is queued first.
        foreach (var ordered in sources.OfType<IOrderedTimingSource>())
        {
            try { await ordered.DeliverReceivedAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (TimeoutException ex)
            {
                throw new SeriesFileException("The timing source did not deliver the input it already received; the run was not changed. Check the source in Settings and try again.",
                    new TimingInputUndeliveredException("The timing source did not answer.", ex));
            }
            catch (IOException ex)
            {
                throw new SeriesFileException("The timing source was interrupted; the run was not changed. " + ex.Message,
                    new TimingInputUndeliveredException(ex.Message, ex));
            }
        }
    }

    public async Task SelectRunAsync(Guid listId, CancellationToken ct = default)
    {
        if (IsActive)
        {
            if (ListId == listId) { return; }
            if (_producer!.IsCompleted || Fault is not null)
            { throw new SeriesFileException("The timing source needs attention in Settings before changing runs."); }
            // The change belongs to this capture: the one whose sources are flushed below.
            var queue = _queue!; var writer = _writer!; var sources = _sources;
            await DeliverReceivedAsync(sources, ct);
            if (!ReferenceEquals(queue, _queue))
            { throw new SeriesFileException("Timing capture was restarted while the run was changing; the run was not changed. Try again."); }
            var change = new RunChange(listId, NewSignal());
            try { await queue.Writer.WriteAsync(new(Change: change), ct); }
            catch (ChannelClosedException ex) { throw new SeriesFileException("The timing source stopped before the run could be changed.", ex); }
            if (await Task.WhenAny(change.Completion.Task, writer) != change.Completion.Task)
            { throw new SeriesFileException("The timing source stopped before the run could be changed. Check Settings."); }
            await change.Completion.Task;
            return;
        }
        var data = await store.ReadTimingAsync(listId, ct);
        await _state.WaitAsync(ct);
        try
        {
            _runSelectionVersion++;
            _list = data.List; _forerunners = data.Forerunners ?? [];
            _observations.Clear(); _audit.Clear(); _decoders.Clear(); _continuity.Clear(); _delivered.Clear(); _sessions.Clear();
            _memory = new(data.Windows);
            _audit.AddRange(data.Audit); _sessions.AddRange(data.Sessions);
            foreach (var unit in TimingReplay.Units(data.Sessions, data.Packets))
            {
                foreach (var session in unit.Sessions) { session.Options.Validate(); }
                foreach (var (session, packet) in unit.Packets) { Decode(session, packet); }
                FinishDecoders();
                foreach (var session in unit.Sessions.Where(x => !x.CleanStop))
                {
                    _continuity.Interrupted(session);
                    _observations.Add(new($"{session.Id:N}:interrupted", session.Id, 0, session.Options.Endpoint,
                        $"interrupted:{session.Id:N}", ObservationKind.Invalid, null, null, 0, null, false,
                        string.Empty, "Capture ended unexpectedly. Recover missing impulses from device memory/backup and review before continuing."));
                }
            }
            Array.Clear(_expected); Array.Clear(_held); _followOrder = false; _previousRunInput.Clear(); _runChangedAt = long.MinValue; _packetReceived.Clear();
            Interlocked.Exchange(ref _saved, data.Packets.Count);
            Rebuild();
        }
        finally { _state.Release(); }
    }


    /// <summary>
    /// Sets the forerunners of the selected run (from its race information) and recalculates the queues. A forerunner
    /// that already has assigned impulses cannot be removed; unassign them first so no impulse is silently dropped.
    /// </summary>
    public Task SetForerunnersAsync(Guid listId, IReadOnlyList<TimingForerunner> forerunners, CancellationToken ct = default)
        => SetForerunnersAsync(listId, forerunners, null, ct);

    /// <summary>
    /// Changes the forerunners together with their durable save: <paramref name="commit"/> runs under the capture state
    /// gate, so no impulse is attributed with either list while the save is in progress (raw input keeps being
    /// journalled), and the queue changes only after the save has committed. A failed save leaves timing unchanged.
    /// </summary>
    internal async Task SetForerunnersAsync(Guid listId, IReadOnlyList<TimingForerunner> forerunners, Func<CancellationToken, Task>? commit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(forerunners);
        TimingForerunner.Validate(forerunners);
        await _state.WaitAsync(ct);
        try
        {
            if (_list?.Id != listId)
            {
                if (commit is not null) { throw new DomainValidationException("The timing run changed. Nothing was saved."); }
                return;
            }
            if (commit is null && _forerunners.SequenceEqual(forerunners)) { return; }
            var kept = forerunners.Select(x => x.Key).ToHashSet();
            var removed = _snapshot?.Forerunners.FirstOrDefault(x => !kept.Contains(x.Bib)
                && _snapshot.Observations.Any(o => o.Bib == x.Bib && o.State == "Assigned"));
            if (removed is not null)
            { throw new DomainValidationException($"Forerunner {removed.ForerunnerLetter} has timing impulses. Unassign them before removing the forerunner."); }
            if (commit is not null) { await commit(ct); }
            // A start armed automatically on the old queue head follows the new head (for example a forerunner added
            // before the next competitor); a start the operator chose out of order stays armed.
            var previousHead = _snapshot is null || RaceFlow.Waiting(_snapshot) is not { Count: > 0 } waitingBefore ? (int?)null : waitingBefore[0].Bib;
            _forerunners = forerunners.ToArray();
            Rebuild();
            if (_followOrder && _expected.Length > 0 && previousHead is { } head && _expected[0] == head) { _expected[0] = 0; }
            for (var channel = 0; channel < _expected.Length; channel++)
            { if (_expected[channel] != 0 && _snapshot is not null && !RaceFlow.Expected(_snapshot, channel).Any(x => x.Bib == _expected[channel])) { _expected[channel] = 0; } }
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    internal async Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(Guid listId, CommandContext context,
        Func<LateEntryTimingState?, CancellationToken, Task<DeskMutationResult<StartListRevision>>> commit, CancellationToken ct)
    {
        await _state.WaitAsync(ct);
        try
        {
            if (_list?.Id == listId) { CheckCorrection(context); }
            if (IsActive && _list?.Id != listId)
            { throw new DomainValidationException("Select the active timing run before adding a competitor."); }
            // During capture a raw packet may already be durable and still be waiting for this lock for attribution.
            var timing = _list?.Id == listId && _snapshot is { } snapshot
                ? new LateEntryTimingState(snapshot, _sessions.Count, IsActive ? null : SavedPackets)
                : null;
            var saved = await commit(timing, ct);
            if (_list?.Id == listId)
            {
                var previousHead = _snapshot is null || RaceFlow.Waiting(_snapshot) is not { Count: > 0 } waiting ? null : waiting[0];
                _list = saved.Value with { Plan = saved.Value.Plan with
                { Competition = saved.Value.Plan.Competition with { IntermediateCount = _list.Plan.Competition.IntermediateCount } } };
                Rebuild();
                if (_followOrder && previousHead?.Bib == _expected[0]) { _expected[0] = 0; }
                AdvanceQueues();
            }
            return saved;
        }
        finally { _state.Release(); }
    }

    public async Task RefreshIntermediateCountAsync(CancellationToken ct = default)
    {
        var listId = _list?.Id ?? throw new DomainValidationException("Choose a timing run first.");
        var current = (await store.ReadTimingAsync(listId, ct)).List.Plan.Competition.IntermediateCount;
        await _state.WaitAsync(ct);
        try
        {
            if (_list?.Id != listId || _list.Plan.Competition.IntermediateCount == current) { return; }
            var previous = _list.Plan.Competition.IntermediateCount;
            _list = _list with { Plan = _list.Plan with
            { Competition = _list.Plan.Competition with { IntermediateCount = current } } };
            for (var channel = 2 + Math.Min(previous, current); channel < 2 + Math.Max(previous, current); channel++)
            {
                _expected[channel] = 0;
                _held[channel] = true;
            }
            Rebuild();
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    public Task StartAsync(ITimingSource source, CaptureOptions options, string operatorName, CancellationToken ct = default)
        => StartAsync([new TimingSourceInput(source, options)], operatorName, ct);

    public async Task StartAsync(IReadOnlyList<TimingSourceInput> inputs, string operatorName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) { throw new DomainValidationException("Choose at least one timing device."); }
        foreach (var input in inputs)
        {
            ArgumentNullException.ThrowIfNull(input?.Source);
            ArgumentNullException.ThrowIfNull(input.Options);
            input.Options.Validate();
        }
        if (IsActive || _list is null) { throw new DomainValidationException("Choose a saved start list. Timing must have stopped before it starts again."); }
        var sessions = (await store.BeginCaptureGroupAsync(_list.Id, inputs.Select(x =>
            x.Source.ProvidesTimyDisplays && x.Options is { ContinuesClock: true, ClockGroup: null, Simulation: false }
                ? x.Options with { CheckInterruptedDisplay = true } : x.Options).ToArray(), operatorName, _environment.Clock.GetUtcNow(), ct)).ToArray();
        if (sessions.Length != inputs.Count) { throw new SeriesFileException("The timing store did not open a session for every device."); }
        _sessions.AddRange(sessions);
        var count = inputs.Count;
        _sources = inputs.Select(x => x.Source).ToArray();
        _labels = sessions.Select(x => $"{x.Options.Device} · {x.Options.Endpoint.Trim()}").ToArray();
        Volatile.Write(ref _connections, Enumerable.Repeat("Connecting…", count).ToArray());
        Volatile.Write(ref _activeOptions, sessions.Select(x => x.Options).ToArray());
        _queue = Channel.CreateBounded<CaptureInput>(new BoundedChannelOptions(2048) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        _runningClock.Clear();
        _signals.Clear();
        _readCancellation = new();
        _fault = null; _failed = NewSignal(); _connection = "Connecting…";
        var queue = _queue;
        var token = _readCancellation.Token;
        var connections = _connections;
        _writer = Task.Run(async () =>
        {
            OrderedGate.StartOwnWork();
            try { await WriteLoopAsync(sessions, queue); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _fault = "Capture processing stopped unexpectedly. Keep this file open; received input may still be waiting. Preserve device memory/backup timing.";
                _failed.TrySetResult();
                _readCancellation.Cancel();
                throw;
            }
        }, CancellationToken.None);
        var remaining = count;
        // Each device has its own producer. One device failing or completing never stops the others.
        var producers = Enumerable.Range(0, count).Select(index => Task.Run(async () =>
        {
            OrderedGate.StartOwnWork();
            var source = _sources[index];
            var endpoint = sessions[index].Options.Endpoint;
            try
            {
                await source.ReceiveAsync(async packet =>
                {
                    if (packet.Bytes.Length > 4_000_000) { throw new IOException("Device frame exceeds the capture size limit."); }
                    Interlocked.Increment(ref _pending);
                    // Once delivered, this packet must drain even if the operator stops capture.
                    await queue.Writer.WriteAsync(new(Packet: packet with { Bytes = packet.Bytes.ToArray(), ReceivedAt = packet.ReceivedAt ?? _environment.Clock.GetUtcNow(), Monotonic = packet.Monotonic ?? System.Diagnostics.Stopwatch.GetTimestamp() }, Source: index));
                }, text => Volatile.Write(ref connections[index], text), token);
                if (!token.IsCancellationRequested) { Volatile.Write(ref connections[index], "Source completed"); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var text = "Disconnected · " + ex.Message;
                Volatile.Write(ref connections[index], text);
                Interlocked.Increment(ref _pending);
                await queue.Writer.WriteAsync(new(Packet: new("transport-status", endpoint, "failure", System.Text.Encoding.UTF8.GetBytes(text)), Source: index));
            }
            finally { if (Interlocked.Decrement(ref remaining) == 0) { queue.Writer.TryComplete(); } }
        }, CancellationToken.None)).ToArray();
        _producer = Task.WhenAll(producers);
    }

    private async Task WriteLoopAsync(CaptureSession[] sessions, Channel<CaptureInput> queue)
    {
        _packetReceived.Clear(); // receive stamps of an earlier capture's sessions are never looked up again
        var sequences = new long[sessions.Length];
        RunChange? change = null;
        var anchors = new TimingObservation?[sessions.Length];
        bool NeedsEvidence(int source) => _decoders.HasPendingInput
            || sessions[source].Options is { ContinuesClock: true, ClockGroup: null, CheckInterruptedDisplay: false }
            || anchors[source] is { } anchor && _continuity.AwaitingDecision(sessions[source], anchor);
        void Display(CaptureInput input)
        {
            if (anchors[input.Source] is not { DeviceTicks: { } ticks } anchor) { return; }
            var packet = input.Packet!;
            var current = ticks - ticks % TimeSpan.TicksPerDay + packet.TimyDisplay!.Value.Ticks;
            _runningClock.Observe(anchor with { DeviceTicks = current }, packet.ReceivedAt!.Value);
            input.Displayed = true;
        }
        await foreach (var input in DisplayReadings.ForJournal(queue.Reader.ReadAllAsync(), sessions.Length,
            NeedsEvidence, amount => Interlocked.Add(ref _pending, amount), Display))
        {
            if (input.Boundary is { } boundary)
            {
                await DecideBoundaryAsync(boundary, change is not null);
                if (!boundary.Decision.Task.IsCompletedSuccessfully || boundary.Change is null) { continue; }
                change = boundary.Change;
            }
            if (input.Change is { } requested)
            {
                if (change is not null) { requested.Completion.TrySetException(new DomainValidationException("A run change is already waiting for the current device message.")); }
                else { change = requested; }
            }
            if (input.Packet is { } packet)
            {
                var session = sessions[input.Source];
                // Received while the previous run was still active (the change waited for storage): journalled unchanged in
                // this run, marked, so no line that begins in it is ever taken as this run's timing.
                var prior = packet.Monotonic is { } at && at < _runChangedAt && packet.Protocol != TimingReplay.TransportStatus;
                var raw = new RawTimingPacket(session.Id, ++sequences[input.Source], packet.ReceivedAt ?? _environment.Clock.GetUtcNow(),
                    prior ? packet.Protocol + TimingProtocols.PriorRunSuffix : packet.Protocol, packet.Source, packet.Stream, packet.Bytes);
                await RetryDurableAsync(() => store.AppendRawAsync(raw));
                Interlocked.Increment(ref _saved);
                await _state.WaitAsync();
                try
                {
                    var before = _observations.Count;
                    var first = session.Options.Simulation && !_delivered.Contains(session.Id);
                    _packetReceived[(session.Id, raw.Sequence)] = packet.Monotonic ?? System.Diagnostics.Stopwatch.GetTimestamp();
                    _packetReceived.Remove((session.Id, raw.Sequence - ReceiveTimeWindow));
                    anchors[input.Source] = Decode(session, raw, live: true, updateClock: !input.Displayed);
                    Volatile.Write(ref _receivingMemory, _decoders.IsReceivingMemory);
                    if (_observations.Count != before || first)
                    {
                        Rebuild();
                        // A recovered history page lists triggers newest first; a queue must receive them in device-time order.
                        foreach (var observation in _observations.Skip(before).OrderBy(x => x.DeviceTicks ?? long.MaxValue)
                            .ThenBy(x => x.Key, StringComparer.Ordinal).ToArray())
                        {
                            // Unknown (a line longer than the window) counts as before any run change: left for review.
                            var began = _packetReceived.GetValueOrDefault((observation.SessionId, observation.ContentSequence ?? observation.PacketSequence), long.MinValue);
                            if (began >= _runChangedAt) { await AutoAssignDurableAsync(observation); }
                        }
                    }
                }
                finally { Interlocked.Decrement(ref _pending); _state.Release(); }
                packet.Processed?.TrySetResult();
            }
            // Finish a fragmented device line in its original run before moving the routing boundary.
            if (change is not null && !_decoders.HasPendingInput)
            {
                await _state.WaitAsync();
                try
                {
                    if (IsStopping) { throw new DomainValidationException("Capture is stopping. Open the run after it has stopped."); }
                    if (RaceFlow.OnCourse(_snapshot!).Count > 0)
                    { throw new DomainValidationException("Competitors are still on course. Finish or classify them before switching the active timing run."); }
                    var data = await store.ReadTimingAsync(change.ListId);
                    var continuity = new ClockContinuity();
                    var memory = new DeviceMemory(data.Windows);
                    var restored = TimingReplay.Restore(data, decoders, continuity, memory);
                    // A storage failure is retried like any durable write; the store returns a boundary that already committed.
                    var previousIds = sessions.Select(x => x.Id).ToArray();
                    var previousOptions = sessions.Select(x => x.Options).ToArray();
                    IReadOnlyList<CaptureSession> switched = [];
                    var changedAt = _environment.Clock.GetUtcNow();
                    await RetryDurableAsync(async () => switched = await store.SwitchCaptureGroupAsync(previousIds, change.ListId,
                        previousOptions, previousOptions[0].Operator, changedAt));
                    // The cutoff is when the change took effect: input received while it waited for storage (for example an
                    // operator's retry) arrived while the previous run was still active.
                    var changedMonotonic = System.Diagnostics.Stopwatch.GetTimestamp();
                    var next = switched.ToArray();
                    if (next.Length != sessions.Length) { throw new SeriesFileException("The timing store did not switch every device session."); }
                    foreach (var o in _observations.Where(x => x.DeviceTicks is not null && x.ClockId.Length > 0))
                    { _previousRunInput[o.ClockId] = Math.Max(_previousRunInput.GetValueOrDefault(o.ClockId, long.MinValue), o.DeviceTicks!.Value); }
                    _runChangedAt = changedMonotonic;
                    _packetReceived.Clear(); // the ended sessions' decoders are complete; their packets are never looked up again
                    _runSelectionVersion++;
                    _list = data.List; _forerunners = data.Forerunners ?? []; _observations.Clear(); _audit.Clear(); _sessions.Clear(); _decoders.Clear();
                    _continuity = continuity; _memory = memory;
                    _delivered.Clear(); _delivered.UnionWith(data.Packets.Where(x => x.Protocol != TimingReplay.TransportStatus).Select(x => x.SessionId));
                    _observations.AddRange(restored.Observations.Select(x => x.Observation)); _audit.AddRange(data.Audit);
                    _sessions.AddRange(data.Sessions); _sessions.AddRange(next);
                    // A run change puts every position back on HOLD, before any further input is processed.
                    Array.Clear(_expected); Array.Fill(_held, true);
                    sessions = next; Array.Clear(sequences); Array.Clear(anchors);
                    Volatile.Write(ref _activeOptions, next.Select(x => x.Options).ToArray());
                    Interlocked.Exchange(ref _saved, data.Packets.Count);
                    Rebuild(); AdvanceQueues();
                    change.Completion.TrySetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { change.Completion.TrySetException(ex); }
                finally { change = null; _state.Release(); }
            }
        }
        change?.Completion.TrySetException(new SeriesFileException("The device stopped partway through a message; the active run was not changed."));
        await _state.WaitAsync();
        try { FinishDecoders(); Rebuild(); }
        finally { _state.Release(); }
        foreach (var session in sessions)
        {
            var at = _environment.Clock.GetUtcNow();
            await RetryDurableAsync(() => store.EndCaptureAsync(session.Id, at));
            // Later decisions of the run do not belong to this session any more.
            await _state.WaitAsync();
            try
            {
                var index = _sessions.FindIndex(x => x.Id == session.Id);
                if (index >= 0) { _sessions[index] = session with { StoppedAt = at, CleanStop = true }; }
                Rebuild();
            }
            finally { _state.Release(); }
        }
    }

    private async Task RetryDurableAsync(Func<Task> write)
    {
        while (true)
        {
            try { await write(); return; }
            catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException)
            {
                _retry = NewSignal();
                _fault = "CAPTURE NOT SAVED. " + ex.Message + " Free disk space/check storage, then Retry storage. Keep this file open.";
                _failed.TrySetResult();
                await _retry.Task;
            }
        }
    }

    public void RetryStorage()
    {
        if (_fault is null || _writer?.IsFaulted == true) { return; }
        _failed = NewSignal(); _fault = null;
        _retry.TrySetResult();
    }

    private TimingObservation? Decode(CaptureSession session, RawTimingPacket packet, bool live = false, bool updateClock = true)
    {
        if (packet.Protocol != TimingReplay.TransportStatus) { _delivered.Add(session.Id); }
        var superseded = new List<TimingObservation>();
        var decoder = _decoders.For(decoders, session, packet, superseded);
        _observations.AddRange(_memory.Apply(session, packet.ReceivedAt, superseded).Where(DeviceMemory.IsKept));
        var decoded = _memory.Apply(session, packet.ReceivedAt, _continuity.Apply(session, packet,
            TimingReplay.Decode(decoder, packet, includeInformation: live || session.Options.ContinuesClock || session.Options.RecognizesDeviceMemory)));
        if (live)
        {
            // The running display clock follows timing impulses and device heartbeats only; informational device input
            // (for example an ALGE Results channel no role uses, or another device day) must not move it.
            // History pages (REST "cloud") carry old triggers, so they never anchor a device clock.
            if (updateClock && packet.Stream != "cloud")
            {
                foreach (var observation in decoded.Where(x => x.Memory is null && (x.Kind == ObservationKind.Impulse || (x.Kind == ObservationKind.Information && x.PhysicalChannel is null))))
                { _runningClock.Observe(observation, packet.ReceivedAt); }
            }
            TimingSignals.Record(_signals, session.Options, decoded, packet.ReceivedAt);
        }
        _observations.AddRange(decoded.Where(DeviceMemory.IsKept));
        return live && decoded.Count == 1 && decoded[0].Kind == ObservationKind.Information ? decoded[0] : null;
    }

    private void FinishDecoders()
    {
        foreach (var completed in _decoders.Complete())
        {
            var session = _sessions.Single(x => x.Id == completed.SessionId);
            _observations.AddRange(_memory.Apply(session, session.StoppedAt ?? session.StartedAt, [completed]).Where(DeviceMemory.IsKept));
        }
        Volatile.Write(ref _receivingMemory, false);
    }

    private void Rebuild()
    {
        Volatile.Write(ref _hasTrainingInput, TimingReplay.HasTrainingInput(_sessions, s => _delivered.Contains(s.Id)));
        if (_list is { } list)
        { Volatile.Write(ref _projection, new(list, TimingEngine.Replay(list, _observations, _audit, 0, 1, _forerunners), _runSelectionVersion)); }
        Changes?.Publish(SessionScope.Timing);
    }

    // An uncertain commit (saved, then a storage error reported) makes the retry meet a newer durable audit. Reload it
    // and re-evaluate instead of stopping capture; an automatic decision never ends the journal.
    private async Task AutoAssignDurableAsync(TimingObservation observation) => await RetryDurableAsync(async () =>
    {
        try { await AutoAssignAsync(observation); }
        catch (SeriesConflictException)
        {
            var durable = await store.ReadTimingAsync(_list!.Id);
            _audit.Clear(); _audit.AddRange(durable.Audit); Rebuild();
            var saved = _snapshot!.Observations.FirstOrDefault(x => x.Observation.Key == observation.Key);
            if (saved is { State: "Assigned", Bib: { } bib } && observation.Channel is { } channel && channel < _expected.Length
                && ExpectedBib(channel) == bib) { _expected[channel] = 0; }
            AdvanceQueues();
            // A rejected automatic assignment (for example a forerunner removed meanwhile) leaves the impulse unassigned
            // for review; it never stops capture.
            try { await AutoAssignAsync(observation); }
            catch (DomainValidationException) { }
        }
        catch (DomainValidationException) { }
    });

    private async Task AutoAssignAsync(TimingObservation observation)
    {
        var review = _snapshot!.Observations.FirstOrDefault(x => x.Observation.Key == observation.Key);
        // An impulse found in the device's memory is the operator's decision.
        if (review?.State != "Unassigned" || observation.Kind != ObservationKind.Impulse || observation.Memory is not null) { return; }
        if (observation.Channel is { } paused && IsHeld(paused)) { return; }
        var bib = observation.SuggestedBib;
        var reason = "Explicit device bib";
        if (bib is null)
        {
            bib = observation.Channel is { } channel && channel < _expected.Length ? ExpectedBib(channel) : null;
            reason = _followOrder ? "Race queue: expected bib" : "Operator armed bib";
            // A queue receives arrivals in order. An impulse older than one already used at this position arrived late
            // (for example recovered from device history) and belongs to an earlier competitor: leave it for review.
            if (ArrivedLate(observation)) { return; }
        }
        if (bib is null || !_snapshot.Participants.Any(x => x.Bib == bib)) { return; }
        // Bibs repeat across runs: input from before a live run change, and an intermediate or finish that is not after
        // the competitor's own start, can never be this competitor's impulse.
        if (FromPreviousRun(observation) || !AfterStart(observation, bib.Value)) { return; }
        var operatorName = _sessions.Single(x => x.Id == observation.SessionId).Options.Operator;
        await AppendDecisionAsync(new(DecisionKind.Assignment, observation.Key, Bib: bib), operatorName, reason, context: null);
        if (observation.Channel is { } consumed && ExpectedBib(consumed) == bib) { _expected[consumed] = 0; }
        AdvanceQueues();
    }

    // What a manual time is placed on when the operator chose nothing else. An impulse found in the device's memory is no
    // sign of the clock now: it is listed after newer ones and may be of an earlier connection.
    private TimingObservation? LatestImpulse() => _observations.LastOrDefault(x => x is { Kind: ObservationKind.Impulse, DeviceTicks: not null, ClockId.Length: > 0, Memory: null });

    private bool ArrivedLate(TimingObservation observation) => observation.DeviceTicks is { } ticks
        && _snapshot!.Observations.Any(x => x.State == "Assigned" && x.Observation.Channel == observation.Channel
            && x.Observation.ClockId == observation.ClockId && x.Observation.DeviceTicks >= ticks);

    private bool FromPreviousRun(TimingObservation observation) => observation.DeviceTicks is { } ticks
        && _previousRunInput.TryGetValue(observation.ClockId, out var newest) && ticks <= newest;

    private bool AfterStart(TimingObservation observation, int bib)
    {
        if (observation.Channel is 0 or null || observation.DeviceTicks is not { } ticks) { return true; }
        var startKey = _snapshot!.Participants.FirstOrDefault(x => x.Bib == bib)?.StartKey;
        var start = startKey is null ? null : _snapshot.Observations.FirstOrDefault(x => x.Observation.Key == startKey)?.Observation;
        return start is null || start.ClockId != observation.ClockId || start.DeviceTicks < ticks;
    }

    public async Task ArmAsync(int? startBib, int? finishBib, CancellationToken ct = default)
    {
        await _state.WaitAsync(ct);
        try
        {
            foreach (var bib in new[] { startBib, finishBib }.OfType<int>())
            { if (_snapshot is null || !_snapshot.Participants.Any(x => x.Bib == bib)) { throw new DomainValidationException("Choose a bib on this start list."); } }
            _expected[0] = startBib ?? 0; _expected[1] = finishBib ?? 0;
            PositionChanged();
        }
        finally { _state.Release(); }
    }

    public Task CorrectAsync(TimingDecision decision, CommandContext context, string reason, CancellationToken ct = default)
        => CorrectAsync(decision, context, reason, null, ct);

    // expectedBefore is the decision the operator saw. Input that arrived since then refuses the correction instead of
    // silently applying it to whatever the value has become.
    public async Task CorrectAsync(TimingDecision decision, CommandContext context, string reason, TimingDecision? expectedBefore,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decision);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            var before = TimingEngine.CurrentDecision(decision, _audit);
            if (expectedBefore is not null && before != expectedBefore)
            { throw new DomainValidationException("This timing changed after it was displayed. Check the current row and try again."); }
            await AppendDecisionAsync(decision, context.Operator, reason, context);
            ReconcileCorrectedQueue(before, decision);
        }
        finally { _state.Release(); }
    }

    public Task CorrectStatusesAsync(IReadOnlyList<int> bibs, TimingStatus? status,
        CommandContext context, string reason, CancellationToken ct = default)
        => CorrectStatusesAsync(bibs, status, context, reason, null, ct);

    public async Task CorrectStatusesAsync(IReadOnlyList<int> bibs, TimingStatus? status,
        CommandContext context, string reason, DisqualificationDetails? disqualification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(bibs);
        await _state.WaitAsync(ct);
        try { CheckCorrection(context); await CorrectStatusesLockedAsync(bibs, status, context, reason, disqualification, ct); }
        finally { _state.Release(); }
    }

    // Classifies the starter the operator saw as next, only while that bib is still the expected starter: a start
    // impulse processed since the screen refreshed must not shift the classification to the following competitor.
    public async Task ClassifyExpectedStarterAsync(int bib, TimingStatus status, CommandContext context, string reason,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (ExpectedBib(0) != bib)
            { throw new DomainValidationException($"Bib {bib} is no longer the next starter. Check the start queue and try again."); }
            await CorrectStatusesLockedAsync([bib], status, context, reason, null, ct);
        }
        finally { _state.Release(); }
    }

    private async Task CorrectStatusesLockedAsync(IReadOnlyList<int> bibs, TimingStatus? status,
        CommandContext context, string reason, DisqualificationDetails? disqualification, CancellationToken ct)
    {
        if (_snapshot is null || bibs.Count == 0 || bibs.Distinct().Count() != bibs.Count)
        { throw new DomainValidationException("Select one or more distinct starters in this run."); }
        var changes = new List<TimingAuditChange>();
        foreach (var bib in bibs)
        {
            var row = _snapshot.Participants.SingleOrDefault(x => x.Bib == bib)
                ?? throw new DomainValidationException($"Bib {bib} is not in this run.");
            var after = new TimingDecision(DecisionKind.Status, CompetitorId: row.CompetitorId, Status: status,
                Disqualification: status == TimingStatus.DSQ ? disqualification ?? row.Disqualification : disqualification);
            TimingEngine.ValidateDecision(after, _snapshot);
            var before = TimingEngine.CurrentDecision(after, _audit);
            if (before != after) { changes.Add(new(before, after)); }
        }
        if (changes.Count == 0) { RefuseUnchanged(context); return; }
        var saved = await store.AppendTimingAuditBatchAsync(_snapshot.ListId, _snapshot.AuditVersion,
            changes, context.Operator, reason, _environment.Clock.GetUtcNow(), context, ct: ct);
        _audit.AddRange(saved);
        Rebuild();
        foreach (var change in changes) { ReconcileCorrectedQueue(change.Before, change.After); }
    }

    public async Task ReturnToStartAsync(int bib, string startKey, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            var result = _snapshot?.Participants.SingleOrDefault(x => x.Bib == bib);
            if (!RaceFlow.CanReturnToStart(result) || result!.StartKey != startKey)
            { throw new DomainValidationException("Select a competitor on course with only a start impulse. Their timing may have changed; check the current row."); }
            await AppendDecisionAsync(new(DecisionKind.Assignment, startKey, Ignored: true), context.Operator,
                "False start impulse — competitor returned to start", context);
            // Publish queue changes only after the correction is durable. Preserve operator holds.
            for (var channel = 1; channel < _expected.Length; channel++)
            { if (_expected[channel] == bib) { _expected[channel] = 0; } }
            _expected[0] = _held[0] ? 0 : bib;
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    public async Task MoveToStartAsync(Guid listId, int bib, string? expectedStart,
        IReadOnlyList<string> expectedAssignedKeys, CommandContext context, TimingResult? expectedResult = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot?.ListId != listId) { throw new DomainValidationException("The active run changed. Check the current run and try again."); }
            var result = _snapshot.Participants.SingleOrDefault(x => x.Bib == bib);
            if (result is null || result.StartKey != expectedStart)
            { throw new DomainValidationException("The competitor's start changed. Check the current row and try again."); }
            if (result.Status == TimingStatus.Ready)
            { throw new DomainValidationException("The competitor is already waiting at start."); }
            if (expectedResult is not null && (result.Status != expectedResult.Status
                || result.FinishKey != expectedResult.FinishKey || result.Hundredths != expectedResult.Hundredths))
            { throw new DomainValidationException("The competitor's timing changed. Check the current row and try again."); }
            var assigned = _snapshot.Observations.Where(x => x.Bib == bib && !x.Ignored && x.DuplicateOf is null
                && x.Observation.Kind == ObservationKind.Impulse).ToArray();
            if (!assigned.Select(x => x.Observation.Key).Order().SequenceEqual(expectedAssignedKeys.Order()))
            { throw new DomainValidationException("The competitor received new timing. Check the current row and try again."); }
            var changes = assigned.Select(x => new TimingAuditChange(
                TimingEngine.CurrentDecision(new(DecisionKind.Assignment, x.Observation.Key), _audit),
                new(DecisionKind.Assignment, x.Observation.Key, Ignored: true))).ToList();
            var status = TimingEngine.CurrentDecision(new(DecisionKind.Status, CompetitorId: result.CompetitorId), _audit);
            if (status.Status is not null) { changes.Add(new(status, status with { Status = null, Disqualification = null })); }
            var time = TimingEngine.CurrentDecision(new(DecisionKind.Time, CompetitorId: result.CompetitorId), _audit);
            if (time.Hundredths is not null) { changes.Add(new(time, time with { Hundredths = null })); }
            // Forerunners are not in the competitors' start order: a restarted forerunner waits again in its listed place
            // before the competitors. A restarted competitor goes before the next waiting competitor.
            var order = _snapshot.StartOrder.ToList();
            if (!result.IsForerunner)
            {
                order.Remove(bib);
                var next = RaceFlow.Waiting(_snapshot).FirstOrDefault(x => !x.IsForerunner && x.Bib != bib)?.Bib;
                order.Insert(next is null ? 0 : order.IndexOf(next.Value), bib);
            }
            if (!order.SequenceEqual(_snapshot.StartOrder))
            {
                var queue = TimingEngine.CurrentDecision(new(DecisionKind.StartOrder), _audit);
                changes.Add(new(queue, new(DecisionKind.StartOrder, StartOrder: string.Join(',', order))));
            }
            foreach (var change in changes) { TimingEngine.ValidateDecision(change.After, _snapshot); }
            if (changes.Count == 0) { RefuseUnchanged(context); }
            if (changes.Count > 0)
            {
                var saved = await store.AppendTimingAuditBatchAsync(listId, _snapshot.AuditVersion, changes, context.Operator,
                    context.TimingReason ?? $"Restart {(result.IsForerunner ? $"forerunner {result.ForerunnerLetter}" : $"Bib {bib}")} at start; prior impulses retained", _environment.Clock.GetUtcNow(), context, ct: ct);
                _audit.AddRange(saved); Rebuild();
            }
            for (var channel = 1; channel < _expected.Length; channel++)
            { if (_expected[channel] == bib) { _expected[channel] = 0; } }
            _expected[0] = _held[0] ? 0 : bib;
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    public async Task MoveTimestampAsync(Guid listId, int bib, string key, TimingDecision expectedTarget,
        IReadOnlyList<string> expectedSourceKeys, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot?.ListId != listId) { throw new DomainValidationException("The active run changed. Drag the competitor again."); }
            var target = _snapshot.Observations.SingleOrDefault(x => x.Observation.Key == key)
                ?? throw new DomainValidationException("Choose a recorded timestamp.");
            var decision = new TimingDecision(DecisionKind.Assignment, key, Bib: bib);
            TimingEngine.ValidateDecision(decision, _snapshot);
            if (TimingEngine.CurrentDecision(decision, _audit) != expectedTarget)
            { throw new DomainValidationException("The timestamp assignment changed. Check it and drag again."); }
            var source = _snapshot.Observations.Where(x => x.Bib == bib && !x.Ignored && x.DuplicateOf is null
                && x.Observation.Kind == ObservationKind.Impulse && x.Observation.Channel == target.Observation.Channel).ToArray();
            var expectedKeys = _snapshot.Observations.Where(x => expectedSourceKeys.Contains(x.Observation.Key)
                && x.Observation.Channel == target.Observation.Channel).Select(x => x.Observation.Key).Order().ToArray();
            if (!source.Select(x => x.Observation.Key).Order().SequenceEqual(expectedKeys))
            { throw new DomainValidationException("The competitor received new timing while dragging. Check it and drag again."); }
            if (target.Bib == bib && !target.Ignored) { RefuseUnchanged(context); return; }
            var changes = source.Where(x => x.Observation.Key != key).Select(x =>
                new TimingAuditChange(TimingEngine.CurrentDecision(new(DecisionKind.Assignment, x.Observation.Key), _audit),
                    new(DecisionKind.Assignment, x.Observation.Key))).ToList();
            changes.Add(new(expectedTarget, decision));
            foreach (var change in changes) { TimingEngine.ValidateDecision(change.After, _snapshot); }
            var saved = await store.AppendTimingAuditBatchAsync(listId, _snapshot.AuditVersion, changes, context.Operator,
                context.TimingReason ?? $"Drag timestamp to Bib {bib}; displaced timestamps remain unassigned", _environment.Clock.GetUtcNow(), context,
                startsRun: target.Observation.Channel == 0, ct: ct);
            _audit.AddRange(saved); Rebuild();
            foreach (var change in changes) { ReconcileCorrectedQueue(change.Before, change.After); }
        }
        finally { _state.Release(); }
    }

    // A timestamp that never arrived from the device, typed by the operator as a time of day. The entry is one audited
    // ManualTime decision (operator, reason, time and the device impulse whose clock it uses), committed before it is
    // shown; it starts unassigned and is assigned like any other timestamp. Works with or without a connected device.
    public async Task<string> AddManualTimestampAsync(Guid listId, int channel, string timeOfDay, CommandContext context,
        string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(timeOfDay);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot?.ListId != listId || _list is null) { throw new DomainValidationException("The active run changed. Choose the timing position again."); }
            if (channel is not (0 or 1) && (channel < 2 || channel >= 2 + _list.Plan.Competition.IntermediateCount))
            { throw new DomainValidationException("Choose start, finish or an intermediate timing position of this run."); }
            if (!TimingTime.TryTimeOfDay(timeOfDay.Trim(), out var timeOfDayTicks, out var precision) || precision < 2)
            { throw new DomainValidationException("Enter the time of day as HH:mm:ss.ff with 2–7 decimals (for example 12:03:41.27)."); }
            if (string.IsNullOrWhiteSpace(context.Operator) || string.IsNullOrWhiteSpace(reason))
            { throw new DomainValidationException("Enter an operator and a reason for the manual time."); }
            var reference = LatestImpulse();
            var timestamp = reference is { DeviceTicks: { } referenceTicks }
                ? new ManualTimestamp(channel, TimingTime.PlaceOnClock(referenceTicks, timeOfDayTicks), precision, reference.ClockId, reference.Key)
                : new ManualTimestamp(channel, _list.Plan.Competition.Date.ToDateTime(TimeOnly.MinValue).Ticks + timeOfDayTicks,
                    precision, $"manual:{listId:N}");
            var key = ManualTimestamp.KeyPrefix + _environment.NewId().ToString("N");
            await AppendDecisionAsync(new(DecisionKind.ManualTime, key, Timestamp: timestamp), context.Operator.Trim(), reason.Trim(), context);
            return key;
        }
        finally { _state.Release(); }
    }

    // A missing (or wrong) start/finish of one competitor, entered in the Edit result dialog: a System A time read from
    // the device record, a hand/B reading, or an EET calculated from a backup time. The ManualTime entry, its
    // assignment to the competitor and the unassignment of the impulse it replaces are validated together on the
    // resulting replay and committed in one audited batch; the replaced impulse stays in the journal.
    public async Task<string> EnterCompetitorTimeAsync(Guid listId, CompetitorTimeEntry entry, CommandContext context,
        string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot?.ListId != listId || _list is null) { throw new DomainValidationException("The active run changed. Choose the competitor again."); }
            var result = _snapshot.Results.SingleOrDefault(x => x.Bib == entry.Bib)
                ?? throw new DomainValidationException("Choose a competitor of this run. Enter forerunner times in Timestamps.");
            if (entry.Channel is not (0 or 1)) { throw new DomainValidationException("Choose start or finish. Intermediate times are entered in Timestamps."); }
            if (string.IsNullOrWhiteSpace(context.Operator) || string.IsNullOrWhiteSpace(reason))
            { throw new DomainValidationException("Enter an operator and a reason for the time."); }
            var sourceReference = string.IsNullOrWhiteSpace(entry.SourceReference) ? null : entry.SourceReference.Trim();
            long timeOfDay; int precision;
            if (entry.Source == ManualTimeSource.Eet)
            {
                var eet = entry.Eet ?? throw new DomainValidationException("Calculate the EET first.");
                if (eet.Bib != entry.Bib || eet.Channel != entry.Channel || !eet.IsConsistent())
                { throw new DomainValidationException("The EET calculation does not belong to this competitor and position. Calculate it again."); }
                // Every reference must still be eligible now, by the same rules that prepared the table: the competitor's
                // only System A time at this position, an original device impulse, not in review, on the same clock.
                var prepared = EetPreparation.Placed(EetPreparation.Prepare(_snapshot, entry.Bib, entry.Channel, [], 0), eet.ResultTimeOfDay);
                // The set of eligible references must be the one the calculation was made from: a competitor who became
                // eligible since then could be one of the nearest ten.
                if (entry.ReferenceKeys is null || !CompetitorTimeEntry.EligibleKeys(prepared).SequenceEqual(entry.ReferenceKeys, StringComparer.Ordinal))
                { throw new DomainValidationException("The System A times of the run changed after the EET was calculated. Calculate it again."); }
                // The stored pairs must be exactly the nearest ones that the selection rule chooses now.
                if (!EetPreparation.SelectionMatches(prepared, eet))
                { throw new DomainValidationException("The start order changed after the EET was calculated. Calculate it again."); }
                var eligible = prepared.StartOrder.Where(x => x.A is not null).ToDictionary(x => x.Bib, x => x.A!);
                foreach (var pair in eet.Pairs)
                {
                    if (!eligible.TryGetValue(pair.Bib, out var a) || a.Key != pair.AKey || a.DeviceTicks != pair.ATicks || a.Precision != pair.APrecision)
                    { throw new DomainValidationException($"The System A time of bib {pair.Bib} changed after the EET was calculated. Calculate it again."); }
                }
                (timeOfDay, precision) = (eet.ResultTimeOfDay, eet.ResultPrecision);
            }
            else
            {
                if (entry.Eet is not null || !Enum.IsDefined(entry.Source)) { throw new DomainValidationException("Choose how the time was obtained."); }
                var minimum = entry.Source == ManualTimeSource.DeviceRecord ? 3 : 2;
                if (!TimingTime.TryTimeOfDay((entry.TimeOfDay ?? "").Trim(), out timeOfDay, out precision) || precision < minimum)
                {
                    throw new DomainValidationException(entry.Source == ManualTimeSource.DeviceRecord
                        ? "Enter the System A time of day as HH:mm:ss.fff with 3–7 decimals, as printed by the device."
                        : "Enter the time of day as HH:mm:ss.ff with 2–7 decimals (for example 12:03:41.27).");
                }
            }
            // The competitor's other impulse fixes the device clock (so start and finish combine); a manual time uses the
            // clock and device reference of its own entry. Without one, an EET uses its reference A times, anything else
            // the newest device impulse, as for a manual timestamp.
            var otherKey = entry.Channel == 0 ? result.FinishKey : result.StartKey;
            var other = _snapshot.Observations.SingleOrDefault(x => x.Observation.Key == otherKey)?.Observation;
            var pairObservation = entry.Eet is { Pairs: [var first, ..] }
                ? _snapshot.Observations.Single(x => x.Observation.Key == first.AKey).Observation : null;
            var anchor = other ?? pairObservation
                ?? LatestImpulse();
            if (entry.Eet is { } calculation && anchor is not null && calculation.Pairs.Any(pair =>
                _snapshot.Observations.Single(x => x.Observation.Key == pair.AKey).Observation.ClockId != anchor.ClockId))
            { throw new DomainValidationException("The EET reference times come from another device clock than the competitor's other time."); }
            var referenceKey = anchor is null ? null : anchor.ManualEntry
                ? TimingEngine.CurrentDecision(new(DecisionKind.ManualTime, anchor.Key), _audit).Timestamp?.ReferenceKey
                : anchor.Key;
            var timestamp = (anchor is { DeviceTicks: { } anchorTicks }
                ? new ManualTimestamp(entry.Channel, TimingTime.PlaceOnClock(anchorTicks, timeOfDay), precision, anchor.ClockId, referenceKey)
                : new ManualTimestamp(entry.Channel, _list.Plan.Competition.Date.ToDateTime(TimeOnly.MinValue).Ticks + timeOfDay,
                    precision, $"manual:{listId:N}"))
                with { Source = entry.Source, SourceReference = sourceReference, Eet = entry.Eet };
            var key = ManualTimestamp.KeyPrefix + _environment.NewId().ToString("N");
            var manual = new TimingDecision(DecisionKind.ManualTime, key, Timestamp: timestamp);
            TimingEngine.ValidateDecision(manual, _snapshot);
            // The times the operator saw must still be the ones replaced: a System A impulse that arrived meanwhile is
            // never unassigned unseen.
            var replaced = CompetitorTimeEntry.AssignedKeys(_snapshot, entry.Bib, entry.Channel);
            if (!replaced.SequenceEqual((entry.Replacing ?? []).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                throw new DomainValidationException($"Bib {entry.Bib}: the {(entry.Channel == 0 ? "start" : "finish")} changed after it was shown"
                    + (replaced.Count > 0 ? " (a time is now assigned)" : "") + ". Check it and enter the time again. Nothing was saved.");
            }
            var changes = new List<TimingAuditChange> { new(new(DecisionKind.ManualTime, key), manual) };
            changes.AddRange(replaced.Select(x => new TimingAuditChange(TimingEngine.CurrentDecision(new(DecisionKind.Assignment, x), _audit),
                new(DecisionKind.Assignment, x))));
            var assignment = new TimingDecision(DecisionKind.Assignment, key, Bib: entry.Bib);
            changes.Add(new(new(DecisionKind.Assignment, key), assignment));
            // Validate the complete change on the replay it produces before anything is written.
            var nextId = _audit.Count == 0 ? 1 : _audit[^1].Id + 1;
            var trialAudit = _audit.Concat(changes.Select((x, i) => new TimingAudit(nextId + i, listId, DateTimeOffset.UnixEpoch,
                context.Operator, reason, x.Before, x.After))).ToArray();
            var trial = TimingEngine.Replay(_list, _observations, trialAudit, 0, 1, _forerunners);
            TimingEngine.ValidateDecision(assignment, trial);
            var outcome = trial.Results.Single(x => x.Bib == entry.Bib);
            if (outcome.Status == TimingStatus.Review)
            { throw new DomainValidationException($"Bib {entry.Bib}: {outcome.Detail} Nothing was saved."); }
            // A classification or net-time correction would hide a review outcome: check the time pair itself as well.
            var counterpart = other ?? (CompetitorTimeEntry.AssignedKeys(_snapshot, entry.Bib, 1 - entry.Channel) is [var only]
                ? _snapshot.Observations.Single(x => x.Observation.Key == only).Observation : null);
            if (counterpart is not null)
            {
                var placed = trial.Observations.Single(x => x.Observation.Key == key).Observation;
                var elapsed = entry.Channel == 1 ? TimingEngine.Elapsed(counterpart, placed, finish: true) : TimingEngine.Elapsed(placed, counterpart, finish: true);
                var problem = elapsed.Problem switch
                {
                    ElapsedProblem.None => null,
                    ElapsedProblem.NotAfterStart => "the finish is not after the start.",
                    ElapsedProblem.OverTwoHours => "the time is over two hours.",
                    ElapsedProblem.LowPrecision => "the time has too few decimals.",
                    _ => "the start and finish come from different device clocks."
                };
                if (problem is not null) { throw new DomainValidationException($"Bib {entry.Bib}: {problem} Nothing was saved."); }
            }
            var saved = await store.AppendTimingAuditBatchAsync(listId, _snapshot.AuditVersion, changes, context.Operator.Trim(),
                reason.Trim(), _environment.Clock.GetUtcNow(), context, startsRun: entry.Channel == 0, ct: ct);
            _audit.AddRange(saved); Rebuild();
            foreach (var change in changes) { ReconcileCorrectedQueue(change.Before, change.After); }
            return key;
        }
        finally { _state.Release(); }
    }


    private async Task AppendDecisionAsync(TimingDecision decision, string operatorName, string reason, CommandContext? context, long? reversesId = null)
    {
        if (_snapshot is null) { throw new DomainValidationException("Choose a run first."); }
        var effective = reversesId is not null && decision.Kind == DecisionKind.StartOrder
            && decision.StartOrder is { } order && _list is { } list
            ? decision with { StartOrder = string.Join(",", TimingEngine.OperatedStartOrder(list.Plan, order)) }
            : decision;
        TimingEngine.ValidateDecision(effective, _snapshot);
        var before = TimingEngine.CurrentDecision(decision, _audit);
        if (before == decision) { RefuseUnchanged(context); return; }
        var startsRun = decision.Kind == DecisionKind.Assignment && decision.Bib is not null
            && _snapshot.Observations.Any(x => x.Observation.Key == decision.ObservationKey && x.Observation.Channel == 0);
        var change = await store.AppendTimingAuditAsync(_snapshot.ListId, _snapshot.AuditVersion, before, decision,
            operatorName, reason, _environment.Clock.GetUtcNow(), context, reversesId, startsRun: startsRun);
        _audit.Add(change); Rebuild();
    }

    public async Task IgnoreTimestampsAsync(Guid listId, long runSelectionVersion, IReadOnlyList<TimestampIgnoreTarget> targets,
        CommandContext context, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(targets);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot?.ListId != listId || _runSelectionVersion != runSelectionVersion)
            { throw new DomainValidationException("The active run changed. Select timestamps in the current run and try again."); }
            if (string.IsNullOrWhiteSpace(context.Operator) || string.IsNullOrWhiteSpace(reason))
            { throw new DomainValidationException("Enter an operator and a reason to ignore timestamps."); }
            if (targets.Count == 0 || targets.Select(x => x.Review.Observation.Key).Distinct().Count() != targets.Count
                || targets.Any(x => x.Review.State != "Unassigned"))
            { throw new DomainValidationException("Select only unassigned start, finish or intermediate timestamps."); }

            var current = _snapshot.Observations.ToDictionary(x => x.Observation.Key, StringComparer.Ordinal);
            var history = _audit.ToLookup(x => x.After.ObservationKey, StringComparer.Ordinal);
            var batchId = _environment.NewId();
            var changes = new List<TimingAuditChange>(targets.Count);
            foreach (var target in targets)
            {
                var key = target.Review.Observation.Key;
                if (current.GetValueOrDefault(key) != target.Review || history[key].LastOrDefault()?.Id != target.ObservationAuditId)
                { throw new DomainValidationException("A selected timestamp changed. Review the current selection and try again."); }
                var after = new TimingDecision(DecisionKind.Assignment, key, Ignored: true);
                TimingEngine.ValidateDecision(after, _snapshot);
                var before = history[key].LastOrDefault(x => x.After.Kind == DecisionKind.Assignment)?.After
                    ?? new(DecisionKind.Assignment, key);
                changes.Add(new(before, after) { BatchId = batchId });
            }
            var saved = await store.AppendTimingAuditBatchAsync(listId, _snapshot.AuditVersion, changes,
                context.Operator, reason, _environment.Clock.GetUtcNow(), context, ct: ct);
            _audit.AddRange(saved);
            Rebuild();
        }
        finally { _state.Release(); }
    }

    public async Task UndoAsync(long auditId, CommandContext context, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            var action = _audit.SingleOrDefault(x => x.Id == auditId) ?? throw new DomainValidationException("Select a change to undo.");
            if (action.BatchId is { } batchId && _snapshot is { } snapshot)
            {
                var batch = _audit.Where(x => x.BatchId == batchId).ToArray();
                var reversalId = _environment.NewId();
                var changes = new List<TimingAuditChange>(batch.Length);
                foreach (var member in batch)
                {
                    if (_audit.Any(x => x.Id > member.Id && x.After.ObservationKey == member.After.ObservationKey))
                    { throw new DomainValidationException("A timestamp in this batch changed later. Review its audit history before correcting it."); }
                    TimingEngine.ValidateDecision(member.Before, snapshot);
                    changes.Add(new(member.After, member.Before, member.Id) { BatchId = reversalId });
                }
                var saved = await store.AppendTimingAuditBatchAsync(snapshot.ListId, snapshot.AuditVersion, changes,
                    context.Operator, reason, _environment.Clock.GetUtcNow(), context, ct: ct);
                _audit.AddRange(saved);
                Rebuild();
                return;
            }
            if (TimingEngine.CurrentDecision(action.After, _audit) != action.After)
            { throw new DomainValidationException("A later change affects the same value. Undo the later change first."); }
            await AppendDecisionAsync(action.Before, context.Operator, reason, context, action.Id);
            ReconcileCorrectedQueue(action.After, action.Before);
        }
        finally { _state.Release(); }
    }

    public async Task FollowStartOrderAsync(bool enabled, CancellationToken ct = default)
    {
        await _state.WaitAsync(ct);
        try { SetFollowOrder(enabled); }
        finally { _state.Release(); }
    }

    private void SetFollowOrder(bool enabled)
    {
        _followOrder = enabled;
        if (enabled) { AdvanceQueues(); }
        PositionChanged();
    }

    // The complete order is one audited value, so a move and its undo cannot leave duplicate positions.
    public async Task MoveWaitingAsync(int bib, int direction, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (direction is not (-1 or 1) || _snapshot is null)
            { throw new DomainValidationException("Choose a waiting starter and a direction."); }
            RejectForerunnerMove(bib);
            var waiting = RaceFlow.Waiting(_snapshot).Where(x => !x.IsForerunner).Select(x => x.Bib).ToArray();
            var index = Array.IndexOf(waiting, bib);
            var other = index + direction;
            if (index < 0 || other < 0 || other >= waiting.Length) { RefuseUnchanged(context); return; }
            var order = _snapshot.StartOrder.ToArray();
            var first = Array.IndexOf(order, bib);
            var second = Array.IndexOf(order, waiting[other]);
            (order[first], order[second]) = (order[second], order[first]);
            await AppendDecisionAsync(new(DecisionKind.StartOrder, StartOrder: string.Join(',', order)),
                context.Operator, $"Move Bib {bib} in start order", context);
            _expected[0] = 0;
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    public async Task MoveWaitingToNextAsync(int bib, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot is null || !RaceFlow.Waiting(_snapshot).Any(x => x.Bib == bib))
            { throw new DomainValidationException("Choose a waiting starter."); }
            RejectForerunnerMove(bib);
            var order = _snapshot.StartOrder.ToList();
            order.Remove(bib);
            var next = RaceFlow.Waiting(_snapshot).FirstOrDefault(x => x.Bib != bib && !x.IsForerunner)?.Bib;
            order.Insert(next is null ? 0 : order.IndexOf(next.Value), bib);
            await AppendDecisionAsync(new(DecisionKind.StartOrder, StartOrder: string.Join(',', order)),
                context.Operator, $"Move Bib {bib} to next start", context);
            _expected[0] = _held[0] ? 0 : bib;
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    public async Task MoveWaitingRelativeAsync(int bib, int targetBib, bool visuallyAbove,
        CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await _state.WaitAsync(ct);
        try
        {
            CheckCorrection(context);
            if (_snapshot is null || bib == targetBib) { RefuseUnchanged(context); return; }
            RejectForerunnerMove(bib); RejectForerunnerMove(targetBib);
            var waiting = RaceFlow.Waiting(_snapshot);
            if (!waiting.Any(x => x.Bib == bib) || !waiting.Any(x => x.Bib == targetBib))
            { throw new DomainValidationException("The start queue changed. Drag the competitor again."); }
            var order = _snapshot.StartOrder.ToList();
            order.Remove(bib);
            // At start is displayed in reverse: visually above means later in the starting order.
            order.Insert(order.IndexOf(targetBib) + (visuallyAbove ? 1 : 0), bib);
            await AppendDecisionAsync(new(DecisionKind.StartOrder, StartOrder: string.Join(',', order)),
                context.Operator, $"Move Bib {bib} {(visuallyAbove ? "above" : "below")} Bib {targetBib} at start", context);
            _expected[0] = 0;
            AdvanceQueues();
        }
        finally { _state.Release(); }
    }

    // Forerunners keep their own order ahead of the competitors; they are reordered in the forerunner list.
    private static void RejectForerunnerMove(int bib)
    {
        if (TimingForerunner.IsKey(bib))
        { throw new DomainValidationException("Forerunners start in their listed order before the competitors. Change their order in Forerunners."); }
    }

    public Task ExpectAsync(int channel, int? bib, bool held = false, CancellationToken ct = default)
        => SetPositionAsync(channel, bib, held, requireResumed: false, ct);

    public Task ExpectFromClientAsync(int channel, int bib, CancellationToken ct = default)
        => SetPositionAsync(channel, bib, held: false, requireResumed: true, ct);

    private async Task SetPositionAsync(int channel, int? bib, bool held, bool requireResumed, CancellationToken ct)
    {
        await _state.WaitAsync(ct);
        try { SetPosition(channel, bib, held, requireResumed); }
        finally { _state.Release(); }
    }

    private void SetPosition(int channel, int? bib, bool held, bool requireResumed)
    {
        if (_snapshot is null || channel < 0 || channel >= 2 + _list!.Plan.Competition.IntermediateCount)
        { throw new DomainValidationException("Choose a timing position in this run."); }
        if (requireResumed && _held[channel])
        { throw new TimingBlockedException("This position is on HOLD. Resume it before choosing the expected competitor."); }
        if (bib is not null && !RaceFlow.Expected(_snapshot, channel).Any(x => x.Bib == bib))
        { throw new DomainValidationException("Choose a competitor waiting at this timing position."); }
        _expected[channel] = held ? 0 : bib ?? 0; _held[channel] = held;
        AdvanceQueues();
        PositionChanged();
    }

    public async Task HoldAllAsync(CancellationToken ct = default)
    {
        await _state.WaitAsync(ct);
        try
        {
            if (_snapshot is null || _list is null) { throw new DomainValidationException("Choose a timing run first."); }
            for (var channel = 0; channel < 2 + _list.Plan.Competition.IntermediateCount; channel++)
            { _expected[channel] = 0; _held[channel] = true; }
            AdvanceQueues();
            PositionChanged();
        }
        finally { _state.Release(); }
    }

    private void ReconcileCorrectedQueue(TimingDecision before, TimingDecision after)
    {
        if (after.Kind == DecisionKind.StartOrder) { _expected[0] = 0; }
        if (!_followOrder && _snapshot is not null)
        {
            // Undoing a return-to-start can make the armed starter ineligible again.
            for (var channel = 0; channel < _expected.Length; channel++)
            { if (_expected[channel] != 0 && !RaceFlow.Expected(_snapshot, channel).Any(x => x.Bib == _expected[channel])) { _expected[channel] = 0; } }
        }
        if (_followOrder && _snapshot is not null && before.Kind == DecisionKind.Assignment && before.Bib is { } bib && after.Bib != bib)
        {
            var observation = _snapshot.Observations.FirstOrDefault(x => x.Observation.Key == before.ObservationKey)?.Observation;
            if (observation?.Channel is { } channel && channel < _expected.Length && !_held[channel]
                && RaceFlow.Expected(_snapshot, channel).Any(x => x.Bib == bib)) { _expected[channel] = bib; }
        }
        AdvanceQueues();
    }

    private void AdvanceQueues()
    {
        if (!_followOrder || _snapshot is null) { return; }
        for (var channel = 0; channel < 2 + _list!.Plan.Competition.IntermediateCount; channel++)
        {
            if (_held[channel]) { _expected[channel] = 0; continue; }
            var queue = RaceFlow.Expected(_snapshot, channel);
            if (!queue.Any(x => x.Bib == _expected[channel])) { _expected[channel] = queue.Count == 0 ? 0 : queue[0].Bib; }
        }
    }

    // Disconnect and window close can overlap; concurrent callers share the stop that is already running.
    public Task StopAsync()
    {
        lock (_stopGate)
        {
            if (_stopping is { IsCompleted: false } running) { return running; }
            return _stopping = StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        if (_producer is null) { return; }
        Volatile.Write(ref _stopRequested, true);
        _readCancellation!.Cancel();
        if (Fault is not null) { throw new SeriesFileException(Fault); }
        var drain = Task.WhenAll(_producer, _writer!);
        var completed = await Task.WhenAny(drain, _failed.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        if (completed != drain) { throw new SeriesFileException(Fault ?? "Received times are still being saved. Keep the file open."); }
        await drain;
        var closeErrors = new List<string>();
        foreach (var source in _sources)
        {
            // Received data is already durable; a device that fails to close must not keep the others open.
            try { await source.DisposeAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { closeErrors.Add(ex.Message); }
        }
        _sources = []; _producer = _writer = null;
        Volatile.Write(ref _stopRequested, false);
        _readCancellation.Dispose(); _readCancellation = null;
        _connection = "Disconnected · received data saved"
            + (closeErrors.Count == 0 ? "" : " · a device did not close cleanly: " + string.Join("; ", closeErrors));
        _runningClock.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _state.Dispose();
    }
}
