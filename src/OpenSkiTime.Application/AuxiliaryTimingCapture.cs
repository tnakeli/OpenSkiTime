using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum AuxiliaryTimingRole { B, HandStart, HandFinish }

public sealed record AuxiliaryCaptureSession(CaptureSession Capture, AuxiliaryTimingRole Role, bool Live);
public sealed record AuxiliaryTimingObservation(AuxiliaryTimingRole Role, bool Live, TimingObservation Observation)
{
    public DateTimeOffset? ReceivedAt { get; init; }
}
public sealed record AuxiliaryTimingData(Guid ListId, IReadOnlyList<AuxiliaryCaptureSession> Sessions,
    IReadOnlyList<RawTimingPacket> Packets)
{
    // When each start list of the series was being timed (RunWindows). Empty: no reading is set aside as another run's.
    public IReadOnlyList<RunWindow> Windows { get; init; } = [];

    // Evidence for a run: simulated or replayed auxiliary sessions belong to training runs only. Their raw records stay in
    // the file, but they never supply evidence (report samples, EET) for a run timed with real devices.
    public AuxiliaryTimingData ForRun(bool trainingRun) => trainingRun ? this : this with
    {
        Sessions = Sessions.Where(x => !x.Capture.Options.Simulation).ToArray(),
        Packets = Packets.Where(p => Sessions.Any(s => s.Capture.Id == p.SessionId && !s.Capture.Options.Simulation)).ToArray()
    };

    public IReadOnlyList<AuxiliaryTimingObservation> Decode(ITimingDecoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var result = new List<AuxiliaryTimingObservation>();
        foreach (var session in Sessions)
        {
            AuxiliaryTimingValidation.Validate(session.Role, session.Capture.Options);
            var decoders = new StreamDecoders();
            var prior = Packets.Where(x => x.SessionId == session.Capture.Id && TimingProtocols.IsPriorRun(x.Protocol)).Select(x => x.Sequence).ToHashSet();
            foreach (var packet in Packets.Where(x => x.SessionId == session.Capture.Id).OrderBy(x => x.Sequence))
            {
                var superseded = new List<TimingObservation>();
                var decoder = decoders.For(factory, session.Capture, packet, superseded);
                result.AddRange(superseded.Where(x => x.Memory is null).Select(x => Wrap(session, x, Windows, prior)));
                result.AddRange(TimingReplay.Decode(decoder, packet).Select(x => Wrap(session, x, Windows, prior) with { ReceivedAt = packet.ReceivedAt }));
            }
            result.AddRange(decoders.Complete().Where(x => x.Memory is null).Select(x => Wrap(session, x, Windows, prior)));
            if (!session.Capture.CleanStop)
            {
                result.Add(Wrap(session, new($"{session.Capture.Id:N}:interrupted", session.Capture.Id, 0,
                    session.Capture.Options.Endpoint, $"interrupted:{session.Capture.Id:N}", ObservationKind.Invalid,
                    null, null, 0, null, false, "", "Auxiliary capture did not close cleanly. Review device memory for missing evidence.")));
            }
        }
        return result;
    }

    internal static AuxiliaryTimingObservation Wrap(AuxiliaryCaptureSession session, TimingObservation observation,
        IReadOnlyList<RunWindow>? windows = null, IReadOnlySet<long>? prior = null)
    {
        observation = MarkPrior(observation, prior);
        // A hand source may map one physical channel to both options. Its role fixes the timing position.
        if (session.Role != AuxiliaryTimingRole.B && observation.Channel is 0 or 1)
        { observation = observation with { Channel = session.Role == AuxiliaryTimingRole.HandStart ? 0 : 1 }; }
        // ALGE Results reads its history again from the receive-from time (regular checks, reconnects, reopening Timing,
        // returning to a run), so a session can receive triggers of another run. Kept as raw input, never evidence here.
        if (windows is { Count: > 0 } && ReadsHistoryAgain(session.Capture.Options) && observation.Kind == ObservationKind.Impulse
            && observation.SourceInstantTicks is { } instant && RunWindows.BelongsToAnotherRun(windows, session.Capture.ListId, instant))
        {
            observation = observation with { Kind = ObservationKind.Information,
                Message = observation.Message + " · read again from the history of another run; kept as raw input only" };
        }
        return new(session.Role, session.Live, observation);
    }

    // A line that began in input received while the previous run was still active is kept for review, never evidence.
    internal static TimingObservation MarkPrior(TimingObservation observation, IReadOnlySet<long>? prior)
        => prior is { Count: > 0 } && prior.Contains(observation.ContentSequence ?? observation.PacketSequence) && observation.Kind != ObservationKind.Invalid
            ? observation with { Kind = ObservationKind.Invalid,
                Message = "Received while the previous run was still active (the run change was waiting for storage); kept for review, not evidence of this run: " + observation.Message }
            : observation;

    // Only ALGE Results reads device history again, so only its readings can belong to another run.
    public static bool ReadsHistoryAgain(CaptureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Device == TimingSourceTypes.AlgeResultsLabel;
    }
}

