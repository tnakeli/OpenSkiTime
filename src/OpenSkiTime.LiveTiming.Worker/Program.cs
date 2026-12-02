using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Publishing;

if (args.Length != 2 || args[0] != "--pipe") { Console.Error.WriteLine("Worker requires a private --pipe connection."); return 2; }
using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
using var lifetime = new CancellationTokenSource();
await pipe.ConnectAsync(15000, lifetime.Token);
using var reader = new StreamReader(pipe, leaveOpen: true);
await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
var commands = Channel.CreateBounded<WorkerInput>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
WorkerInput? latest = null;
LivePdfSelection? latestDocuments = null;
// Cancels the network attempt in progress when a control command arrives, so Stop or Delete never waits out a cold-start wait.
CancellationTokenSource? attempt = null;
FisAnnouncementAttempt? announcementAttempt = null;
var input = Task.Run(async () =>
{
    try
    {
        while (await reader.ReadLineAsync(lifetime.Token) is { } line)
        {
            if (line.Length > 2 * 1024 * 1024) { throw new IOException("Oversized worker input."); }
            var value = JsonSerializer.Deserialize<WorkerInput>(line, LiveJson.Options) ?? throw new IOException("Missing worker input.");
            if (value.Command == "documents")
            {
                if (value.PdfSelection is { } documents) { Volatile.Write(ref latestDocuments, documents); }
                continue;
            }
            if (value.Snapshot is not null || value.PreDraw is not null)
            {
                value.Snapshot?.Validate();
                value.PreDraw?.Validate();
                Volatile.Write(ref latest, value);
                Volatile.Read(ref announcementAttempt)?.YieldTo(value.Snapshot?.Announcements?.FirstOrDefault());
            }
            if (value.Command != "state")
            {
                await commands.Writer.WriteAsync(value, lifetime.Token);
                try { Volatile.Read(ref attempt)?.Cancel(); } catch (ObjectDisposedException) { /* The attempt already ended. */ }
            }
        }
    }
    finally { lifetime.Cancel(); commands.Writer.TryComplete(); }
}, lifetime.Token);
StandalonePublisher? standalone = null;
FisPublisher? fis = null;
Process? localServer = null;
PublisherOptions? options = null;
var health = new PublisherHealth(PublisherState.Stopped);
Task<LivePdfSyncResult>? documentSync = null;
LiveDocumentPublisher? documentPublisher = null;
LiveSession? documentPublisherSession = null;
CancellationTokenSource? documentStop = null;
LivePdfSelection? documentAttempt = null;
// A canceled attempt may already have reached the server. Keep its slots until a manifest confirms removal.
var potentiallyPublishedDocuments = new HashSet<string>(StringComparer.Ordinal);
var removalsOnly = false;
var documentRetry = DateTimeOffset.MinValue;
var running = false; var refresh = true; LiveSnapshot? published = null; LivePreDraw? publishedPreDraw = null;
var clearFisOnRefresh = false;
string? fisResetNotice = null;
var nextAttempt = DateTimeOffset.MinValue; var nextHealth = DateTimeOffset.MinValue; var retries = 0;
var nextAnnouncementAttempt = DateTimeOffset.MinValue;
LiveAnnouncement? failedAnnouncement = null;
const string AnnouncementRetryNotice = "FIS announcement was not acknowledged. Retrying while race results continue.";
const string ClearFailureNotice = "FIS reset failed. Race data is being republished. Use Refresh to try the reset again.";
const string ClearUncertainNotice = "FIS did not confirm the reset. Race data is being republished. Use Refresh to try the reset again.";
var log = new ProtocolLog();
const string WakingNotice = "Waking the live timing server. A cold start can take up to two minutes; timing capture continues.";
log.Write("Publisher process started");
var localSigningKey = "";
var localPublisherKey = ""; // Private to this worker and its managed loopback server unless the caller supplies one.
try
{
    while (!lifetime.IsCancellationRequested)
    {
        try
        {
            if (commands.Reader.TryRead(out var command))
            {
                switch (command.Command)
                {
                    case "start":
                        clearFisOnRefresh = false;
                        fisResetNotice = null;
                        if (options is null)
                        {
                            options = command.Options ?? throw new LiveValidationException("Publisher options missing.");
                            localSigningKey = options.LocalSigningKey ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                            localPublisherKey = options.Kind == PublisherKind.Local && options.PublisherKey is { Length: > 0 } supplied ? supplied : LivePublisherKey.Generate();
                            health = health with { Endpoint = options.Endpoint, State = PublisherState.Starting, Error = null };
                            await SendHealth();
                            if (options.Kind == PublisherKind.Local)
                            {
                                localServer = StartLocalServer(options, localSigningKey, localPublisherKey);
                                standalone = new(options.Endpoint, options.ResumeSession, log.Write, localPublisherKey);
                            }
                            else if (options.Kind == PublisherKind.Cloud)
                            {
                                standalone = new(options.Endpoint, options.ResumeSession, log.Write, options.PublisherKey,
                                    StandalonePublisher.CloudRequestTimeout, StandalonePublisher.CloudWakeTimeout);
                            }
                            else
                            {
                                // Full wire XML contains racer identities; it is logged only when the operator opts in for troubleshooting.
                                var wireTrace = Environment.GetEnvironmentVariable("OST_FIS_WIRE_TRACE") == "1";
                                if (wireTrace) { log.Write("FIS wire trace enabled: log contains racer identities"); }
                                IFisLiveTimingTransport transport = options.Kind == PublisherKind.FisTcp
                                    ? new FisTcpTransport(options.Endpoint, options.TcpPort, log.Write, wireTrace)
                                    : new FisHttpsTransport(options.Endpoint, log.Write, wireTrace: wireTrace);
                                fis = new(transport, options.FisPassword);
                            }
                            if (standalone is not null && options.LedgerPipe is { } ledgerPipe && options.CompetitionId is { } raceId)
                            {
                                standalone.UsePublicationLedger((id, fresh, operation, retained, ct) =>
                                    UpdateLedgerAsync(ledgerPipe, new(raceId, id, fresh, operation, retained), ct));
                            }
                        }
                        else if (options.Kind == PublisherKind.Local && localServer?.HasExited != false)
                        { localServer?.Dispose(); localServer = StartLocalServer(options, localSigningKey, localPublisherKey); }
                        running = true; refresh = true; nextAttempt = DateTimeOffset.MinValue; retries = 0;
                        health = health with { State = PublisherState.Starting, Error = null, Notice = null }; log.Write("Publisher start");
                        break;
                    case "stop":
                        clearFisOnRefresh = false;
                        if (!removalsOnly) { documentStop?.Cancel(); }
                        running = false; health = health with { State = PublisherState.Stopped, Error = null, Server = null, RoundTripMs = null };
                        await SendHealth(); log.Write("Publisher stopped");
                        if (standalone is not null) { await standalone.PauseAsync(lifetime.Token); }
                        break;
                    case "refresh":
                        refresh = true; nextAttempt = DateTimeOffset.MinValue;
                        clearFisOnRefresh = fis is not null;
                        fisResetNotice = null;
                        if (options?.Kind == PublisherKind.Local && localServer?.HasExited != false)
                        { localServer?.Dispose(); localServer = StartLocalServer(options, localSigningKey, localPublisherKey); }
                        running = true; break;
                    case "delete":
                    case "delete-all":
                        clearFisOnRefresh = false;
                        documentStop?.Cancel(); documentRetry = DateTimeOffset.MinValue;
                        running = false;
                        if (standalone is not null) { await standalone.DeleteAsync(command.Command == "delete-all", lifetime.Token); }
                        health = health with { State = PublisherState.Stopped, PublicUrl = null, ExpiresAt = null, Error = null, Server = null, RoundTripMs = null,
                            PdfCompetitionId = null, PdfError = null, PdfStatus = null };
                        log.Write("Session deleted and all session runtime data cleared"); break;
                    case "shutdown": lifetime.Cancel(); break;
                    default: throw new LiveValidationException("Unknown worker command.");
                }
                await SendHealth();
            }
            var now = DateTimeOffset.UtcNow;
            if (running && now >= nextAttempt)
            {
                using var current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                Volatile.Write(ref attempt, current);
                try
                {
                    if (options?.Kind == PublisherKind.Local && localServer?.HasExited == true)
                    {
                        health = health with { State = PublisherState.Reconnecting, Error = "Local server exited; restarting and restoring snapshot." }; await SendHealth();
                        localServer.Dispose(); localServer = StartLocalServer(options, localSigningKey, localPublisherKey); refresh = true;
                    }
                    var projection = Volatile.Read(ref latest);
                    var state = projection?.Snapshot;
                    var preDraw = projection?.PreDraw;
                    if (standalone?.Waking == true && health.Notice is null && (state is not null || preDraw is not null))
                    {
                        // Reported as progress rather than an error; a failure after the wake timeout reports the error again.
                        health = health with { Notice = WakingNotice, Error = null }; log.Write(WakingNotice); await SendHealth();
                    }
                    if (fis is not null && !refresh && state is not null && published is not null
                        && !ReferenceEquals(state, published) && AnnouncementOnly(published, state))
                    {
                        Volatile.Write(ref published, state);
                    }
                    if (standalone is not null && state is null && preDraw is not null && (refresh || preDraw.Version != publishedPreDraw?.Version))
                    {
                        var onAir = await standalone.PublishPreDrawAsync(preDraw with { Paused = false }, current.Token);
                        publishedPreDraw = preDraw; refresh = false; retries = 0;
                        nextHealth = now.AddSeconds(5);
                        health = health with { State = onAir ? PublisherState.Running : PublisherState.Starting, Error = null,
                            Notice = onAir ? standalone.AnnouncementNotice : "This session has already published results. Open a saved timing run to resume it.",
                            IsPreDraw = true, AnnouncementsSupported = standalone.AnnouncementsSupported, LastConnected = now,
                            LastSuccessfulPublish = onAir ? DateTimeOffset.UtcNow : health.LastSuccessfulPublish, LastEvent = preDraw.UpdatedAt,
                            PublicUrl = standalone.Session?.PublicUrl, ExpiresAt = standalone.Session?.ExpiresAt };
                        await SendHealth();
                    }
                    var publishing = state is not null && (refresh || !ReferenceEquals(state, published));
                    if (publishing && state is not null)
                    {
                        var sending = state with { Paused = false };
                        if (standalone is not null) { await standalone.PublishAsync(sending, refresh, current.Token); }
                        if (fis is not null && clearFisOnRefresh)
                        {
                            // If the clear succeeds but replay is interrupted, rebuild all runs on retry
                            // without clearing any race data that the interrupted replay restored.
                            clearFisOnRefresh = false;
                            try { await fis.ClearAndReplayAsync(sending, current.Token); }
                            catch (FisClearException ex)
                            {
                                fisResetNotice = ex.MayHaveApplied ? ClearUncertainNotice : ClearFailureNotice;
                                log.Write(fisResetNotice);
                                await fis.PublishAsync(sending, refresh: true, current.Token);
                            }
                        }
                        else if (fis is not null) { await fis.PublishAsync(sending, refresh, current.Token); }
                        if (refresh)
                        {
                            documentStop?.Cancel();
                            documentRetry = DateTimeOffset.MinValue;
                            nextAnnouncementAttempt = DateTimeOffset.MinValue;
                        }
                        Volatile.Write(ref published, state); refresh = false; retries = 0;
                        health = health with { State = PublisherState.Running, Error = null, Notice = fis is null ? standalone?.AnnouncementNotice : health.Notice, LastConnected = now,
                            AnnouncementsSupported = fis is not null ? true : standalone?.AnnouncementsSupported, IsPreDraw = false,
                            LastSuccessfulPublish = DateTimeOffset.UtcNow, LastEvent = state.UpdatedAt,
                            PublicUrl = standalone?.Session?.PublicUrl, ExpiresAt = standalone?.Session?.ExpiresAt };
                        log.Write("Authoritative state published"); await SendHealth();
                        // The first check comes five seconds after the first publish, as for an older server.
                        if (standalone?.StatsSupported != true || nextHealth == DateTimeOffset.MinValue) { nextHealth = now.AddSeconds(5); }
                    }
                    // A server with a load report is asked every five seconds, also while results keep coming, so the panel
                    // shows the load at the busiest moments. An older server is checked only while idle: its check
                    // downloads the whole state.
                    if (now >= nextHealth && (published is not null || (publishedPreDraw is not null && health.State == PublisherState.Running)) && (!publishing || standalone?.StatsSupported == true))
                    {
                        if (standalone is not null && await standalone.HealthAsync(current.Token))
                        {
                            health = health with { State = PublisherState.Running, Error = null, Notice = standalone.AnnouncementNotice, LastConnected = now,
                                AnnouncementsSupported = standalone.AnnouncementsSupported,
                                Server = standalone.Stats, RoundTripMs = standalone.RoundTripMs };
                        }
                        else if (standalone is not null)
                        {
                            // Server restarted and lost its RAM state: restore every run on the next pass, without error backoff.
                            refresh = true; nextAttempt = now; log.Write("Server is missing session state; republishing full snapshot");
                        }
                        // FIS recommends keepalive after 5–10 minutes of inactivity (v53 p75).
                        if (fis is not null && now - health.LastSuccessfulPublish >= TimeSpan.FromMinutes(5))
                        { await fis.KeepAliveAsync(current.Token); health = health with { State = PublisherState.Running, Error = null, LastSuccessfulPublish = now, LastConnected = now }; }
                        nextHealth = now.AddSeconds(5); await SendHealth();
                    }
                    var desiredAnnouncement = state?.Announcements?.FirstOrDefault();
                    if (fis is not null && state is not null && ReferenceEquals(state, published)
                        && (desiredAnnouncement != failedAnnouncement || now >= nextAnnouncementAttempt))
                    {
                        using var message = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
                        Volatile.Write(ref announcementAttempt, new(message, desiredAnnouncement));
                        try
                        {
                            if (ReferenceEquals(projection, Volatile.Read(ref latest)))
                            {
                                current.Token.ThrowIfCancellationRequested();
                                message.Token.ThrowIfCancellationRequested();
                                await fis.PublishAnnouncementAsync(state, message.Token);
                                failedAnnouncement = null;
                                if (health.Notice == AnnouncementRetryNotice)
                                {
                                    health = health with { Notice = null };
                                    await SendHealth();
                                }
                            }
                        }
                        catch (OperationCanceledException) when (message.IsCancellationRequested && !current.IsCancellationRequested) { }
                        catch (Exception ex) when (!current.IsCancellationRequested &&
                            ex is IOException or HttpRequestException or OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException)
                        {
                            failedAnnouncement = desiredAnnouncement;
                            nextAnnouncementAttempt = DateTimeOffset.UtcNow.AddSeconds(2);
                            if (health.Notice != AnnouncementRetryNotice)
                            {
                                health = health with { Notice = AnnouncementRetryNotice };
                                log.Write(AnnouncementRetryNotice);
                                await SendHealth();
                            }
                        }
                        finally { Volatile.Write(ref announcementAttempt, null); }
                    }
                }
                catch (OperationCanceledException) when (current.IsCancellationRequested && !lifetime.IsCancellationRequested)
                { refresh = true; fis?.Disconnect(); } // A control command interrupted this attempt; it runs on the next pass.
                finally { Volatile.Write(ref attempt, null); }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or LiveValidationException or InvalidOperationException or TimeoutException or JsonException or System.Net.Sockets.SocketException)
        {
            if (lifetime.IsCancellationRequested) { break; }
            // Never expose raw exception messages: an endpoint/server response could echo a credential.
            var permanent = ex is LiveValidationException || (ex is HttpRequestException request && request.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.BadRequest);
            health = health with { State = running && !permanent ? PublisherState.Reconnecting : PublisherState.Error, Notice = null,
                // LiveValidationException text is authored by OpenSkiTime, never echoed from a server response.
                Error = ex is LiveValidationException validation ? validation.Message
                    : permanent ? "Configuration or authentication rejected. Check settings and restart." : "Publish/health failed. Check endpoint and network; retrying." };
            if (permanent && ex.Message != StandalonePublisher.PreDrawUnsupported) { running = false; }
            refresh = true; fis?.Disconnect();
            nextAttempt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(30, 1 << Math.Min(retries++, 5)));
            log.Write(health.Error); await SendHealth();
        }
        var documentSelection = Volatile.Read(ref latestDocuments);
        var currentSession = standalone?.Session;
        if (!ReferenceEquals(documentAttempt, documentSelection) || documentPublisherSession != currentSession)
        {
            documentStop?.Cancel();
            documentRetry = DateTimeOffset.MinValue;
        }
        if (documentSync is { IsCompleted: true })
        {
            try
            {
                var result = await documentSync;
                if (documentStop?.IsCancellationRequested == false && (running || health.PublicUrl is not null)
                    && documentSelection is not null && ReferenceEquals(documentAttempt, documentSelection))
                {
                    documentRetry = result.Retry ? DateTimeOffset.UtcNow.AddSeconds(10) : DateTimeOffset.MaxValue;
                    var statuses = result.Reports;
                    if (removalsOnly)
                    {
                        var keep = documentSelection.Reports.Select(report => report.FileName).ToHashSet(StringComparer.Ordinal);
                        statuses = health.PdfCompetitionId == documentSelection.CompetitionId
                            ? [.. (health.PdfStatus ?? []).Where(status => keep.Contains(status.FileName))] : [];
                    }
                    if (!result.Retry && result.Error is null)
                    {
                        potentiallyPublishedDocuments.IntersectWith(documentSelection.Reports.Select(report => report.FileName));
                    }
                    health = health with { PdfCompetitionId = documentSelection.CompetitionId, PdfStatus = statuses, PdfError = result.Error };
                    await SendHealth();
                }
            }
            catch (OperationCanceledException) when (documentStop?.IsCancellationRequested == true) { }
            catch (Exception ex) when (ex is LiveValidationException or IOException or HttpRequestException
                or InvalidOperationException or ArgumentException or UriFormatException)
            {
                if (documentStop?.IsCancellationRequested == false && (running || health.PublicUrl is not null)
                    && documentSelection is not null && ReferenceEquals(documentAttempt, documentSelection))
                {
                    documentRetry = DateTimeOffset.MaxValue;
                    health = health with { PdfCompetitionId = documentSelection.CompetitionId, PdfStatus = null,
                        PdfError = "PDF publishing configuration is invalid. Check the live server settings." };
                    await SendHealth();
                }
            }
            finally { documentStop?.Dispose(); documentStop = null; documentSync = null; }
        }
        if (documentSync is null && documentPublisherSession != currentSession)
        {
            documentPublisher?.Dispose();
            documentPublisher = null;
            documentPublisherSession = currentSession;
            potentiallyPublishedDocuments.Clear();
        }
        var publishPdfs = running && !refresh && health.State == PublisherState.Running;
        // A stopped session is still public. Apply removals, but wait for Start before uploading any new files.
        var removePdfs = !running && health.State == PublisherState.Stopped && health.PublicUrl is not null
            && documentSelection is not null && !potentiallyPublishedDocuments.IsSubsetOf(documentSelection.Reports.Select(report => report.FileName));
        if ((publishPdfs || removePdfs) && documentSync is null && documentSelection is not null && standalone?.Session is { } documentSession && options is { } documentOptions
            && DateTimeOffset.UtcNow >= documentRetry
            && (documentAttempt is not null || documentSelection.Reports.Length > 0
                || documentOptions.ResumeSession?.SessionId == documentSession.SessionId))
        {
            Volatile.Write(ref documentAttempt, documentSelection);
            removalsOnly = removePdfs;
            if (publishPdfs) { potentiallyPublishedDocuments.UnionWith(documentSelection.Reports.Select(report => report.FileName)); }
            documentStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var documentToken = documentStop.Token;
            documentSync = Task.Run(() =>
            {
                documentPublisher ??= new LiveDocumentPublisher(documentOptions.Endpoint, documentSession,
                    // Results are pending while the newest race snapshot is not the published one
                    // (the worker input also carries pre-draw state, which never holds results).
                    resultsPending: () => !ReferenceEquals(Volatile.Read(ref published), Volatile.Read(ref latest)?.Snapshot)
                        || !ReferenceEquals(Volatile.Read(ref documentAttempt), Volatile.Read(ref latestDocuments)));
                return LivePdfSynchronization.SyncAsync(documentPublisher, documentSelection, documentToken, removalsOnly: removePdfs);
            }, documentToken);
        }
        await Task.Delay(100, lifetime.Token);
    }
}
catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
finally
{
    lifetime.Cancel();
    if (documentSync is not null)
    {
        try { await documentSync; }
        catch (Exception ex) when (ex is OperationCanceledException or LiveValidationException or IOException or HttpRequestException
            or InvalidOperationException or ArgumentException or UriFormatException) { }
    }
    documentStop?.Dispose();
    documentPublisher?.Dispose();
    standalone?.Dispose(); if (fis is not null) { await fis.DisposeAsync(); }
    if (localServer is not null) { if (!localServer.HasExited) { localServer.Kill(entireProcessTree: true); } localServer.Dispose(); }
    log.Dispose();
    try { await input; } catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or LiveValidationException) { }
}
return 0;

