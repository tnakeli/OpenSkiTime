using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.SignalR;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Server;

var builder = WebApplication.CreateBuilder(args);
var maxBodyBytes = Math.Clamp(builder.Configuration.GetValue("LiveTiming:MaxBodyBytes", 2 * 1024 * 1024), 65536, 8 * 1024 * 1024);
var creationPerMinute = Math.Clamp(builder.Configuration.GetValue("LiveTiming:CreationPerMinute", 5), 1, 100);
var requestsPerMinute = Math.Clamp(builder.Configuration.GetValue("LiveTiming:RequestsPerMinute", 3000), 60, 100000);
var maxConnections = Math.Clamp(builder.Configuration.GetValue("LiveTiming:MaxConnections", 1000), 10, 10000);
var connectionsPerClient = Math.Clamp(builder.Configuration.GetValue("LiveTiming:ConnectionsPerClient", 200), 1, maxConnections);
var documentUploadTimeout = TimeSpan.FromSeconds(Math.Clamp(builder.Configuration.GetValue("LiveTiming:DocumentUploadSeconds", 60), 5, 600));
var trustForwardedFor = builder.Configuration.GetValue("LiveTiming:TrustForwardedFor", false);
builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = maxBodyBytes;
    o.Limits.MaxConcurrentConnections = maxConnections; o.Limits.MaxConcurrentUpgradedConnections = maxConnections;
});
builder.Logging.AddFilter(PublisherAudit.Category, LogLevel.Information);
builder.Services.Configure<JsonOptions>(o => { foreach (var c in LiveJson.Options.Converters) { o.SerializerOptions.Converters.Add(c); } });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<LiveFeed>();
builder.Services.AddHostedService<LiveBeacon>();
builder.Services.AddSingleton<PublisherKeys>();
builder.Services.AddSingleton<RadioBroadcaster>();
builder.Services.AddHostedService<RadioMonitor>();
builder.Services.AddSingleton<ServerStats>();
builder.Services.AddHostedService<ServerStatsSampler>();
builder.Services.AddSignalR(o => { o.MaximumReceiveMessageSize = 4096; o.MaximumParallelInvocationsPerClient = 1; })
    .AddJsonProtocol(o => { foreach (var c in LiveJson.Options.Converters) { o.PayloadSerializerOptions.Converters.Add(c); } });
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("creation", context => RateLimitPartition.GetFixedWindowLimiter(Client(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = creationPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Long-lived viewer sockets are bounded per client so one source cannot take every connection slot.
    o.AddPolicy("viewers", context => RateLimitPartition.GetConcurrencyLimiter(Client(context),
        _ => new ConcurrencyLimiterOptions { PermitLimit = connectionsPerClient, QueueLimit = 0 }));
    // Partitioned per client: one flooding source exhausts only its own budget, not the shared service.
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(Client(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = requestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
if (trustForwardedFor)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        // Behind exactly one trusted ingress proxy, which appends the real client address as the last entry.
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor; o.ForwardLimit = 1;
        o.KnownIPNetworks.Clear(); o.KnownProxies.Clear();
    });
}
var app = builder.Build();
_ = app.Services.GetRequiredService<SessionStore>(); // Fail before listening if signing configuration is invalid.
_ = app.Services.GetRequiredService<PublisherKeys>(); // Fail before listening if publisher keys are missing or invalid.
var audit = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(PublisherAudit.Category);
if (trustForwardedFor) { app.UseForwardedHeaders(); }
var serverStats = app.Services.GetRequiredService<ServerStats>();
var clock = app.Services.GetRequiredService<TimeProvider>();
app.Use(async (context, next) =>
{
    // Response times of requests that answer; a viewer's socket (or long poll) on the hub lasts as long as the viewer.
    if (context.Request.Path.Equals("/live", StringComparison.OrdinalIgnoreCase)) { await next(context); return; }
    var started = clock.GetTimestamp();
    try { await next(context); }
    finally { serverStats.Response(clock.GetElapsedTime(started)); }
});
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers[LiveProtocol.Header] = LiveProtocol.Version.ToString(CultureInfo.InvariantCulture);
    // A publisher declaring another protocol is refused before any mutation; requests without the header are treated as current.
    if (context.Request.Headers.TryGetValue(LiveProtocol.Header, out var declared)
        && declared.ToString() != LiveProtocol.Version.ToString(CultureInfo.InvariantCulture))
    { context.Response.StatusCode = 426; await context.Response.WriteAsync("Unsupported live timing protocol version."); return; }
    try { await next(context); }
    catch (LiveValidationException) { context.Response.StatusCode = 400; await context.Response.WriteAsync("Invalid live timing payload."); }
    catch (LiveConflictException) { context.Response.StatusCode = 409; await context.Response.WriteAsync("Full snapshot required."); }
    catch (LiveCapacityException) { context.Response.StatusCode = 503; await context.Response.WriteAsync("Session capacity reached."); }
});
app.UseRateLimiter();
app.UseDefaultFiles();
// The bundled flag font and the page icons never change within a release; viewers' browsers may keep them for a day. Everything else stays no-store.
string[] cacheableFiles = ["favicon.ico", "favicon.svg", "apple-touch-icon.png"];
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = file =>
{
    if (file.File.Name.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) || cacheableFiles.Contains(file.File.Name, StringComparer.OrdinalIgnoreCase))
    { file.Context.Response.Headers.CacheControl = "public, max-age=86400"; }
} });
app.MapGet("/health", () => Results.Ok(new { status = "Running", processId = Environment.ProcessId, protocol = LiveProtocol.Version }));
app.MapGet("/.well-known/security.txt", (HttpContext context, IConfiguration config, TimeProvider time) =>
    Results.Text(SecurityTxt.Create(PublicBase(context, config), config, time.GetUtcNow()), "text/plain; charset=utf-8"));