// A time window in which a start list was being timed: one capture session of timing system A or of a supporting clock.
public sealed record RunWindow(Guid ListId, DateTimeOffset From, DateTimeOffset? To);

public static class RunWindows
{
    // A session without a recorded end (still running, or interrupted) lasts until a session of another start list starts.
    public static IReadOnlyList<RunWindow> From(IEnumerable<(Guid ListId, DateTimeOffset StartedAt, DateTimeOffset? StoppedAt)> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var all = sessions.ToArray();
        return all.Select(x => new RunWindow(x.ListId, x.StartedAt, x.StoppedAt
                ?? all.Where(o => o.ListId != x.ListId && o.StartedAt > x.StartedAt).Select(o => (DateTimeOffset?)o.StartedAt).Min()))
            .OrderBy(x => x.From).ThenBy(x => x.ListId).ToArray();
    }

    // A reading taken while another start list was being timed, and while this one was not, belongs to that other run.
    // Readings outside every window (before timing started, between runs) stay with the run that received them.
    public static bool BelongsToAnotherRun(IReadOnlyList<RunWindow> windows, Guid listId, long utcTicks)
    {
        ArgumentNullException.ThrowIfNull(windows);
        bool Inside(RunWindow w) => w.From.UtcTicks <= utcTicks && (w.To is not { } to || utcTicks < to.UtcTicks);
        return windows.Any(w => w.ListId != listId && Inside(w)) && !windows.Any(w => w.ListId == listId && Inside(w));
    }
}

public static class AuxiliaryTimingValidation
{
    public static void Validate(AuxiliaryTimingRole role, CaptureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(role)) { throw new DomainValidationException("Choose B, hand start or hand finish."); }
        if (options.Routes is not null)
        {
            // One device of a multi-device B Clock maps B start and/or B finish only.
            options.Validate();
            if (options.Routes.Any(x => x.Position is not (0 or 1)))
            { throw new DomainValidationException("Auxiliary report capture uses start and finish channels only."); }
            return;
        }
        // Separate hand clocks need only a single mapped channel; the decoder still uses the original options.
        var validation = role != AuxiliaryTimingRole.B && options.StartChannel == options.FinishChannel
            ? options with { FinishChannel = (options.StartChannel + 1) % 9, IntermediateChannels = [] } : options;
        validation.Validate();
        if (options.IntermediateChannels is null || options.IntermediateChannels.Length != 0)
        { throw new DomainValidationException("Auxiliary report capture uses start and finish channels only."); }
    }
}

public interface IAuxiliaryTimingStore
{
    Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(Guid listId, CancellationToken ct = default);
    Task<AuxiliaryCaptureSession> BeginAuxiliaryCaptureAsync(Guid listId, AuxiliaryTimingRole role,
        CaptureOptions options, string operatorName, DateTimeOffset at, bool live, CancellationToken ct = default);
    Task AppendAuxiliaryRawAsync(RawTimingPacket packet, CancellationToken ct = default);
    Task EndAuxiliaryCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default);
    Task<AuxiliaryCaptureSession> SwitchAuxiliaryCaptureAsync(Guid sessionId, Guid listId, DateTimeOffset at,
        CancellationToken ct = default) => throw new NotSupportedException("This auxiliary store cannot switch runs during capture.");
    async Task<IReadOnlyList<AuxiliaryCaptureSession>> SwitchAuxiliaryCaptureGroupAsync(IReadOnlyList<Guid> previousSessionIds,
        Guid listId, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(previousSessionIds);
        if (previousSessionIds.Count != 1) { throw new NotSupportedException("This store cannot switch several auxiliary devices together."); }
        return [await SwitchAuxiliaryCaptureAsync(previousSessionIds[0], listId, at, ct)];
    }
    // Every capture session of the series (A and supporting clocks) as RunWindows. Session metadata only.
    Task<IReadOnlyList<RunWindow>> ReadRunWindowsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RunWindow>>([]);
}