// A waking notice belongs to a running attempt; a stopped publisher never reports one.
Task SendHealth()
{
    var notice = health.Notice;
    if (fisResetNotice is not null)
    { notice = notice is null ? fisResetNotice : fisResetNotice + "\n" + notice; }
    return writer.WriteLineAsync(JsonSerializer.Serialize(new WorkerOutput(health with { Notice = running ? notice : null },
        standalone is null ? options?.ResumeSession : standalone.Session), LiveJson.Options));
}
static async Task<LivePublicationState> UpdateLedgerAsync(string pipeName, LivePublicationRequest request, CancellationToken ct)
{
    using var ledger = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await ledger.ConnectAsync(5000, ct);
    await using var output = new StreamWriter(ledger, leaveOpen: true) { AutoFlush = true };
    using var reply = new StreamReader(ledger, leaveOpen: true);
    await output.WriteLineAsync(JsonSerializer.Serialize(request, LiveJson.Options).AsMemory(), ct);
    if (await reply.ReadLineAsync(ct) is not { } line
        || JsonSerializer.Deserialize<LivePublicationReply>(line, LiveJson.Options)?.State is not { } state)
    { throw new IOException("Desktop could not commit live publication state."); }
    return state;
}

static bool AnnouncementOnly(LiveSnapshot previous, LiveSnapshot current)
{
    if ((previous.Announcements ?? []).SequenceEqual(current.Announcements ?? [])) { return false; }
    var before = previous with { Announcements = null, Version = current.Version, UpdatedAt = current.UpdatedAt, Paused = current.Paused };
    var after = current with { Announcements = null };
    return JsonSerializer.SerializeToUtf8Bytes(before, LiveJson.Options).AsSpan()
        .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(after, LiveJson.Options));
}

