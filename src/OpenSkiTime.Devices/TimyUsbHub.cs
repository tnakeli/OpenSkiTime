using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace OpenSkiTime.Devices;

/// <summary>One output line of the Timy USB host: kind (S, C, N, I, T, D, E, F), Timy instance ID or empty, text, and the
/// packet's receive time. An N line's text is the serial number the Timy reported, or empty when it did not answer; an I
/// line's the number printed under it and its program version, separated by a tab. T, C and D lines carry the instant the host received the SDK event (UTC ticks before the text),
/// so time spent in the output pipe or behind other lines does not count; otherwise it is when the line was read.</summary>
internal sealed record TimyHostLine(string Kind, string Id, string Text, DateTimeOffset ReceivedAt)
{
    /// <summary>The helper's monotonic receive stamp (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>), when it sent one.</summary>
    public long? Monotonic { get; init; }
    /// <summary>On a C line for a Timy chosen by serial number: the number this Timy reported, empty when it did not answer.</summary>
    internal string? Serial { get; init; }
    /// <summary>On a C line: input of this Timy from before its serial number was known no longer fitted and is missing.</summary>
    internal bool Incomplete { get; init; }
    /// <summary>Another Timy's connection notice: status only, queued outside the timing-data backlog.</summary>
    internal bool Notice { get; init; }

    public static TimyHostLine? Parse(string line, DateTimeOffset readAt)
    {
        var parts = line.Split('\t', 3);
        if (parts.Length != 3) { return null; }
        var text = parts[2];
        if (parts[0] is "T" or "C" or "D" && Number(ref text) is { } ticks && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks)
        {
            var monotonic = Number(ref text);
            return new(parts[0], parts[1], text, new DateTimeOffset(ticks, TimeSpan.Zero)) { Monotonic = monotonic };
        }
        return new(parts[0], parts[1], text, readAt);
    }

    // A leading "digits<TAB>" field, taken off the text.
    private static long? Number(ref string text)
    {
        var tab = text.IndexOf('\t', StringComparison.Ordinal);
        if (tab <= 0 || !long.TryParse(text.AsSpan(0, tab), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)) { return null; }
        text = text[(tab + 1)..];
        return value;
    }
}

/// <summary>A running Timy USB host process: its output lines and its input.</summary>
internal interface ITimyUsbHost : IDisposable
{
    /// <summary>The next output line, or null once the host has ended.</summary>
    Task<string?> ReadLineAsync();
    /// <summary>Writes one input line; ignored when the host has already ended.</summary>
    void Send(string line);
    /// <summary>Asks the host to stop and waits for it; ends it when it does not stop in time.</summary>
    Task StopAsync();
}

// ALGE's library opens every connected Timy, so a second host process finds none of them. One host per library folder
// therefore serves every Timy USB connection of the application (primary timing, B Clock, a device read), and each
// subscriber picks its own Timy by serial number or USB port. The host starts with the first subscriber and stops after the last one;
// a new host starts only after the previous one has released the devices.
internal sealed class TimyUsbHubs(Func<string, ITimyUsbHost> start, TimeProvider? time = null, int backlog = TimyUsbHubs.DefaultBacklog,
    TimeSpan? joinTimeout = null, TimeSpan? livenessInterval = null)
{
    // How often a running helper must answer a flush. A quiet Timy sends nothing, but the helper always answers: two
    // intervals without an answer mean the helper hangs, and every source fails over to a new one.
    internal TimeSpan LivenessInterval { get; } = livenessInterval ?? TimeSpan.FromSeconds(5);
    // How long a later subscriber waits for the helper to mark its join before the helper counts as not responding.
    internal TimeSpan JoinTimeout { get; } = joinTimeout ?? TimeSpan.FromSeconds(10);
    // Lines one subscriber may have waiting. Two Timys send about two lines a second, so this covers hours of stalled storage.
    public const int DefaultBacklog = 65536;
    public static TimyUsbHubs Default { get; } = new(folder => new ProcessTimyUsbHost(folder));
    internal TimeProvider Time { get; } = time ?? TimeProvider.System;
    internal int Backlog { get; } = backlog;

    private readonly object _gate = new();
    // The one hub, until its host has exited: ALGE's library opens every connected Timy, so a second host (also one
    // loading a library from another folder) would receive nothing, and a new host never starts while the old one holds them.
    private TimyUsbHub? _hub;

    // requestedId: the chosen Timy, whose input alone is buffered for this subscriber; empty for automatic selection.
    // folder: the library to load when no host runs; a running host is joined whatever library it loaded, and a changed
    // library choice applies once the last subscriber has left.
    public Task<TimyUsbSubscription> JoinAsync(string folder, string requestedId, CancellationToken ct)
        => JoinAsync(() => folder, requestedId, ct);

    /// <summary>Joins the running helper, or starts one with the library folder <paramref name="resolveFolder"/> gives: it is
    /// resolved and checked only when a helper starts, so a later library change never stops a source joining a running one.</summary>
    public async Task<TimyUsbSubscription> JoinAsync(Func<string> resolveFolder, string requestedId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolveFolder);
        while (true)
        {
            Task stopping;
            lock (_gate)
            {
                if (_hub is not { } hub)
                {
                    // The first subscriber joins before the host's output is read, so no line can pass before it.
                    var folder = resolveFolder();
                    hub = new TimyUsbHub(this, folder, start(folder));
                    _hub = hub;
                    hub.TryJoin(requestedId, out var first, out _);
                    hub.Run();
                    return first;
                }
                if (hub.TryJoin(requestedId, out var joined, out var stopped)) { return joined; }
                stopping = stopped;
            }
            await stopping.WaitAsync(ct);
        }
    }

    internal void Stopped(TimyUsbHub hub)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_hub, hub)) { _hub = null; }
        }
    }
}