public sealed record AuxiliaryCaptureState(AuxiliaryTimingRole Role, Guid? ListId, bool IsActive, bool Live,
    string Connection, string? Fault, int Pending, long SavedPackets, IReadOnlyList<AuxiliaryTimingObservation> Observations)
{
    public Guid? SessionId { get; init; }
    public CaptureOptions? Options { get; init; }
    // Every device session of this role's capture (one per physical connection).
    public IReadOnlyList<CaptureOptions> AllOptions { get; init; } = [];
    // Latest impulse per physical device channel (Settings signal monitor).
    public IReadOnlyList<TimingSignal> Signals { get; init; } = [];
    // False once every device source of an active capture has ended (transport failure or a completed source): the
    // capture still holds its saved input but receives nothing until it is reconnected.
    public bool IsReceiving { get; init; }
    public bool IsStopping { get; init; }
    // ALGE Results readings are held back (saved, not shown) until the run windows can be read again (RunWindows).
    public bool EvidenceHeld { get; init; }
}

// Auxiliary input has no path to TimingEngine, race assignments or result publication.
public sealed class AuxiliaryTimingWorkspace(IAuxiliaryTimingStore store, ITimingDecoderFactory decoders,
    TimeProvider? clock = null) : IAsyncDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<AuxiliaryTimingRole, Capture> _captures = new();
    private readonly OrderedGate _lifecycle = new(GateLevel.Timing);
    public bool IsActive => _captures.Values.Any(x => x.IsActive);
    public AuxiliaryCaptureState State(AuxiliaryTimingRole role) => _captures.TryGetValue(role, out var capture)
        ? capture.State : new(role, null, false, false, "Disconnected", null, 0, 0, []);
    public Task<AuxiliaryTimingData> ReadAsync(Guid listId, CancellationToken ct = default)
        => store.ReadAuxiliaryTimingAsync(listId, ct);

    public Task StartAsync(Guid listId, AuxiliaryTimingRole role, ITimingSource source, CaptureOptions options,
        string operatorName, bool live = true, CancellationToken ct = default)
        => StartAsync(listId, role, [new TimingSourceInput(source, options)], operatorName, live, ct);

    public async Task StartAsync(Guid listId, AuxiliaryTimingRole role, IReadOnlyList<TimingSourceInput> inputs,
        string operatorName, bool live = true, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0) { throw new DomainValidationException("Choose at least one auxiliary device."); }
        foreach (var input in inputs)
        {
            ArgumentNullException.ThrowIfNull(input?.Source);
            AuxiliaryTimingValidation.Validate(role, input.Options);
        }
        if (inputs.Count > 1 && (inputs.Any(x => x.Options.ClockGroup is null) || inputs.Select(x => x.Options.ClockGroup).Distinct().Count() != 1))
        { throw new DomainValidationException("Several auxiliary devices must share one capture group."); }
        await _lifecycle.WaitAsync(ct);
        try
        {
            if (_captures.TryGetValue(role, out var old) && old.IsActive)
            { throw new DomainValidationException("Disconnect and drain this auxiliary source before reconnecting it."); }
            var sessions = new List<AuxiliaryCaptureSession>();
            try
            {
                foreach (var input in inputs)
                { sessions.Add(await store.BeginAuxiliaryCaptureAsync(listId, role, input.Options, operatorName, _clock.GetUtcNow(), live, ct)); }
            }
            catch
            {
                // Close sessions opened before the failure so no half-started capture keeps file ownership.
                foreach (var session in sessions)
                {
                    try { await store.EndAuxiliaryCaptureAsync(session.Capture.Id, _clock.GetUtcNow(), CancellationToken.None); }
                    catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException) { /* reported by the original failure */ }
                }
                throw;
            }
            var capture = new Capture(store, decoders, _clock, sessions.ToArray(), inputs.Select(x => x.Source).ToArray());
            if (sessions.Any(x => x.Live && AuxiliaryTimingData.ReadsHistoryAgain(x.Capture.Options)))
            { await capture.RefreshWindowsAsync(); }
            _captures[role] = capture;
            capture.Start();
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync(AuxiliaryTimingRole role)
    {
        await _lifecycle.WaitAsync();
        try { if (_captures.TryGetValue(role, out var capture)) { await capture.StopAsync(); } }
        finally { _lifecycle.Release(); }
    }

    public async Task SwitchRunAsync(AuxiliaryTimingRole role, Guid listId, CancellationToken ct = default)
    {
        Capture? capture;
        await _lifecycle.WaitAsync(ct);
        try
        {
            _captures.TryGetValue(role, out capture);
        }
        finally { _lifecycle.Release(); }
        // A fragmented device message may need later input. Never retain the lifecycle lock while waiting:
        // stopping the source must still drain it and resolve a pending switch.
        if (capture?.IsActive == true) { await capture.SwitchRunAsync(listId, ct); }
    }

    public async Task StopAllAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            // Signal every source before waiting, including when one source requires storage recovery.
            foreach (var capture in _captures.Values) { capture.RequestStop(); }
            await Task.WhenAll(_captures.Values.Select(x => x.StopAsync()));
        }
        finally { _lifecycle.Release(); }
    }

    // Signals a source to stop receiving without waiting for its drain, so several sources stop together. StopAsync still
    // has to be awaited to drain and close it.
    public void RequestStop(AuxiliaryTimingRole role)
    { if (_captures.TryGetValue(role, out var capture)) { capture.RequestStop(); } }

    public void RetryStorage(AuxiliaryTimingRole role)
    { if (_captures.TryGetValue(role, out var capture)) { capture.RetryStorage(); } }
    public async ValueTask DisposeAsync() { await StopAllAsync(); _lifecycle.Dispose(); }

    private sealed class Capture(IAuxiliaryTimingStore store, ITimingDecoderFactory factory,
        TimeProvider clock, AuxiliaryCaptureSession[] sessions, ITimingSource[] sources) : IAsyncDisposable
    {
        private sealed record RunChange(Guid ListId, TaskCompletionSource Completion);
        private sealed record CaptureInput(TransportPacket? Packet = null, int Source = 0, RunChange? Change = null) : IQueuedTimingInput;
        private readonly Channel<CaptureInput> _queue = Channel.CreateBounded<CaptureInput>(
            new BoundedChannelOptions(2048) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly CancellationTokenSource _cancel = new();
        private readonly StreamDecoders _decoders = new();
        private readonly List<AuxiliaryTimingObservation> _observations = [];
        private readonly object _viewGate = new();
        private readonly string[] _connections = Enumerable.Repeat("Connecting…", sources.Length).ToArray();
        private readonly ConcurrentDictionary<(string, int), TimingSignal> _signals = new();
        private AuxiliaryTimingObservation[] _shown = [];
        private Task? _producer;
        private Task? _writer;
        private TaskCompletionSource _retry = NewSignal();
        private TaskCompletionSource _failed = NewSignal();
        private string? _fault;
        private string? _stopped;
        private int _pending;
        private long _saved;
        public bool IsActive => _producer is not null;
        private string Connection => _stopped ?? (_connections.Length == 1 ? Volatile.Read(ref _connections[0])
            : string.Join(" · ", _connections.Select((x, i) => $"{sessions[i].Capture.Options.Device} · {sessions[i].Capture.Options.Endpoint.Trim()}: {Volatile.Read(ref _connections[i])}")));
        public AuxiliaryCaptureState State
        {
            get
            {
                lock (_viewGate)
                {
                    return new(sessions[0].Role, sessions[0].Capture.ListId, IsActive, sessions[0].Live,
                        Connection, Volatile.Read(ref _fault), Volatile.Read(ref _pending),
                        Interlocked.Read(ref _saved), Volatile.Read(ref _shown))
                        { SessionId = sessions[0].Capture.Id, Options = sessions[0].Capture.Options,
                          AllOptions = sessions.Select(x => x.Capture.Options).ToArray(), Signals = IsActive ? _signals.Values.ToArray() : [],
                          IsReceiving = _producer is { IsCompleted: false } && !_cancel.IsCancellationRequested,
                          IsStopping = IsActive && _cancel.IsCancellationRequested,
                          EvidenceHeld = !Volatile.Read(ref _windowsKnown) };
                }
            }
        }
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Start()
        {
            _writer = Task.Run(async () =>
            {
                OrderedGate.StartOwnWork();
                try { await WriteAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _fault = "Auxiliary processing stopped. Keep this file open and preserve device memory for recovery.";
                    _failed.TrySetResult(); _cancel.Cancel(); throw;
                }
            });
            var remaining = sources.Length;
            _producer = Task.WhenAll(Enumerable.Range(0, sources.Length).Select(index => Task.Run(async () =>
            {
                OrderedGate.StartOwnWork();
                var endpoint = sessions[index].Capture.Options.Endpoint;
                try
                {
                    await sources[index].ReceiveAsync(async packet =>
                    {
                        if (packet.Bytes.Length > 4_000_000) { throw new IOException("Device frame exceeds the capture size limit."); }
                        Interlocked.Increment(ref _pending);
                        await _queue.Writer.WriteAsync(new(Packet: packet with
                        { Bytes = packet.Bytes.ToArray(), ReceivedAt = packet.ReceivedAt ?? clock.GetUtcNow(),
                          Monotonic = packet.Monotonic ?? System.Diagnostics.Stopwatch.GetTimestamp() }, Source: index));
                    }, status => Volatile.Write(ref _connections[index], status), _cancel.Token);
                    if (!_cancel.IsCancellationRequested) { Volatile.Write(ref _connections[index], "Source completed · disconnect to finish capture"); }
                }
                catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Volatile.Write(ref _connections[index], "Auxiliary source disconnected · check its connection");
                    Interlocked.Increment(ref _pending);
                    await _queue.Writer.WriteAsync(new(Packet: new("transport-status", endpoint, "failure",
                        Encoding.UTF8.GetBytes("Auxiliary transport interrupted. Check device history for missing evidence."), clock.GetUtcNow()), Source: index));
                }
                finally { if (Interlocked.Decrement(ref remaining) == 0) { _queue.Writer.TryComplete(); } }
            })));
        }

        private async Task WriteAsync()
        {
            var sequences = new long[sessions.Length];
            RunChange? change = null;
            // When the last run change became durable (monotonic). Input received before it but written after it (it
            // waited while the change waited for storage) arrived while the previous run was active: it is journalled in
            // the new run unchanged, marked as such, and a line that begins in it is never evidence of the new run.
            var switchedAt = long.MinValue;
            var prior = new HashSet<long>[sessions.Length];
            for (var i = 0; i < prior.Length; i++) { prior[i] = []; }
            await foreach (var input in DisplayReadings.ForJournal(_queue.Reader.ReadAllAsync(), sessions.Length,
                _ => _decoders.HasPendingInput, amount => Interlocked.Add(ref _pending, amount)))
            {
                if (input.Change is { } requested)
                {
                    if (change is null) { change = requested; }
                    else { requested.Completion.TrySetException(new SeriesFileException("An auxiliary run change is already waiting for the current device message.")); }
                }
                if (input.Packet is { } received)
                {
                    var packet = received.Monotonic is { } at && at < switchedAt && received.Protocol != "transport-status"
                        ? received with { Protocol = received.Protocol + TimingProtocols.PriorRunSuffix } : received;
                    var session = sessions[input.Source];
                    var raw = new RawTimingPacket(session.Capture.Id, ++sequences[input.Source], packet.ReceivedAt ?? clock.GetUtcNow(),
                        packet.Protocol, packet.Source, packet.Stream, packet.Bytes);
                    await DurableAsync(() => store.AppendAuxiliaryRawAsync(raw));
                    if (TimingProtocols.IsPriorRun(raw.Protocol)) { prior[input.Source].Add(raw.Sequence); }
                    Interlocked.Increment(ref _saved); Interlocked.Decrement(ref _pending);
                    var superseded = new List<TimingObservation>();
                    var decoder = _decoders.For(factory, session.Capture, raw, superseded);
                    var decoded = TimingReplay.Decode(decoder, raw, includeInformation: true);
                    TimingSignals.Record(_signals, session.Capture.Options, decoded, raw.ReceivedAt);
                    if (!_windowsKnown) { await RefreshWindowsAsync(sessions); }
                    var historyReader = AuxiliaryTimingData.ReadsHistoryAgain(session.Capture.Options);
                    // A printed device memory is no supporting-clock evidence; its records stay in the raw input only.
                    foreach (var observation in superseded.Where(x => x.Memory is null).Select(x => (Observation: x, ReceivedAt: (DateTimeOffset?)null))
                        .Concat(decoded.Select(x => (Observation: x, ReceivedAt: (DateTimeOffset?)raw.ReceivedAt))))
                    {
                        // Input received before a delayed run change is kept for review first (it is then no impulse to hold).
                        var own = AuxiliaryTimingData.MarkPrior(observation.Observation, prior[input.Source]);
                        // Without the run windows an ALGE Results impulse may be another run's: it waits, saved, until they load.
                        if (!_windowsKnown && historyReader && own.Kind == ObservationKind.Impulse) { _held.Add((session, own, observation.ReceivedAt)); continue; }
                        var wrapped = AuxiliaryTimingData.Wrap(session, own, _windows) with { ReceivedAt = observation.ReceivedAt };
                        if (wrapped.Observation.Kind != ObservationKind.Information || observation.ReceivedAt is null) { _observations.Add(wrapped); }
                    }
                    ReleaseHeld();
                    packet.Processed?.TrySetResult();
                }
                if (change is not null && !_decoders.HasPendingInput)
                {
                    try
                    {
                        var previousIds = sessions.Select(x => x.Capture.Id).ToArray();
                        var changedAt = clock.GetUtcNow();
                        var target = change.ListId;
                        AuxiliaryCaptureSession[] nextSessions = [];
                        await DurableAsync(async () => nextSessions =
                            (await store.SwitchAuxiliaryCaptureGroupAsync(previousIds, target, changedAt)).ToArray());
                        switchedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        foreach (var set in prior) { set.Clear(); }
                        _decoders.Clear(); _observations.Clear(); _held.Clear(); Array.Clear(sequences);
                        if (nextSessions.Any(x => AuxiliaryTimingData.ReadsHistoryAgain(x.Capture.Options))) { await RefreshWindowsAsync(nextSessions); }
                        lock (_viewGate)
                        {
                            sessions = nextSessions;
                            Interlocked.Exchange(ref _saved, 0); Volatile.Write(ref _shown, []);
                        }
                        change.Completion.TrySetResult();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { change.Completion.TrySetException(ex); }
                    finally { change = null; }
                }
            }
            change?.Completion.TrySetException(new SeriesFileException("The auxiliary source stopped partway through a message; its run was not changed."));
            foreach (var observation in _decoders.Complete().Where(x => x.Memory is null))
            {
                var index = Array.FindIndex(sessions, x => x.Capture.Id == observation.SessionId);
                _observations.Add(AuxiliaryTimingData.Wrap(sessions[index], observation, _windows, prior[index]));
            }
            Volatile.Write(ref _shown, _observations.ToArray());
            foreach (var session in sessions) { await DurableAsync(() => store.EndAuxiliaryCaptureAsync(session.Capture.Id, clock.GetUtcNow())); }
        }

        private IReadOnlyList<RunWindow> _windows = [];
        private bool _windowsKnown = true;
        private readonly List<(AuxiliaryCaptureSession Session, TimingObservation Observation, DateTimeOffset? ReceivedAt)> _held = [];

        // The windows of every run, this capture's open session included. Until they can be read (storage fault, or a view
        // without this capture's open session), ALGE Results impulses are held back rather than shown as this run's.
        public async Task RefreshWindowsAsync(IReadOnlyList<AuxiliaryCaptureSession>? current = null)
        {
            current ??= sessions;
            try
            {
                var windows = await store.ReadRunWindowsAsync();
                var known = current.All(s => windows.Any(w => w.ListId == s.Capture.ListId && w.To is null));
                _windows = known ? windows : [];
                Volatile.Write(ref _windowsKnown, known);
            }
            catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException)
            { _windows = []; Volatile.Write(ref _windowsKnown, false); }
        }

        // Held impulses are classified once the windows are known, in their received order.
        private void ReleaseHeld()
        {
            if (_windowsKnown && _held.Count > 0)
            {
                foreach (var (session, observation, receivedAt) in _held)
                {
                    var wrapped = AuxiliaryTimingData.Wrap(session, observation, _windows) with { ReceivedAt = receivedAt };
                    if (wrapped.Observation.Kind != ObservationKind.Information) { _observations.Add(wrapped); }
                }
                _held.Clear();
            }
            Volatile.Write(ref _shown, _observations.ToArray());
        }

        public async Task SwitchRunAsync(Guid listId, CancellationToken ct)
        {
            if (sessions[0].Capture.ListId == listId) { return; }
            if (!sessions[0].Live) { throw new DomainValidationException("Temporary evidence imports remain in their selected run."); }
            var producer = _producer; var writer = _writer;
            if (producer is null || writer is null || producer.IsCompleted || _fault is not null)
            { throw new SeriesFileException("Check the auxiliary source before changing its timing run."); }
            // Input a source already received (a device helper's buffer) belongs to the run being left: it is queued first.
            foreach (var ordered in sources.OfType<IOrderedTimingSource>())
            {
                try { await ordered.DeliverReceivedAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct); }
                catch (TimeoutException ex)
                { throw new SeriesFileException("The auxiliary source did not deliver the input it already received; its run was not changed. Check the source and try again.", ex); }
                catch (IOException ex)
                { throw new SeriesFileException("The auxiliary source was interrupted; its run was not changed. " + ex.Message, ex); }
            }
            var change = new RunChange(listId, NewSignal());
            try { await _queue.Writer.WriteAsync(new(Change: change), ct); }
            catch (ChannelClosedException ex) { throw new SeriesFileException("The auxiliary source stopped before its run could change.", ex); }
            if (await Task.WhenAny(change.Completion.Task, writer) != change.Completion.Task)
            { throw new SeriesFileException("The auxiliary source stopped before its run could change."); }
            await change.Completion.Task;
        }

        private async Task DurableAsync(Func<Task> write)
        {
            while (true)
            {
                try { await write(); return; }
                catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException)
                {
                    _retry = NewSignal();
                    _fault = "AUXILIARY INPUT NOT SAVED. Check storage, then retry. Keep this file open.";
                    _failed.TrySetResult();
                    await _retry.Task;
                }
            }
        }

        public void RetryStorage()
        {
            if (_fault is null || _writer?.IsFaulted == true) { return; }
            _failed = NewSignal(); _fault = null; _retry.TrySetResult();
        }
        public void RequestStop()
        {
            if (!IsActive) { return; }
            try { _cancel.Cancel(); }
            catch (ObjectDisposedException) { /* already stopped and drained */ }
        }
        public async Task StopAsync()
        {
            if (_producer is null) { return; }
            RequestStop();
            if (_fault is not null) { throw new SeriesFileException(_fault); }
            var drain = Task.WhenAll(_producer, _writer!);
            if (await Task.WhenAny(drain, _failed.Task, Task.Delay(TimeSpan.FromSeconds(15))) != drain)
            { throw new SeriesFileException(_fault ?? "Auxiliary capture is still draining. Keep the file open and retry disconnect."); }
            await drain;
            foreach (var source in sources)
            {
                try { await source.DisposeAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* received data is already durable */ }
            }
            _producer = _writer = null;
            _cancel.Dispose();
            _stopped = "Disconnected · received data saved";
        }
        public ValueTask DisposeAsync() => new(StopAsync());
    }
}