app.MapGet("/api/sessions", (SessionStore store) => Results.Ok(store.List()));
app.MapPost("/api/sessions", (HttpContext context, SessionStore store, PublisherKeys keys, IConfiguration config) =>
{
    var header = context.Request.Headers.Authorization.ToString();
    if (keys.Authenticate(header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null) is not { } publisher)
    { return Results.Unauthorized(); }
    var session = store.Create(PublicBase(context, config), publisher);
    PublisherAudit.SessionCreated(audit, session.SessionId, publisher);
    return Results.Ok(session);
}).RequireRateLimiting("creation");
app.MapGet("/api/sessions/{id:guid}/state", (Guid id, SessionStore store) => store.Read(id) is { } state ? Results.Ok(state) : Results.NotFound());
// Viewers get every accepted change in revision order (LiveFeed): a delta when it can represent the change, else the state.
app.MapPut("/api/sessions/{id:guid}/state", async (Guid id, LiveSnapshot state, HttpContext context, SessionStore store, LiveFeed feed, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is not { } grant) { return Results.Unauthorized(); }
    await feed.PublishAsync(id, () => store.Replace(id, grant, state));
    await radio.SendAsync(id); // A new state can make queued radio clips stale.
    return Results.Ok();
});
// Operator load report for the publisher of this session; never public, as it describes the whole server.
app.MapGet("/api/sessions/{id:guid}/stats", (Guid id, HttpContext context, SessionStore store, ServerStats stats) =>
    Authorize(context, store, id) is null ? Results.Unauthorized() : Results.Ok(stats.Read(id, store.Read(id) is not null)));