internal sealed class TimyUsbHub(TimyUsbHubs hubs, string folder, ITimyUsbHost host)
{
    private readonly object _gate = new();
    private readonly List<TimyUsbSubscription> _subscribers = [];
    // Timys connected now, in connection order, and the latest general status: replayed to a later subscriber.
    private readonly List<(string Id, DateTimeOffset At)> _connected = [];
    // The serial numbers of the connected Timys that the host has announced; empty for one that did not answer.
    private readonly Dictionary<string, string> _serials = new(StringComparer.OrdinalIgnoreCase);
    // Their I lines: printed number and program version.
    private readonly Dictionary<string, string> _details = new(StringComparer.OrdinalIgnoreCase);
    // Timys whose last input ended inside a line: a subscriber joining now would receive the rest of a line it never began.
    private readonly HashSet<string> _midLine = new(StringComparer.OrdinalIgnoreCase);
    private TimyHostLine? _status;
    private Task? _stopping;
    private long _flush;
    private string? _ping; // the liveness flush not answered yet

    public string Folder { get; } = folder;

    public void Run() { _ = Task.Run(ReadAsync); _ = Task.Run(WatchAsync); }

    private async Task WatchAsync()
    {
        while (true)
        {
            await Task.Delay(hubs.LivenessInterval, hubs.Time);
            // The check and the shutdown are one decision: an answer read meanwhile keeps the helper.
            lock (_gate)
            {
                if (_stopping is not null) { return; }
                if (_ping is null) { _ping = RequestFlush(); continue; }
                Abandon(new IOException("The Timy USB helper stopped responding. Receiving starts again; check device memory/backup for impulses of this interruption."));
                return;
            }
        }
    }

