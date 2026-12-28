using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace OpenSkiTime.LiveTiming.Client;

// UI calls Offer: one atomic reference write, no device callback, no network or pipe I/O.
public sealed class PublisherProcess : IAsyncDisposable
{
    private readonly Channel<WorkerInput> _commands = Channel.CreateBounded<WorkerInput>(16);
    private readonly CancellationTokenSource _stop = new();
    private WorkerInput? _latest;
    private PublisherHealth _health = new(PublisherState.Stopped);
    private readonly Lock _processGate = new();
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private Task? _pump;
    private Task? _receive;
    private CancellationTokenSource? _connectionStop;
    private PublisherOptions? _options;
    private readonly string _localSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private int _disposed;
    public LiveSession? ResumeSession { get; set; }
    public PublisherHealth Health => Volatile.Read(ref _health);
    public int? ProcessId
    {
        get { lock (_processGate) { return _process is { HasExited: false } worker ? worker.Id : null; } }
    }

    private void ReleaseWorker()
    {
        // The panel keeps reading channel status during a restart or file change.
        // Detach the handle before disposing it, without holding up status reads during Kill.
        Process? previous;
        lock (_processGate) { previous = _process; _process = null; }
        using (previous)
        {
            if (previous is { HasExited: false }) { previous.Kill(true); }
        }
    }

    private LivePdfSelection? _documents;
    public void OfferDocuments(LivePdfSelection selection) => Volatile.Write(ref _documents, selection);
    public void Offer(LiveSnapshot state) => Volatile.Write(ref _latest, new("state", Snapshot: state));
    public void OfferPreDraw(LivePreDraw state) => Volatile.Write(ref _latest, new("state", PreDraw: state));
    public async Task StartAsync(string workerAssembly, PublisherOptions options, string? dotnetHost = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        workerAssembly = Path.GetFullPath(workerAssembly);
        if (options.LocalServerAssembly is { } serverAssembly)
        { options = options with { LocalServerAssembly = Path.GetFullPath(serverAssembly) }; }
        if (_options is not null && (_options.Kind != options.Kind || _options.Endpoint != options.Endpoint
            || _options.FisPassword != options.FisPassword || _options.TcpPort != options.TcpPort))
        { throw new LiveValidationException("Stop and reset the publisher before changing its transport settings."); }
        options = options with { ResumeSession = ResumeSession, LocalSigningKey = _localSigningKey };
        _options = options;
        if (_pump is null || _pump.IsCompleted || _process?.HasExited == true || _receive?.IsCompleted == true)
        {
            _connectionStop?.Cancel();
            ReleaseWorker();
            _pipe?.Dispose();
            try { if (_pump is not null) { await _pump.WaitAsync(TimeSpan.FromSeconds(2), ct); } }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or OperationCanceledException) { }
            _connectionStop?.Dispose(); _connectionStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            while (_commands.Reader.TryRead(out _)) { } // Commands for the failed generation cannot mutate the replacement.
            var pipeName = "OpenSkiTime-live-" + Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var start = WorkerLaunch.Create(workerAssembly, pipeName, dotnetHost);
            _health = new(PublisherState.Starting, options.Endpoint);
            try
            {
                var worker = Process.Start(start) ?? throw new IOException("Live timing worker failed to start.");
                lock (_processGate) { _process = worker; }
                await _pipe.WaitForConnectionAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
                _pump = PumpAsync(_pipe, _connectionStop.Token);
                _receive = ReceiveAsync(_pipe, _connectionStop.Token);
            }
            catch
            {
                _health = new(PublisherState.Error, options.Endpoint, Error: "Live timing worker could not start. Check installed artifacts.");
                _pipe.Dispose();
                ReleaseWorker();
                throw;
            }
        }
        await CommandAsync((_latest ?? new("state")) with { Command = "start", Options = options }, ct);
    }
    public ValueTask CommandAsync(string command, CancellationToken ct = default) => CommandAsync((_latest ?? new("state")) with { Command = command }, ct);
    public ValueTask DeleteSessionAsync(Guid session, bool allData, CancellationToken ct = default) =>
        CommandAsync(new WorkerInput(allData ? "delete-all" : "delete", ExpectedSession: session), ct);
    private ValueTask CommandAsync(WorkerInput input, CancellationToken ct)
    {
        if (_pump is null || _pump.IsCompleted) { throw new IOException("Live timing worker is stopped. Press Start."); }
        return _commands.Writer.WriteAsync(input, ct);
    }
    private async Task PumpAsync(Stream pipe, CancellationToken ct)
    {
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        WorkerInput? sent = null;
        LivePdfSelection? sentDocuments = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                while (_commands.Reader.TryRead(out var command)) { await writer.WriteLineAsync(JsonSerializer.Serialize(command, LiveJson.Options).AsMemory(), ct); }
                var latest = Volatile.Read(ref _latest);
                if (latest is not null && !ReferenceEquals(latest, sent))
                { await writer.WriteLineAsync(JsonSerializer.Serialize(latest, LiveJson.Options).AsMemory(), ct); sent = latest; }
                var documents = Volatile.Read(ref _documents);
                if (_options?.Kind is PublisherKind.Local or PublisherKind.Cloud
                    && documents is not null && !ReferenceEquals(documents, sentDocuments))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new WorkerInput("documents", PdfSelection: documents), LiveJson.Options).AsMemory(), ct);
                    sentDocuments = documents;
                }
                await Task.Delay(100, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        { if (!ct.IsCancellationRequested) { _health = Health with { State = PublisherState.Error, Error = "Live timing process disconnected. Press Start to restart." }; } }
    }
    private async Task ReceiveAsync(Stream pipe, CancellationToken ct)
    {
        using var reader = new StreamReader(pipe, leaveOpen: true);
        try
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length > 16384) { throw new IOException("Invalid worker status."); }
                var status = JsonSerializer.Deserialize<WorkerOutput>(line, LiveJson.Options);
                if (status is not null) { ResumeSession = status.Session; Volatile.Write(ref _health, status.Health); }
            }
            _health = Health with { State = PublisherState.Error, Error = "Live timing process exited. Press Start to restart." };
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException)
        { if (!ct.IsCancellationRequested) { _health = Health with { State = PublisherState.Error, Error = "Live timing health channel disconnected." }; } }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed,1) != 0) { return; }
        _stop.Cancel(); _pipe?.Dispose(); _commands.Writer.TryComplete();
        ReleaseWorker();
        try { if (_pump is not null) { await _pump; } }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        try { if (_receive is not null) { await _receive; } }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        _connectionStop?.Dispose(); _stop.Dispose();
    }
}