app.MapPost("/api/sessions/{id:guid}/events", async (Guid id, LiveEvent update, HttpContext context, SessionStore store, LiveFeed feed, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    await feed.PublishAsync(id, () => store.Apply(id, update));
    await radio.SendAsync(id);
    return Results.Ok();
});
app.MapPost("/api/sessions/{id:guid}/pause", async (Guid id, HttpContext context, SessionStore store, LiveFeed feed, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    await feed.PublishAsync(id, () => store.Pause(id));
    await radio.SendAsync(id);
    return Results.Ok();
});
// Optional race radio. Uploads and status need the session's publisher token; clip audio is public like the race view.
app.MapPut("/api/sessions/{id:guid}/radio/status", async (Guid id, RadioStatusUpdate update, HttpContext context, SessionStore store, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    var reply = store.RadioStatus(id, update);
    await radio.SendAsync(id);
    return Results.Ok(reply);
});
app.MapPut("/api/sessions/{id:guid}/radio/music", async (Guid id, RadioMusicPlaylist playlist, HttpContext context, SessionStore store, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    var reply = store.SetMusic(id, playlist);
    await radio.SendAsync(id);
    return Results.Ok(reply);
});
// One MP3 track as the raw request body. Only an authorized publisher may send the larger body this endpoint allows.
app.MapPut("/api/sessions/{id:guid}/radio/music/{trackId}", async (Guid id, string trackId, HttpContext context, SessionStore store, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    if (!RadioMusic.IsId(trackId) || context.Request.ContentType != RadioMusic.ContentType) { return Results.BadRequest(); }
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    { limit.MaxRequestBodySize = RadioMusic.MaxTrackBytes; }
    using var body = new MemoryStream();
    var buffer = new byte[81920]; int count;
    while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
    {
        if (body.Length + count > RadioMusic.MaxTrackBytes) { return Results.StatusCode(413); }
        body.Write(buffer, 0, count);
    }
    var reply = store.AddMusic(id, trackId, body.ToArray());
    await radio.SendAsync(id);
    return Results.Ok(reply);
});
// Content addressed and immutable: viewers and proxies may cache a track.
app.MapGet("/api/sessions/{id:guid}/radio/music/{trackId}", (Guid id, string trackId, HttpContext context, SessionStore store) =>
{
    if (!RadioMusic.IsId(trackId) || store.MusicAudio(id, trackId) is not { } music) { return Results.NotFound(); }
    context.Response.Headers.CacheControl = "public, max-age=86400, immutable";
    return Results.Bytes(music, RadioMusic.ContentType, enableRangeProcessing: true);
});
app.MapPost("/api/sessions/{id:guid}/radio/clips", async (Guid id, RadioClipUpload clip, HttpContext context, SessionStore store, RadioBroadcaster radio) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    store.AddClip(id, clip);
    await radio.SendAsync(id);
    return Results.Ok();
});
app.MapGet("/api/sessions/{id:guid}/radio/clips/{clipId:guid}", (Guid id, Guid clipId, SessionStore store) =>
    store.ClipAudio(id, clipId) is { } clip ? Results.Bytes(clip.Audio, clip.ContentType) : Results.NotFound());
// Optional features, so a publisher can tell a server with PDF documents from an older one (which answers 404 here).
app.MapGet("/api/capabilities", (SessionStore store) => Results.Ok(new LiveCapabilities(LiveProtocol.Version, store.DocumentCapability)));
// PDF documents: RAM-only and content addressed, separate from result publishing. The publisher declares the complete manifest, then
// uploads the bytes the server reports missing, one request each. Everything else here is public like the race view, but only
// documents of the active manifest are served.
app.MapPut("/api/sessions/{id:guid}/documents", (Guid id, LiveDocumentManifest manifest, HttpContext context, SessionStore store) =>
    Authorize(context, store, id) is null ? Results.Unauthorized() : Results.Ok(store.SetDocuments(id, manifest)));