    // Fails once the host is stopping; stopping then completes when it has exited.
    public bool TryJoin(string requestedId, out TimyUsbSubscription subscription, out Task stopping)
    {
        lock (_gate)
        {
            stopping = _stopping ?? Task.CompletedTask;
            if (_stopping is not null) { subscription = null!; return false; }
            // The first subscriber takes everything from the helper's start. A later one starts at its join, marked in the
            // helper's own output order (a flush answer behind every event already received): input before it belongs to
            // the subscribers then, whatever the clocks say.
            var fresh = _subscribers.Count == 0 && _connected.Count == 0 && _status is null;
            subscription = new TimyUsbSubscription(this, requestedId, hubs.Backlog, hubs.Time, fresh ? null : RequestFlush());
            if (_status is { } status) { subscription.Write(status); }
            _subscribers.Add(subscription);
            if (!fresh) { subscription.ExpectJoin(hubs.JoinTimeout); }
            return true;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // The answer arrives in the subscription after every event the host received before it.
    public string RequestFlush()
    {
        var token = Interlocked.Increment(ref _flush).ToString(CultureInfo.InvariantCulture);
        host.Send("FLUSH " + token);
        return token;
    }

    // Returns the host's stop when no subscriber is left, so the last one returns only after the Timys are released.
    public Task LeaveAsync(TimyUsbSubscription subscription)
    {
        lock (_gate)
        {
            if (_subscribers.Remove(subscription))
            {
                subscription.Complete();
                if (_subscribers.Count == 0) { StopLocked(); }
            }
            return _subscribers.Count == 0 ? _stopping ?? Task.CompletedTask : Task.CompletedTask;
        }
    }

    // Decided under the lock that also handles the join mark, so a mark that arrives in time always wins.
    public void AbandonIfStillJoining(TimyUsbSubscription subscription, Exception error)
    {
        lock (_gate) { if (subscription.IsJoining) { Abandon(error); } }
    }

    public void Abandon(Exception error)
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers) { subscriber.Complete(error); }
            _subscribers.Clear();
            StopLocked();
        }
    }

    private void StopLocked() => _stopping ??= Task.Run(async () =>
    {
        try { await host.StopAsync(); }
        finally { host.Dispose(); hubs.Stopped(this); }
    });

    private async Task ReadAsync()
    {
        try
        {
            while (await host.ReadLineAsync() is { } text)
            {
                if (TimyHostLine.Parse(text, hubs.Time.GetUtcNow()) is not { } line) { continue; }
                lock (_gate)
                {
                    switch (line.Kind)
                    {
                        case "C": if (!_connected.Any(x => Same(x.Id, line.Id))) { _connected.Add((line.Id, line.ReceivedAt)); } break;
                        case "N": _serials[line.Id] = line.Text; break;
                        case "I": _details[line.Id] = line.Text; break;
                        case "D": _connected.RemoveAll(x => Same(x.Id, line.Id)); _serials.Remove(line.Id); _details.Remove(line.Id); break;
                        case "S" when line.Id.Length == 0: _status = line; break;
                    }
                    if (line.Kind == "F" && line.Text == _ping) { _ping = null; }
                    if (line.Kind == "D") { _midLine.Remove(line.Id); }
                    if (line.Kind == "T" && TimyUsbIds.EndsInsideLine(line.Text) is { } inside)
                    { if (inside) { _midLine.Add(line.Id); } else { _midLine.Remove(line.Id); } }
                    foreach (var subscriber in _subscribers)
                    {
                        // At its join mark, a later subscriber takes the connections as they are now.
                        if (line.Kind == "F" && subscriber.JoinsAt(line.Text)) { subscriber.Joined(_connected, _serials, _details, _midLine); }
                        else { subscriber.Write(line); }
                    }
                }
            }
        }
        // Whatever ends reading, every subscriber must see the end instead of waiting for lines that never come.
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        // The host ended by itself (failure) or after the last subscriber left: every subscriber sees the end.
        lock (_gate)
        {
            foreach (var subscriber in _subscribers) { subscriber.Complete(); }
            _subscribers.Clear();
            StopLocked();
        }
    }
}