static Process StartLocalServer(PublisherOptions options, string signingKey, string publisherKey)
{
    var endpoint = new Uri(options.Endpoint);
    if (!endpoint.IsLoopback || endpoint.Scheme != "http") { throw new LiveValidationException("Managed local server must use loopback HTTP."); }
    var assembly = options.LocalServerAssembly ?? throw new LiveValidationException("Local server artifact missing.");
    var executable = Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
    var useAppHost = File.Exists(executable);
    var start = new ProcessStartInfo(useAppHost ? executable : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(assembly)! };
    if (!useAppHost) { start.ArgumentList.Add(assembly); }
    start.ArgumentList.Add("--urls"); start.ArgumentList.Add(options.Endpoint);
    start.Environment["LiveTiming__SigningKey"] = signingKey;
    start.Environment["LiveTiming__PublisherKeys"] = "local:" + LivePublisherKey.Hash(publisherKey);
    start.Environment["LiveTiming__PublicBaseUrl"] = options.Endpoint;
    start.Environment["Logging__LogLevel__Default"] = "Warning";
    return Process.Start(start) ?? throw new IOException("Local server process could not start.");
}

internal sealed class FisAnnouncementAttempt(CancellationTokenSource cancellation, LiveAnnouncement? announcement)
{
    private int _yielding;