app.MapGet("/api/sessions/{id:guid}/documents", (Guid id, SessionStore store) => Results.Ok(new LiveDocumentList(store.Documents(id))));
// One PDF as the raw request body. The session token is checked and the document must be listed before the body limit is raised to
// the declared size (at most 10 MiB) and any byte is read, so an unauthorized request never gets the larger limit.
app.MapPut("/api/sessions/{id:guid}/documents/{documentId}", async (Guid id, string documentId, HttpContext context, SessionStore store) =>
{
    if (Authorize(context, store, id) is null) { return Results.Unauthorized(); }
    if (!LiveDocuments.IsId(documentId)) { return Results.BadRequest(); }
    if (store.DocumentSlot(id, documentId) is not { } declared) { return Results.Conflict(); }
    if (!string.Equals(context.Request.ContentType, LiveDocuments.ContentType, StringComparison.OrdinalIgnoreCase)) { return Results.StatusCode(415); }
    if (context.Request.ContentLength is { } length && length != declared.Bytes) { return Results.StatusCode(length > declared.Bytes ? 413 : 400); }
    // Server-wide capacity (stored documents plus uploads in flight) is reserved before the limit is raised, the buffer is allocated
    // or any byte is read, so an over-capacity upload is refused at once (also for Expect: 100-continue). The reservation is released
    // on every exit; a stored document needs no upload.
    using var reservation = store.ReserveUpload(id, documentId);
    if (reservation is null) { return Results.Ok(); }
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    { limit.MaxRequestBodySize = declared.Bytes; }
    // A slow or stalled upload is dropped after a bounded time; nothing is stored for it.
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    deadline.CancelAfter(documentUploadTimeout);
    byte[] body; var received = 0;
    try
    {
        // The %PDF- prefix is read first, so a request that is not a PDF never allocates the full buffer.
        var head = new byte[Math.Min("%PDF-"u8.Length, declared.Bytes)];
        while (received < head.Length)
        {
            var read = await context.Request.Body.ReadAsync(head.AsMemory(received), deadline.Token);
            if (read == 0) { return Results.BadRequest(); }
            received += read;
        }
        if (!LiveDocuments.HasPdfPrefix(head)) { return Results.BadRequest(); }
        body = new byte[declared.Bytes]; head.CopyTo(body, 0);
        int count;
        while (received < body.Length && (count = await context.Request.Body.ReadAsync(body.AsMemory(received), deadline.Token)) > 0) { received += count; }
        // Exactly the declared size is expected: any further byte makes the upload too large.
        if (received == body.Length && await context.Request.Body.ReadAsync(new byte[1], deadline.Token) > 0) { return Results.StatusCode(413); }
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(408); }
    catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return Results.StatusCode(413); }
    if (received != body.Length) { return Results.BadRequest(); }
    store.AddDocument(id, documentId, body);
    return Results.Ok();
});
app.MapGet("/api/sessions/{id:guid}/documents/{documentId}", (Guid id, string documentId, HttpContext context, SessionStore store) =>
{
    if (!LiveDocuments.IsId(documentId) || store.Document(id, documentId) is not { } document) { return Results.NotFound(); }
    var headers = context.Response.Headers;
    headers.ContentDisposition = LiveDocuments.ContentDisposition(document.Info.FileName);
    headers.ContentSecurityPolicy = LiveDocuments.ContentSecurityPolicy;
    headers.XContentTypeOptions = "nosniff";
    return Results.Bytes(document.Bytes, LiveDocuments.ContentType, enableRangeProcessing: true);
});
app.MapDelete("/api/sessions/{id:guid}", Delete);
app.MapDelete("/api/sessions/{id:guid}/data", Delete);
app.MapHub<LiveHub>("/live").RequireRateLimiting("viewers");
app.MapGet("/r/{id:guid}", (IWebHostEnvironment env) => Results.File(Path.Combine(env.WebRootPath, "index.html"), "text/html"));
app.Run();

static string Client(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
static string PublicBase(HttpContext context, IConfiguration config)
    => config["LiveTiming:PublicBaseUrl"] ?? $"{context.Request.Scheme}://{context.Request.Host}";
static LiveGrant? Authorize(HttpContext context, SessionStore store, Guid id)
{
    var header = context.Request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.Ordinal) ? store.Authorize(id, header[7..]) : null;
}
static async Task<IResult> Delete(Guid id, HttpContext context, SessionStore store, LiveFeed feed, RadioBroadcaster radio)
{
    if (Authorize(context, store, id) is not { } grant) { return Results.Unauthorized(); }
    await feed.DeleteAsync(id, () => store.Delete(id, grant)); // Radio clips are part of the session and are removed with it.
    await radio.SendAsync(id, force: true);
    return Results.NoContent();
}