/// <summary>One capture source's view of the shared host: every line from joining on, until it leaves or the host ends.</summary>
/// <remarks>Stopping sends FLUSH at once, so the host's answer marks the end of this source's input however busy the
/// source still is with earlier lines. Every line before the answer is delivered. Only the wait for the answer is
/// limited: without it in time (or when the host ends first), the lines already here are still delivered and the source
/// reports an unconfirmed stop. A backlog beyond the limit fails this subscription only, with an error, never silently.</remarks>
internal sealed class TimyUsbSubscription(TimyUsbHub hub, string requestedId, int backlog, TimeProvider time, string? joinToken) : IAsyncDisposable
{
    // The same selection the source makes, applied before buffering: input of any other Timy cannot fill this backlog.
    // Connection lines always pass, so the source's own selection follows the same order.
    private readonly TimyUsbSelection _selection = new(requestedId);
    // Device lines may fill the backlog; flush answers (stop, barriers) have room of their own beyond it, in the same
    // order as the lines, so a full backlog never turns a control answer into an overflow.
    private const int ControlRoom = 64;
    // Another Timy connecting is a status notice: it has room of its own too (at most this many waiting, the rest left
    // out), so it never takes a slot of the timing-data backlog.
    private const int NoticeRoom = 16;
    private readonly Channel<TimyHostLine> _lines = Channel.CreateBounded<TimyHostLine>(new BoundedChannelOptions(backlog + ControlRoom + NoticeRoom)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private int _notices;
    private int _data; // device lines waiting: what the backlog limits (notices and flush answers are not counted)
    private ChannelReader<TimyHostLine>? _reader;
    private readonly object _gate = new();
    private string? _flush;
    private bool _acknowledged; // the stop's answer is in the lines, behind all input before it
    private bool _answered; // the host answered the stop; its answer may still wait for a Timy that is being asked
    private bool _completed;
    private bool _overflowed;
    // Until the join mark: nothing but general status.
    private string? _joining = joinToken;

    internal bool JoinsAt(string token) { lock (_gate) { return _joining is not null && _joining == token; } }

    // The connections and serial numbers as they are at the join, then a J line for each Timy whose current line began before it: the
    // source decodes that Timy's input as joined mid-line, so the rest of that line is kept for review, never timed.
    internal void Joined(IEnumerable<(string Id, DateTimeOffset At)> connected, IReadOnlyDictionary<string, string> serials,
        IReadOnlyDictionary<string, string> details, IEnumerable<string> midLine)
    {
        lock (_gate) { _joining = null; }
        foreach (var (id, at) in connected)
        {
            Write(new("C", id, "Connected", at));
            if (serials.TryGetValue(id, out var serial)) { Write(new("N", id, serial, at)); }
            if (details.TryGetValue(id, out var detail)) { Write(new("I", id, detail, at)); }
        }
        foreach (var id in midLine) { Write(new("J", id, "", time.GetUtcNow())); }
    }

    internal bool IsJoining { get { lock (_gate) { return _joining is not null && !_completed; } } }

    // Barriers the source has asked for: a flush answer that passes once the source has handled every line before it.
    private readonly Dictionary<string, TaskCompletionSource> _barriers = [];
    private bool _released;

    internal Task RequestBarrier()
    {
        lock (_gate)
        {
            // The source has passed on every line it will; if it ended by an interruption, the barrier fails with it.
            if (_released) { return _releasedBy is { } error ? Task.FromException(error) : Task.CompletedTask; }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Ended (the helper stopped, or this backlog overflowed): no answer will come, but the lines already here are
            // still being passed on; the barrier holds until the source has passed on all of them.
            _barriers[_completed ? "ended:" + Guid.NewGuid().ToString("N") : hub.RequestFlush()] = done;
            return done.Task;
        }
    }

    // The source has passed on every line it will: no barrier still waits.
    private Exception? _releasedBy;
    internal void ReleaseBarriers(Exception? interrupted = null)
    {
        TaskCompletionSource[] waiting;
        lock (_gate)
        {
            if (_released) { return; } // released once: an interruption is not undone by the source's final cleanup
            _released = true; _releasedBy = interrupted; waiting = [.. _barriers.Values]; _barriers.Clear();
        }
        foreach (var done in waiting) { if (interrupted is null) { done.TrySetResult(); } else { done.TrySetException(interrupted); } }
    }

    internal bool PassBarrier(TimyHostLine line)
    {
        TaskCompletionSource? done;
        lock (_gate) { if (line.Kind != "F" || !_barriers.Remove(line.Text, out done)) { return false; } }
        done.TrySetResult();
        return true;
    }

    internal void ExpectJoin(TimeSpan timeout) => _ = Task.Run(async () =>
    {
        await Task.Delay(timeout, time);
        hub.AbandonIfStillJoining(this, new IOException("The Timy USB helper stopped responding. Receiving starts again; check device memory/backup for impulses of this interruption."));
    });

    public ChannelReader<TimyHostLine> Lines => _reader ??= new NoticeCountingReader(this, _lines.Reader);

    private sealed class NoticeCountingReader(TimyUsbSubscription owner, ChannelReader<TimyHostLine> inner) : ChannelReader<TimyHostLine>
    {
        public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TimyHostLine item)
        {
            if (!inner.TryRead(out item)) { return false; }
            if (item.Notice) { Interlocked.Decrement(ref owner._notices); }
            else if (item.Kind != "F") { Interlocked.Decrement(ref owner._data); }
            return true;
        }
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => inner.WaitToReadAsync(cancellationToken);
        public override Task Completion => inner.Completion;
        public override bool CanCount => true;
        public override int Count => inner.Count;
    }
    public bool IsStopping { get { lock (_gate) { return _flush is not null; } } }
    /// <summary>The host answered this subscription's stop: everything before the answer is in the lines.</summary>
    public bool IsStopConfirmed { get { lock (_gate) { return _acknowledged; } } }