    public void YieldTo(LiveAnnouncement? newest)
    {
        try
        {
            if (newest != announcement) { cancellation.Cancel(); }
            else if (Interlocked.Exchange(ref _yielding, 1) == 0)
            {
                // Allow a normal ACK to finish over the shared sequence stream. Additional updates
                // cannot extend this deadline, so a stalled message cannot hold up race results.
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(250));
            }
        }
        catch (ObjectDisposedException) { /* The attempt already ended. */ }
    }
}

internal sealed class ProtocolLog : IDisposable
{
    private readonly string _path;
    private StreamWriter? _writer;
    public ProtocolLog()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime", "LiveTimingLogs");
        Directory.CreateDirectory(folder);
        _path = Path.Combine(folder, $"publisher-{Environment.ProcessId}.log");
    }
    public void Write(string text)
    {
        try
        {
            if (_writer is not null && _writer.BaseStream.Length > 4 * 1024 * 1024)
            { _writer.Dispose(); _writer = null; File.Move(_path, _path + ".previous", true); }
            _writer ??= new StreamWriter(_path, append: true) { AutoFlush = true };
            _writer.WriteLine($"{DateTimeOffset.UtcNow:O} {text}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _writer?.Dispose(); _writer = null; }
    }
    public void Dispose() => _writer?.Dispose();
}
