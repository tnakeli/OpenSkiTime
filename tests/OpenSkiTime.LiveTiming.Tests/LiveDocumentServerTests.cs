using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Publishing;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

// PDF documents on the wire: the real server process and the content-addressed transport client. Process tests share a collection
// so that timeouts are not skewed by other CPU-heavy tests.
[Collection("Live timing processes")]
public sealed class LiveDocumentServerTests
{
    private const int Mib = 1024 * 1024;
    private static byte[] Pdf(int size, int seed) => LiveDocumentTests.Pdf(size, seed);
    private static LiveDocumentInfo Info(byte[] pdf, string title = "Start list", string fileName = "start-list.pdf") => LiveDocumentTests.Info(pdf, title, fileName);
    private static string Id(byte[] pdf) => LiveDocuments.Id(pdf);

    private static async Task<LiveSession> Publish(HttpClient http, ServerProcess server)
    {
        using var creation = server.CreateSession();
        using var created = await http.SendAsync(creation);
        created.EnsureSuccessStatusCode();
        var session = (await created.Content.ReadFromJsonAsync<LiveSession>(LiveJson.Options))!;
        await Restore(http, server, session);
        return session;
    }
    private static async Task Restore(HttpClient http, ServerProcess server, LiveSession session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{server.Endpoint}/api/sessions/{session.SessionId}/state") { Content = JsonContent.Create(SyntheticRace.Create(3), options: LiveJson.Options) };
        request.Headers.Authorization = new("Bearer", session.PublisherToken);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }
    private static string Url(ServerProcess server, LiveSession session, string? id = null) => $"{server.Endpoint}/api/sessions/{session.SessionId}/documents" + (id is null ? "" : "/" + id);
    private static async Task<HttpResponseMessage> Declare(HttpClient http, ServerProcess server, LiveSession session, string? token, params LiveDocumentInfo[] documents)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Url(server, session)) { Content = JsonContent.Create(new LiveDocumentManifest(documents), options: LiveJson.Options) };
        if (token is not null) { request.Headers.Authorization = new("Bearer", token); }
        return await http.SendAsync(request);
    }
    private static async Task<HttpStatusCode> Upload(HttpClient http, ServerProcess server, LiveSession session, string id, byte[] body, string? token, string contentType = "application/pdf")
    {
        // Expect: 100-continue, like the publisher: a refusal arrives before the body is sent, so the client reads the status.
        using var request = new HttpRequestMessage(HttpMethod.Put, Url(server, session, id)) { Content = new ByteArrayContent(body) };
        request.Headers.ExpectContinue = true;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        if (token is not null) { request.Headers.Authorization = new("Bearer", token); }
        using var response = await Uploads.SendAsync(request);
        return response.StatusCode;
    }
    // The client waits for the server's answer to Expect: 100-continue far longer than the default second, so a slow
    // runner never starts sending a body that the server refuses (which would end in a broken pipe instead of the status).
    private static readonly HttpClient Uploads = new(new SocketsHttpHandler { Expect100ContinueTimeout = TimeSpan.FromSeconds(30) })
    {
        Timeout = TimeSpan.FromSeconds(60),
    };
    private static async Task<string[]> Listed(HttpClient http, ServerProcess server, LiveSession session)
        => (await http.GetFromJsonAsync<LiveDocumentList>(Url(server, session), LiveJson.Options))!.Documents.Select(x => x.Id).ToArray();
    private static async Task<HttpStatusCode> Fetch(HttpClient http, ServerProcess server, LiveSession session, string id) => (await http.GetAsync(Url(server, session, id))).StatusCode;

    [Fact]
    public async Task AtomicReplacementRetainsPublishedBytesUntilAValidUploadAndUncheckRemovesThem()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient();
        var session = await Publish(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var original = Pdf(128, 1);
        var replacement = Pdf(144, 2);
        var name = "start-list.pdf";
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await using var viewer = await HubViewer.ConnectAsync(server.Endpoint);
        await viewer.WatchAsync(session.SessionId, sync: true);
        await viewer.WaitAsync(x => x.Target == "Sync");
        await viewer.SendAsync("WatchDocuments");
        var subscribed = await viewer.WaitAsync(x => x.Target == "DocumentsChanged");

        await publisher.SyncAsync([new("Start list", name, original, at)], [name], default);
        var published = await viewer.WaitAsync(x => x.Target == "DocumentsChanged" && x.Index > subscribed.Index);

        using var declaration = new HttpRequestMessage(HttpMethod.Put, $"{server.Endpoint}/api/sessions/{session.SessionId}/document-selection")
        {
            Content = JsonContent.Create(new LiveDocumentManifest([Info(replacement) with { UpdatedAt = at.AddMinutes(1) }], [name]), options: LiveJson.Options),
        };
        declaration.Headers.Authorization = new("Bearer", session.PublisherToken);
        using var reply = await http.SendAsync(declaration);
        reply.EnsureSuccessStatusCode();
        Assert.Equal([Id(original)], await Listed(http, server, session));
        Assert.Equal(original, await http.GetByteArrayAsync(Url(server, session, Id(original))));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(http, server, session, Id(replacement), Pdf(144, 3), session.PublisherToken));
        Assert.Equal([Id(original)], await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(replacement)));

        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(replacement), replacement, session.PublisherToken));
        var replaced = await viewer.WaitAsync(x => x.Target == "DocumentsChanged" && x.Index > published.Index);
        var listed = Assert.Single((await http.GetFromJsonAsync<LiveDocumentList>(Url(server, session), LiveJson.Options))!.Documents);
        Assert.Equal(at.AddMinutes(1), listed.UpdatedAt);
        Assert.Equal(Id(replacement), listed.Id);
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(original)));
        Assert.Equal(replacement, await http.GetByteArrayAsync(Url(server, session, Id(replacement))));
        await publisher.SyncAsync([], [], default);
        await viewer.WaitAsync(x => x.Target == "DocumentsChanged" && x.Index > replaced.Index);
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(replacement)));
    }

    [Fact]
    public async Task ReceiptMismatchAndOutdatedFilesLeaveThePreviousCopyPublished()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient();
        var session = await Publish(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var original = Pdf(128, 1);
        var modified = Pdf(128, 2);
        var name = "start-list.pdf";
        await publisher.SyncAsync([new("Start list", name, original)], [name], default);

        var path = Path.GetTempFileName();
        try
        {
            var report = new LivePdfSource(name, "Start list", path, Id(original), null);
            await File.WriteAllBytesAsync(path, modified);
            var selection = new LivePdfSelection(Guid.NewGuid(), [report]);
            Assert.Contains("differs from its generation receipt", Assert.Single((await LivePdfSynchronization.SyncAsync(publisher, selection, default)).Reports).Message);
            Assert.Equal([Id(original)], await Listed(http, server, session));
            Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(modified)));

            selection = selection with { Reports = [report with { ReceiptHash = Id(modified), Current = false }] };
            Assert.StartsWith("Outdated", Assert.Single((await LivePdfSynchronization.SyncAsync(publisher, selection, default)).Reports).Message);
            Assert.Equal([Id(original)], await Listed(http, server, session));
            var nonPdf = "synthetic text"u8.ToArray();
            await File.WriteAllBytesAsync(path, nonPdf);
            selection = selection with { Reports = [report with { ReceiptHash = Id(nonPdf) }] };
            Assert.Contains("not a PDF", Assert.Single((await LivePdfSynchronization.SyncAsync(publisher, selection, default)).Reports).Message);
            Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(nonPdf)));

            File.Delete(path);
            Assert.Contains("missing", Assert.Single((await LivePdfSynchronization.SyncAsync(publisher, selection, default)).Reports).Message);
            Assert.Equal([Id(original)], await Listed(http, server, session));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnauthorizedUploadsAreRefusedBeforeTheBodyLimitIsRaisedAndTheLimitIsRaisedOnlyForTheDocument()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server); var other = await Publish(http, server);
        var big = Pdf(3 * Mib, 1); // Above the 2 MiB default body limit of the other endpoints.
        Assert.Equal(HttpStatusCode.OK, (await Declare(http, server, session, session.PublisherToken)).StatusCode);
        (await Declare(http, server, session, session.PublisherToken, Info(big))).EnsureSuccessStatusCode();
        // No token, a malformed token, another session's token: 401 and nothing is read or stored, whatever the size.
        Assert.Equal(HttpStatusCode.Unauthorized, await Upload(http, server, session, Id(big), big, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Upload(http, server, session, Id(big), big, "not-a-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Upload(http, server, session, Id(big), big, other.PublisherToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await Upload(http, server, session, Id(big), Pdf(11 * Mib, 2), null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Declare(http, server, session, null, Info(big))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Declare(http, server, session, other.PublisherToken)).StatusCode);
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(big)));
        // The authorized upload gets the larger limit; the state endpoint keeps the default one.
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(big), big, session.PublisherToken));
        Assert.Equal([Id(big)], await Listed(http, server, session));
        using var state = new HttpRequestMessage(HttpMethod.Put, $"{server.Endpoint}/api/sessions/{session.SessionId}/state") { Content = new ByteArrayContent(new byte[3 * Mib]) };
        state.Content.Headers.ContentType = new("application/json"); state.Headers.Authorization = new("Bearer", session.PublisherToken);
        state.Headers.ExpectContinue = true; // the server refuses the declared length before the body is sent
        using var tooLarge = await Uploads.SendAsync(state);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact]
    public async Task InvalidUploadsAndManifestsAreRejectedWithoutStoringAnything()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server); var token = session.PublisherToken;
        var good = Pdf(5000, 1);
        (await Declare(http, server, session, token, Info(good))).EnsureSuccessStatusCode();
        // Wrong hash (right size), wrong size either way, a body that is not a PDF, wrong content type, unlisted and malformed IDs.
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(http, server, session, Id(good), Pdf(5000, 2), token));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(http, server, session, Id(good), good[..4999], token));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Upload(http, server, session, Id(good), [.. good, 0], token));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Upload(http, server, session, Id(good), good, token, "text/plain"));
        Assert.Equal(HttpStatusCode.Conflict, await Upload(http, server, session, Id(Pdf(300, 9)), Pdf(300, 9), token));
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(http, server, session, new string('A', 64), good, token));
        var text = new byte[5000]; new Random(3).NextBytes(text);
        (await Declare(http, server, session, token, Info(good), Info(text, "Text", "text.pdf"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, await Upload(http, server, session, Id(text), text, token));
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(good)));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(text)));
        // Exactly 10 MiB is accepted; one more byte is not, and the manifest cannot declare more.
        var max = Pdf(10 * Mib, 4);
        (await Declare(http, server, session, token, Info(max))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Upload(http, server, session, Id(max), [.. max, 0], token));
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(max), max, token));
        Assert.Equal([Id(max)], await Listed(http, server, session));
        // Unsanitized metadata, too many documents, too much per session: 400, and the active manifest and its bytes stay.
        foreach (var bad in new[] { Info(good, "<script>alert(1)</script>"), Info(good, fileName: "a\r\nSet-Cookie: x=1.pdf"), Info(good, fileName: "../x.pdf"),
            Info(good, "x‮y"), Info(good) with { Id = Id(good).ToUpperInvariant() }, Info(good) with { Bytes = 10 * Mib + 1 } })
        { Assert.Equal(HttpStatusCode.BadRequest, (await Declare(http, server, session, token, Info(max), bad)).StatusCode); }
        Assert.Equal(HttpStatusCode.BadRequest, (await Declare(http, server, session, token, [.. Enumerable.Range(0, 21).Select(i => Info(Pdf(100, i), fileName: $"d{i}.pdf"))])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Declare(http, server, session, token, Enumerable.Range(0, 6).Select(i => new LiveDocumentInfo(Id(Pdf(100, 50 + i)), "Big", $"b{i}.pdf", 9 * Mib)).ToArray())).StatusCode);
        Assert.Equal([Id(max)], await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.OK, await Fetch(http, server, session, Id(max)));
    }

    [Fact]
    public async Task ServedDocumentsHaveTheirSecurityHeadersAndOnlyListedDocumentsOfTheSessionAreServed()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server); var other = await Publish(http, server);
        var pdf = Pdf(20_000, 1);
        (await Declare(http, server, session, session.PublisherToken, Info(pdf, "Start list, run 1", "start-list.pdf"))).EnsureSuccessStatusCode();
        await Upload(http, server, session, Id(pdf), pdf, session.PublisherToken);
        using var response = await http.GetAsync(Url(server, session, Id(pdf)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.ToString());
        Assert.Equal(["nosniff"], response.Headers.GetValues("X-Content-Type-Options"));
        Assert.Equal("inline; filename=\"start-list.pdf\"", response.Content.Headers.ContentDisposition!.ToString());
        Assert.Equal([LiveDocuments.ContentSecurityPolicy], response.Headers.GetValues("Content-Security-Policy"));
        Assert.Equal(["no-store"], response.Headers.GetValues("Cache-Control"));
        Assert.Equal(pdf, await response.Content.ReadAsByteArrayAsync());
        // Browsers' PDF viewers fetch ranges.
        using var range = new HttpRequestMessage(HttpMethod.Get, Url(server, session, Id(pdf)));
        range.Headers.Range = new RangeHeaderValue(0, 4);
        using var partial = await http.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("%PDF-", await partial.Content.ReadAsStringAsync());
        // The listing carries the sanitized metadata and nothing else about the bytes.
        var list = (await http.GetFromJsonAsync<LiveDocumentList>(Url(server, session), LiveJson.Options))!;
        Assert.Equal([new LiveDocumentInfo(Id(pdf), "Start list, run 1", "start-list.pdf", 20_000)], list.Documents);
        // Another session lists nothing and gets 404 for this ID; unknown sessions and malformed IDs answer 404, too.
        Assert.Empty(await Listed(http, server, other));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, other, Id(pdf)));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, new string('0', 64)));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, "not-an-id"));
        // The other session cannot overwrite this one's document, with its own token or this one's ID.
        Assert.Equal(HttpStatusCode.Conflict, await Upload(http, server, other, Id(pdf), pdf, other.PublisherToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await Upload(http, server, session, Id(pdf), pdf, other.PublisherToken));
        // A document that the active manifest no longer lists is gone at once.
        (await Declare(http, server, session, session.PublisherToken)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(pdf)));
        // A server that serves documents says so.
        var capabilities = (await http.GetFromJsonAsync<LiveCapabilities>($"{server.Endpoint}/api/capabilities", LiveJson.Options))!;
        Assert.Equal(new LiveDocumentCapability(20, 10 * Mib, 50 * Mib, 256L * Mib, AtomicReplacement: true), capabilities.Documents);
    }

    [Fact]
    public async Task TheServerWideLimitIsConfigurableAndRefusesWithoutEvictingAnotherSession()
    {
        await using var server = new ServerProcess(environment: new Dictionary<string, string> { ["LiveTiming__DocumentMaxMegabytes"] = "1" });
        await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var victim = await Publish(http, server); var attacker = await Publish(http, server);
        var kept = Pdf(600_000, 1); var refused = Pdf(600_000, 2);
        (await Declare(http, server, victim, victim.PublisherToken, Info(kept))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, victim, Id(kept), kept, victim.PublisherToken));
        (await Declare(http, server, attacker, attacker.PublisherToken, Info(refused))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Upload(http, server, attacker, Id(refused), refused, attacker.PublisherToken));
        Assert.Empty(await Listed(http, server, attacker));
        Assert.Equal([Id(kept)], await Listed(http, server, victim));
        Assert.Equal(HttpStatusCode.OK, await Fetch(http, server, victim, Id(kept)));
        var capabilities = (await http.GetFromJsonAsync<LiveCapabilities>($"{server.Endpoint}/api/capabilities", LiveJson.Options))!;
        Assert.Equal(1L * Mib, capabilities.Documents!.MaxServerBytes);
    }

    [Fact]
    public async Task DocumentsGoWithDeletedSessionsAndAServerRestartAsksForTheMissingBytes()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var pdf = Pdf(30_000, 1);
        var removed = await Publish(http, server); var wiped = await Publish(http, server); var survivor = await Publish(http, server);
        foreach (var session in new[] { removed, wiped, survivor })
        {
            (await Declare(http, server, session, session.PublisherToken, Info(pdf))).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(pdf), pdf, session.PublisherToken));
        }
        foreach (var (session, suffix) in new[] { (removed, ""), (wiped, "/data") })
        {
            using var delete = new HttpRequestMessage(HttpMethod.Delete, $"{server.Endpoint}/api/sessions/{session.SessionId}{suffix}");
            delete.Headers.Authorization = new("Bearer", session.PublisherToken);
            Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(delete)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(pdf)));
            Assert.Empty(await Listed(http, server, session));
            Assert.Equal(HttpStatusCode.Unauthorized, (await Declare(http, server, session, session.PublisherToken, Info(pdf))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, await Fetch(http, server, survivor, Id(pdf))); // Another session keeps its document.
        // Restart: RAM is empty, the stateless token still works. Nothing is served, a manifest needs the state first (409, like
        // results), then every document is reported missing and uploading them restores the viewer's document.
        await server.Kill(); await server.Start();
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, survivor, Id(pdf)));
        Assert.Empty(await Listed(http, server, survivor));
        Assert.Equal(HttpStatusCode.Conflict, (await Declare(http, server, survivor, survivor.PublisherToken, Info(pdf))).StatusCode);
        await Restore(http, server, survivor);
        using var declared = await Declare(http, server, survivor, survivor.PublisherToken, Info(pdf));
        declared.EnsureSuccessStatusCode();
        Assert.Equal([Id(pdf)], (await declared.Content.ReadFromJsonAsync<LiveDocumentManifestReply>(LiveJson.Options))!.Missing);
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, survivor, Id(pdf), pdf, survivor.PublisherToken));
        Assert.Equal(HttpStatusCode.OK, await Fetch(http, server, survivor, Id(pdf)));
    }

    [Fact]
    public async Task ThePublisherNegotiatesAndSyncsOnlyMissingDocumentsIncludingAfterARestart()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        using var documents = new LiveDocumentPublisher(server.Endpoint, session);
        Assert.Equal(new LiveDocumentCapability(20, 10 * Mib, 50 * Mib, 256L * Mib, AtomicReplacement: true), await documents.NegotiateAsync(CancellationToken.None));
        var first = new LiveDocument("Start list", "start-list.pdf", Pdf(40_000, 1)); var second = new LiveDocument("Results", "results.pdf", Pdf(50_000, 2));
        var sync = await documents.SyncAsync([first, second], CancellationToken.None);
        Assert.Equal([first.Id, second.Id], sync.Uploaded);
        Assert.Equal([first.Id, second.Id], await Listed(http, server, session));
        // Nothing changed: the manifest is declared again, no bytes are sent.
        sync = await documents.SyncAsync([first, second], CancellationToken.None);
        Assert.Empty(sync.Uploaded); Assert.Equal([first.Id, second.Id], sync.AlreadyStored);
        // Dropping one removes it on the server; a locally invalid or over-limit set never reaches the server.
        await documents.SyncAsync([second], CancellationToken.None);
        Assert.Equal([second.Id], await Listed(http, server, session));
        await Assert.ThrowsAsync<LiveValidationException>(() => documents.SyncAsync([new("<b>", "x.pdf", Pdf(100, 3))], CancellationToken.None));
        await Assert.ThrowsAsync<LiveValidationException>(() => documents.SyncAsync([new("Fake", "fake.pdf", "not a pdf at all"u8.ToArray())], CancellationToken.None));
        Assert.Equal([second.Id], await Listed(http, server, session));
        // Restart: the state is published again, then the missing bytes are uploaded again.
        await server.Kill(); await server.Start();
        await Assert.ThrowsAsync<IOException>(() => documents.SyncAsync([second], CancellationToken.None)); // No state yet.
        await Restore(http, server, session);
        sync = await documents.SyncAsync([second], CancellationToken.None);
        Assert.Equal([second.Id], sync.Uploaded);
        Assert.Equal([second.Id], await Listed(http, server, session));
        // A wrong credential is reported as such.
        using var wrong = new LiveDocumentPublisher(server.Endpoint, session with { PublisherToken = "wrong" });
        await Assert.ThrowsAsync<LiveValidationException>(() => wrong.SyncAsync([second], CancellationToken.None));
    }

    [Fact]
    public async Task AnOlderServerWithoutDocumentEndpointsIsReportedAsUnsupportedAndResultsStillPublish()
    {
        var port = ProcessFixture.Port();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var session = new LiveSession(Guid.NewGuid(), "synthetic-token", DateTimeOffset.UtcNow.AddDays(1), "http://localhost/r/x");
        var paths = new List<string>();
        // The endpoints of live protocol 2 before documents: no /api/capabilities, no documents.
        app.MapPost("/api/sessions", () => Results.Ok(session));
        app.MapPut("/api/sessions/{id:guid}/state", (HttpContext context) => { paths.Add(context.Request.Path); return Results.Ok(); });
        await app.StartAsync();
        try
        {
            var endpoint = $"http://127.0.0.1:{port}";
            using var publisher = new StandalonePublisher(endpoint);
            using var documents = new LiveDocumentPublisher(endpoint, session);
            await Assert.ThrowsAsync<LiveDocumentsUnsupportedException>(() => documents.NegotiateAsync(CancellationToken.None));
            await Assert.ThrowsAsync<LiveDocumentsUnsupportedException>(() => documents.SyncAsync([new("Start list", "start-list.pdf", Pdf(100, 1))], CancellationToken.None));
            await publisher.PublishAsync(SyntheticRace.Create(3), false, CancellationToken.None);
            Assert.Single(paths);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
        Assert.Equal(2, LiveProtocol.Version); // PDF documents do not change the protocol that result publishing speaks.
    }

    [Fact]
    public async Task ResultsTakePriorityOverAPdfOnTheSameConstrainedUplink()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var uplink = new SemaphoreSlim(1);
        var pdfStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var results = new StandalonePublisher(server.Endpoint, session, handler: new SharedUplinkHandler(uplink));
        using var documents = new LiveDocumentPublisher(server.Endpoint, session, handler: new SharedUplinkHandler(uplink, pdfStarted));
        var large = new LiveDocument("Large start list", "large.pdf", Pdf(8 * Mib, 7));
        var upload = documents.SyncAsync([large], deadline.Token);
        await pdfStarted.Task.WaitAsync(deadline.Token);
        Assert.False(upload.IsCompleted);

        using var resultDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        resultDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        var state = SyntheticRace.Create(2000);
        await results.PublishAsync(state, true, resultDeadline.Token);
        for (var i = 1; i <= 3; i++)
        {
            state = SyntheticRace.Update(state, i, LiveStatus.OnCourse);
            await results.PublishAsync(state, false, resultDeadline.Token);
        }
        var served = await http.GetFromJsonAsync<LiveSnapshot>($"{server.Endpoint}/api/sessions/{session.SessionId}/state", LiveJson.Options, deadline.Token);
        Assert.Equal(4, served!.Version);
        Assert.All(served.Runs[0].Results.Take(3), row => Assert.Equal(LiveStatus.OnCourse, row.Status));
        var deferred = await upload.WaitAsync(resultDeadline.Token);
        Assert.Empty(deferred.Uploaded);
        Assert.Equal([large.Id], deferred.Deferred!);
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal([large.Id], (await documents.SyncAsync([large], deadline.Token)).Uploaded);
        Assert.Equal([large.Id], await Listed(http, server, session));
        Assert.Equal(large.Content, await http.GetByteArrayAsync(Url(server, session, large.Id), deadline.Token));
    }

    [Fact]
    public async Task ASlowPublisherUploadIsBoundedByItsTimeout()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var session = await Publish(http, server);
        var stalled = new LiveDocument("Stalled", "stalled.pdf", Pdf(6 * Mib, 8));
        using var bounded = new LiveDocumentPublisher(server.Endpoint, session, uploadTimeout: TimeSpan.FromSeconds(1), handler: new TrickleHandler(TimeSpan.FromMilliseconds(100)));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<IOException>(() => bounded.SyncAsync([stalled], CancellationToken.None));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"The upload timeout took {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Empty(await Listed(http, server, session));
        using var results = new StandalonePublisher(server.Endpoint, session);
        await results.PublishAsync(SyntheticRace.Create(3), true, CancellationToken.None);
    }

    // Both clients write real request bodies through the same serial link, one chunk at a time.
    private sealed class SharedUplinkHandler(SemaphoreSlim link, TaskCompletionSource? pdfStarted = null)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not { } original) { return await base.SendAsync(request, ct); }
            using (original)
            {
                var started = original.Headers.ContentType?.MediaType == LiveDocuments.ContentType ? pdfStarted : null;
                request.Content = new SharedUplinkContent(await original.ReadAsByteArrayAsync(ct), link, started);
                foreach (var header in original.Headers) { request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value); }
                return await base.SendAsync(request, ct);
            }
        }
    }

    private sealed class SharedUplinkContent(byte[] bytes, SemaphoreSlim link, TaskCompletionSource? started) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            const int chunk = 64 * 1024;
            for (var offset = 0; offset < bytes.Length; offset += chunk)
            {
                await link.WaitAsync(ct);
                try
                {
                    await Task.Delay(30, ct);
                    await stream.WriteAsync(bytes.AsMemory(offset, Math.Min(chunk, bytes.Length - offset)), ct);
                    await stream.FlushAsync(ct);
                    started?.TrySetResult();
                }
                finally { link.Release(); }
            }
        }

        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
    }

    [Fact]
    public async Task TheServerDropsAnUploadThatTakesLongerThanItsTimeoutAndStoresNothing()
    {
        await using var server = new ServerProcess(environment: new Dictionary<string, string> { ["LiveTiming__DocumentUploadSeconds"] = "5" });
        await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        var pdf = Pdf(2 * Mib, 5);
        (await Declare(http, server, session, session.PublisherToken, Info(pdf))).EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, Url(server, session, Id(pdf))) { Content = new TrickleContent(pdf, TimeSpan.FromMilliseconds(500)) };
        request.Headers.Authorization = new("Bearer", session.PublisherToken);
        var clock = Stopwatch.StartNew();
        try
        {
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { } // The server may also just close the connection.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"The server waited {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Empty(await Listed(http, server, session));
        Assert.Equal(HttpStatusCode.NotFound, await Fetch(http, server, session, Id(pdf)));
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(pdf), pdf, session.PublisherToken)); // The slot is still usable.
    }

    // A request body written in small steps with a pause between them: a slow uplink.
    private sealed class TrickleContent : HttpContent
    {
        private readonly byte[] _data; private readonly TimeSpan _pause;
        public TrickleContent(byte[] data, TimeSpan pause)
        {
            _data = data; _pause = pause;
            Headers.ContentType = new MediaTypeHeaderValue(LiveDocuments.ContentType);
        }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            const int Chunk = 64 * 1024;
            for (var offset = 0; offset < _data.Length; offset += Chunk)
            {
                await stream.WriteAsync(_data.AsMemory(offset, Math.Min(Chunk, _data.Length - offset)));
                await stream.FlushAsync();
                await Task.Delay(_pause);
            }
        }
        protected override bool TryComputeLength(out long length) { length = _data.Length; return true; }
    }
    private sealed class TrickleHandler(TimeSpan pause) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/documents/", StringComparison.Ordinal) && request.Content is not null)
            { request.Content = new TrickleContent(await request.Content.ReadAsByteArrayAsync(ct), pause); }
            return await base.SendAsync(request, ct);
        }
    }

    [Fact]
    public async Task ConcurrentUploadsBeyondTheServerWideBudgetAreRefusedWhileResultsAndStoredDocumentsStayAvailable()
    {
        await using var server = new ServerProcess(environment: new Dictionary<string, string> { ["LiveTiming__DocumentMaxMegabytes"] = "1" }); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        var stored = Pdf(300_000, 1); var slowOne = Pdf(600_000, 2); var excess = Pdf(600_000, 3);
        (await Declare(http, server, session, session.PublisherToken, Info(stored, fileName: "a.pdf"), Info(slowOne, fileName: "b.pdf"), Info(excess, fileName: "c.pdf"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(stored), stored, session.PublisherToken));
        // One upload holds its reservation while its body stalls after the first bytes.
        using var slowClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var stalled = new CancellationTokenSource();
        var slowRequest = new HttpRequestMessage(HttpMethod.Put, Url(server, session, Id(slowOne))) { Content = new StalledContent(slowOne, stalled.Token) };
        slowRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        slowRequest.Headers.Authorization = new("Bearer", session.PublisherToken);
        var slow = slowClient.SendAsync(slowRequest);
        await Task.Delay(1000);
        // 300,000 stored + 600,000 in flight + 600,000 more exceeds 1 MiB: refused before the body is read.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Upload(http, server, session, Id(excess), excess, session.PublisherToken));
        // Results and the stored document are unaffected.
        using var results = new StandalonePublisher(server.Endpoint, session);
        await results.PublishAsync(SyntheticRace.Create(3), false, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, await Fetch(http, server, session, Id(stored)));
        stalled.Cancel();
        try { using var _ = await slow; } catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { /* The stalled upload is abandoned. */ }
        Assert.Equal([Id(stored)], await Listed(http, server, session));
    }

    [Fact]
    public async Task StalledRetriesOfStoredDocumentsLeaveConnectionCapacityForResultPublishing()
    {
        // 10 connections: at most 5 may carry uploads, retries of stored documents included.
        await using var server = new ServerProcess(environment: new Dictionary<string, string> { ["LiveTiming__MaxConnections"] = "10" }); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        var pdfs = Enumerable.Range(1, 6).Select(i => Pdf(5000 + i, i)).ToArray();
        (await Declare(http, server, session, session.PublisherToken, [.. pdfs.Select((x, i) => Info(x, fileName: $"d{i}.pdf"))])).EnsureSuccessStatusCode();
        foreach (var pdf in pdfs) { Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, Id(pdf), pdf, session.PublisherToken)); }
        using var stalled = new CancellationTokenSource();
        var clients = new List<HttpClient>(); var retries = new List<Task<HttpResponseMessage>>();
        try
        {
            foreach (var pdf in pdfs.Take(5))
            {
                var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) }; clients.Add(client);
                var request = new HttpRequestMessage(HttpMethod.Put, Url(server, session, Id(pdf))) { Content = new StalledContent(pdf, stalled.Token) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                request.Headers.Authorization = new("Bearer", session.PublisherToken);
                retries.Add(client.SendAsync(request));
            }
            await Task.Delay(1000);
            // A sixth retry finds no upload slot, a duplicate of a held one is a conflict; neither holds a connection.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Upload(http, server, session, Id(pdfs[5]), pdfs[5], session.PublisherToken));
            Assert.Equal(HttpStatusCode.Conflict, await Upload(http, server, session, Id(pdfs[0]), pdfs[0], session.PublisherToken));
            // A separate result publisher still connects and publishes.
            using var results = new StandalonePublisher(server.Endpoint, session);
            await results.PublishAsync(SyntheticRace.Create(3), false, CancellationToken.None);
        }
        finally
        {
            stalled.Cancel();
            foreach (var retry in retries) { try { using var _ = await retry; } catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { /* Abandoned. */ } }
            foreach (var client in clients) { client.Dispose(); }
        }
        Assert.Equal(pdfs.Select(Id).OrderBy(x => x), (await Listed(http, server, session)).OrderBy(x => x));
    }

    private sealed class StalledContent(byte[] data, CancellationToken stop) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync(data.AsMemory(0, 1000)); await stream.FlushAsync();
            await Task.Delay(Timeout.Infinite, stop);
        }
        protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
    }

    [Fact]
    public async Task SlowDownloadsLeaveRoomForResultsAndReleaseSlotsAndMemory()
    {
        await using var server = new ServerProcess(environment: new Dictionary<string, string>
        {
            ["LiveTiming__MaxConnections"] = "10",
            ["LiveTiming__DocumentMaxMegabytes"] = "10"
        });
        await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var session = await Publish(http, server);
        var large = Pdf(9 * Mib, 7);
        var replacement = Pdf(2 * Mib, 8);
        var id = Id(large);
        var url = Url(server, session, id);
        using (var manifest = await Declare(http, server, session, session.PublisherToken, Info(large)))
        { manifest.EnsureSuccessStatusCode(); }
        Assert.Equal(HttpStatusCode.OK, await Upload(http, server, session, id, large, session.PublisherToken));

        using var slow = new HttpClient(new SocketsHttpHandler
        {
            ResponseDrainTimeout = TimeSpan.Zero,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 64 * 1024 };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var first = await slow.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        using var second = await slow.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using (var prompt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            prompt.CancelAfter(TimeSpan.FromSeconds(3));
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                using var rejected = await http.GetAsync(url, prompt.Token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
                Assert.True(rejected.Headers.ConnectionClose);
            }));

            using var results = new StandalonePublisher(server.Endpoint, session);
            var state = SyntheticRace.Create(3);
            await results.PublishAsync(state, true, prompt.Token);
            await results.PublishAsync(SyntheticRace.Update(state, 1, LiveStatus.OnCourse), false, prompt.Token);
            var served = await http.GetFromJsonAsync<LiveSnapshot>($"{server.Endpoint}/api/sessions/{session.SessionId}/state", LiveJson.Options, prompt.Token);
            Assert.Equal(2, served!.Version);
            Assert.Equal(LiveStatus.OnCourse, served.Runs[0].Results[0].Status);
        }

        using (var body = new MemoryStream(large.Length))
        {
            await first.Content.CopyToAsync(body, deadline.Token);
            Assert.Equal(large, body.ToArray());
        }
        // A one-byte range can now claim the freed slot while the other full response is still stalled.
        while (true)
        {
            using var range = new HttpRequestMessage(HttpMethod.Get, url);
            range.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(range, deadline.Token);
            if (response.StatusCode == HttpStatusCode.PartialContent) { break; }
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            await Task.Delay(50, deadline.Token);
        }

        using (var manifest = await Declare(http, server, session, session.PublisherToken, Info(replacement)))
        { manifest.EnsureSuccessStatusCode(); }
        var replacementId = Id(replacement);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Upload(http, server, session, replacementId, replacement, session.PublisherToken));
        second.Dispose();
        // Only a live lease on the removed 9 MiB PDF can prevent this 2 MiB upload from fitting.
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var status = await Upload(http, server, session, replacementId, replacement, session.PublisherToken);
            if (status == HttpStatusCode.OK) { break; }
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            await Task.Delay(50, deadline.Token);
        }
        Assert.Equal(replacement, await http.GetByteArrayAsync(Url(server, session, replacementId), deadline.Token));
    }

    [Fact]
    public async Task UploadsStayDeferredWhileResultsArePending()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        var pending = true;
        using var documents = new LiveDocumentPublisher(server.Endpoint, session, resultsPending: () => pending);
        var document = new LiveDocument("Start list", "start-list.pdf", Pdf(1000, 1));
        var sync = await documents.SyncAsync([document], CancellationToken.None);
        Assert.Empty(sync.Uploaded); Assert.Equal([document.Id], sync.Deferred!);
        Assert.Empty(await Listed(http, server, session)); // Nothing was uploaded while results were pending.
        pending = false;
        sync = await documents.SyncAsync([document], CancellationToken.None);
        Assert.Equal([document.Id], sync.Uploaded); Assert.Empty(sync.Deferred!);
    }

    [Fact]
    public async Task AnActiveUploadYieldsWhenResultsBecomePendingAndIsRetriedAfterwards()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await Publish(http, server);
        var pending = false;
        var large = new LiveDocument("Large start list", "large.pdf", Pdf(10 * Mib, 9));
        var previous = new LiveDocument("Previous start list", large.FileName, Pdf(128, 8));
        string[] keep = [large.FileName];
        using var initial = new LiveDocumentPublisher(server.Endpoint, session);
        await initial.SyncAsync([previous], keep, default);
        using var documents = new LiveDocumentPublisher(server.Endpoint, session, uploadTimeout: TimeSpan.FromSeconds(60),
            resultsPending: () => pending, handler: new TrickleHandler(TimeSpan.FromMilliseconds(50)));
        var clock = Stopwatch.StartNew();
        var sync = documents.SyncAsync([large], keep, CancellationToken.None);
        await Task.Delay(1000);
        Assert.False(sync.IsCompleted);
        pending = true; // A snapshot becomes due while the upload fills the uplink.
        var result = await sync;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"The upload held the uplink for {clock.Elapsed.TotalSeconds:0.0} s after results became pending.");
        Assert.Empty(result.Uploaded); Assert.Equal([large.Id], result.Deferred!);
        Assert.Equal([previous.Id], await Listed(http, server, session));
        Assert.Equal(previous.Content, await http.GetByteArrayAsync(Url(server, session, previous.Id)));
        pending = false;
        using var retry = new LiveDocumentPublisher(server.Endpoint, session);
        Assert.Equal([large.Id], (await retry.SyncAsync([large], keep, CancellationToken.None)).Uploaded);
        Assert.Equal([large.Id], await Listed(http, server, session));
    }

    [Fact]
    public async Task ARollbackToAServerWithoutDocumentsIsReportedExplicitlyToALongRunningPublisher()
    {
        var port = ProcessFixture.Port();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var session = new LiveSession(Guid.NewGuid(), "synthetic-token", DateTimeOffset.UtcNow.AddDays(1), "http://localhost/r/x");
        var rolledBack = false;
        var document = new LiveDocument("Start list", "start-list.pdf", Pdf(100, 1));
        app.MapGet("/api/capabilities", () => rolledBack ? Results.NotFound()
            : Results.Json(new LiveCapabilities(LiveProtocol.Version, new LiveDocumentCapability(20, 10 * Mib, 50 * Mib, 256 * Mib)), LiveJson.Options));
        app.MapPut("/api/sessions/{id:guid}/documents", (Guid id) => rolledBack ? Results.NotFound()
            : Results.Json(new LiveDocumentManifestReply([]), LiveJson.Options));
        app.MapPost("/api/sessions", () => Results.Ok(session));
        app.MapPut("/api/sessions/{id:guid}/state", () => Results.Ok());
        await app.StartAsync();
        try
        {
            var endpoint = $"http://127.0.0.1:{port}";
            using var publisher = new StandalonePublisher(endpoint);
            using var documents = new LiveDocumentPublisher(endpoint, session);
            Assert.Equal([document.Id], (await documents.SyncAsync([document], CancellationToken.None)).AlreadyStored);
            rolledBack = true;
            await Assert.ThrowsAsync<LiveDocumentsUnsupportedException>(() => documents.SyncAsync([document], CancellationToken.None));
            await publisher.PublishAsync(SyntheticRace.Create(3), false, CancellationToken.None);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }
}