    /// <summary>The host's answer to this subscription's stop.</summary>
    public bool IsStopAnswer(TimyHostLine line) { lock (_gate) { return line.Kind == "F" && _flush is not null && line.Text == _flush; } }

    public void RequestStop(TimeSpan answerTimeout)
    {
        lock (_gate)
        {
            if (_flush is not null || _completed) { return; }
            _flush = hub.RequestFlush();
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(answerTimeout, time);
            lock (_gate)
            {
                // A subscription that failed on its own backlog says nothing about the host.
                if (_acknowledged || _overflowed) { return; }
                CompleteLocked(null);
                if (_answered) { return; } // the host is fine: only the Timy did not name itself in time
            }
            // A host that does not answer serves nobody: the other subscribers fail too, and the next connection starts a new host.
            hub.Abandon(new IOException("The Timy USB helper stopped responding. Receiving starts again; check device memory/backup for impulses of this interruption."));
        });
    }

    internal void Write(TimyHostLine line)
    {
        lock (_gate)
        {
            if (_completed) { return; }
            if (_joining is not null && line.Kind != "S") { return; }
            if (_selection.IsSerialChoice) { WriteBySerialLocked(line); } else { WriteLocked(line); }
        }
    }

    // A Timy chosen by serial number is known only once it has reported its number, usually within a moment of connecting.
    // Until then the input of every Timy without a known number is held here, so nothing the chosen one sent is lost.
    private sealed class UnknownTimy(TimyHostLine connected)
    {
        public TimyHostLine Connected { get; } = connected;
        public Queue<(long Order, TimyHostLine Line)> Held { get; } = [];
        public bool Silent { get; set; } // it did not answer in time; it may still
        public bool Incomplete { get; set; }
    }

    // Lines held for one Timy: several minutes, also with the running time on. The oldest are left out first.
    internal const int HeldLines = 4096;
    private readonly Dictionary<string, UnknownTimy> _unknown = new(StringComparer.OrdinalIgnoreCase);
    // Flush answers behind held input of a Timy that is still being asked. They keep their place among it: input received
    // after a stop or a run change never comes before its answer.
    private readonly Queue<(long Order, TimyHostLine Line)> _heldAnswers = [];
    private long _heldOrder;

    private void WriteBySerialLocked(TimyHostLine line)
    {
        if (line.Kind is "S" or "E" or "I" || (line.Kind != "F" && _selection.Accepts(line.Id))) { WriteLocked(line); return; }
        _unknown.TryGetValue(line.Id, out var timy);
        switch (line.Kind)
        {
            case "C": _unknown[line.Id] = new(line); break;
            case "T" or "J" when timy is not null && _selection.SelectedId.Length == 0:
                timy.Held.Enqueue((_heldOrder++, line));
                if (timy.Held.Count > HeldLines) { timy.Held.Dequeue(); timy.Incomplete = true; }
                break;
            case "N" when timy is not null:
                var named = timy.Connected with { Serial = line.Text, Incomplete = timy.Incomplete };
                if (line.Text.Length == 0) { timy.Silent = true; WriteLocked(named); break; }
                _unknown.Remove(line.Id);
                WriteLocked(named);
                if (!_selection.Accepts(line.Id)) { break; }
                // What is left of a line whose beginning was left out is no whole line.
                if (timy.Incomplete) { WriteLocked(new("J", line.Id, "", line.ReceivedAt)); }
                foreach (var (order, held) in timy.Held) { ReleaseAnswersLocked(order); WriteLocked(held); }
                foreach (var other in _unknown.Values) { other.Held.Clear(); other.Incomplete = false; }
                break;
            case "D": _unknown.Remove(line.Id); break;
            case "F":
                if (line.Text == _flush) { _answered = true; }
                else if (!_barriers.ContainsKey(line.Text)) { return; }
                _heldAnswers.Enqueue((_heldOrder++, line));
                break;
        }
        // An answer waits while a Timy that may be the chosen one is being asked and has sent something before it.
        var asked = _selection.SelectedId.Length == 0 ? _unknown.Values.Where(x => !x.Silent && x.Held.Count != 0) : [];
        ReleaseAnswersLocked(asked.Select(x => x.Held.Peek().Order).DefaultIfEmpty(long.MaxValue).Min());
    }

    private void ReleaseAnswersLocked(long before)
    {
        while (_heldAnswers.TryPeek(out var answer) && answer.Order < before) { _heldAnswers.Dequeue(); WriteLocked(answer.Line); }
    }

    private void WriteLocked(TimyHostLine line)
    {
        if (_completed) { return; }
        // Another Timy connecting or disconnecting is only a status notice to this subscriber: it never counts against
        // the timing-data backlog, and it is left out when the backlog is full.
        var unrelated = false;
        switch (line.Kind)
        {
            case "C": unrelated = !_selection.Connect(line.Id, line.Serial); break;
            // The name of the selected Timy is a status notice too.
            case "N": if (!_selection.Accepts(line.Id)) { return; } unrelated = true; break;
            case "I": unrelated = true; break;
            case "D": unrelated = !_selection.Disconnect(line.Id); break;
            case "T" when !_selection.Accepts(line.Id): return;
        }
        if (unrelated)
        {
            if (line.Kind == "D" || Volatile.Read(ref _notices) >= NoticeRoom) { return; }
            Interlocked.Increment(ref _notices);
            if (!_lines.Writer.TryWrite(line with { Notice = true })) { Interlocked.Decrement(ref _notices); }
            return;
        }
        // The stop answer counts when it arrives, however full this backlog is: the lines before it are all here.
        // Another subscriber's answer is none of this one's.
        var answer = line.Kind == "F" && line.Text == _flush;
        if (line.Kind == "F" && !answer && !_barriers.ContainsKey(line.Text)) { return; }
        if (answer) { _acknowledged = true; }
        // Only device lines count against the backlog: a flush answer waiting in the queue never makes the next
        // impulse look like an overflow.
        var data = line.Kind != "F";
        if (!data || Interlocked.Increment(ref _data) <= backlog)
        {
            if (_lines.Writer.TryWrite(line)) { return; }
        }
        if (data) { Interlocked.Decrement(ref _data); }
        if (answer) { CompleteLocked(null); return; }
        _overflowed = true;
        CompleteLocked(new IOException("Timy USB input is waiting longer than its buffer allows (storage too slow). Receiving starts again; check device memory/backup for impulses of this interruption."));
    }

    internal void Complete(Exception? error = null) { lock (_gate) { CompleteLocked(error); } }

    private void CompleteLocked(Exception? error)
    {
        if (_completed) { return; }
        _completed = true;
        _lines.Writer.TryComplete(error);
    }

    public ValueTask DisposeAsync() => new(hub.LeaveAsync(this));
}

internal sealed class ProcessTimyUsbHost : ITimyUsbHost
{
    private readonly Process _process;
    private readonly Task<string> _stderr;
    private readonly object _input = new();

    public ProcessTimyUsbHost(string folder)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TimyUsbHost.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = folder
        };
        start.ArgumentList.Add(folder);
        _process = Process.Start(start) ?? throw new IOException("The Timy USB host could not start.");
        // Never put a full native exception or arbitrary device content into diagnostics: stderr is read and dropped.
        _stderr = _process.StandardError.ReadToEndAsync(CancellationToken.None);
    }

    public Task<string?> ReadLineAsync() => _process.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();

    public void Send(string line)
    {
        lock (_input)
        {
            try { if (!_process.HasExited) { _process.StandardInput.WriteLine(line); _process.StandardInput.Flush(); } }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }
    }

    public async Task StopAsync()
    {
        Send("STOP");
        // With the source's wait for its flush answer (8 s), within the capture's 15 s drain of a stopping source.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await _process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            try { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        try { _ = await _stderr; } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    public void Dispose() => _process.Dispose();
}
