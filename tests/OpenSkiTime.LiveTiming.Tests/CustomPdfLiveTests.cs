using System.Net.Http.Json;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Publishing;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

// Custom PDFs reach the live server as staged files carrying their SHA-256: the worker verifies and publishes them like generated
// reports, so rename, replace, remove and the transport limits are checked against the real server process.
[Collection("Live timing processes")]
public sealed class CustomPdfLiveTests : IDisposable
{
    private const int Mib = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-CustomLive-" + Guid.NewGuid().ToString("N"));
    public CustomPdfLiveTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static async Task<LiveSession> PublishAsync(HttpClient http, ServerProcess server)
    {
        using var creation = server.CreateSession();
        using var created = await http.SendAsync(creation);
        created.EnsureSuccessStatusCode();
        var session = (await created.Content.ReadFromJsonAsync<LiveSession>(LiveJson.Options))!;
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{server.Endpoint}/api/sessions/{session.SessionId}/state")
        { Content = JsonContent.Create(SyntheticRace.Create(3), options: LiveJson.Options) };
        request.Headers.Authorization = new("Bearer", session.PublisherToken);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return session;
    }
    private static async Task<LiveDocumentInfo[]> ListedAsync(HttpClient http, ServerProcess server, LiveSession session)
        => (await http.GetFromJsonAsync<LiveDocumentList>($"{server.Endpoint}/api/sessions/{session.SessionId}/documents", LiveJson.Options))!.Documents;

    private LivePdfSource Source(string fileName, string title, byte[] pdf)
    {
        var path = Path.Combine(_root, LiveDocuments.Id(pdf) + ".pdf");
        File.WriteAllBytes(path, pdf);
        return new(fileName, title, path, LiveDocuments.Id(pdf), new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero), Embedded: true);
    }

    [Fact]
    public async Task CustomPdfsPublishRenameReplaceAndRemoveWithTheSameSelectionAsReports()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient();
        var session = await PublishAsync(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var race = Guid.NewGuid();
        var rules = LiveDocumentTests.Pdf(2000, 1);
        var map = LiveDocumentTests.Pdf(3000, 2);
        var first = new LivePdfSelection(race, [Source("rules.pdf", "Event rules", rules), Source("map.pdf", "Course map", map)]);
        var result = await LivePdfSynchronization.SyncAsync(publisher, first, default);
        Assert.All(result.Reports, x => Assert.Equal("Published", x.Message));
        Assert.Equal([("Course map", "map.pdf", LiveDocuments.Id(map)), ("Event rules", "rules.pdf", LiveDocuments.Id(rules))],
            (await ListedAsync(http, server, session)).Select(x => (x.Title, x.FileName, x.Id)).Order());

        // Rename: same bytes and file, new title.
        var renamed = new LivePdfSelection(race, [Source("rules.pdf", "Event rules 2", rules), first.Reports[1]]);
        await LivePdfSynchronization.SyncAsync(publisher, renamed, default);
        Assert.Contains(await ListedAsync(http, server, session), x => x is { Title: "Event rules 2", FileName: "rules.pdf" } && x.Id == LiveDocuments.Id(rules));
        Assert.Equal(2, (await ListedAsync(http, server, session)).Length);

        // Replace: new bytes under the new name; the old bytes are gone.
        var rules2 = LiveDocumentTests.Pdf(2500, 3);
        var replaced = new LivePdfSelection(race, [Source("rules-v2.pdf", "Event rules 2", rules2), first.Reports[1]]);
        await LivePdfSynchronization.SyncAsync(publisher, replaced, default);
        var listed = await ListedAsync(http, server, session);
        Assert.Equal(new[] { LiveDocuments.Id(map), LiveDocuments.Id(rules2) }.Order(), listed.Select(x => x.Id).Order());
        Assert.DoesNotContain(listed, x => x.Id == LiveDocuments.Id(rules));
        using var download = await http.GetAsync($"{server.Endpoint}/api/sessions/{session.SessionId}/documents/{LiveDocuments.Id(rules2)}");
        Assert.Equal(rules2, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal("inline; filename=\"rules-v2.pdf\"", download.Content.Headers.GetValues("Content-Disposition").Single());

        // Remove while the publisher is stopped (removals only): the selection no longer lists the PDF, nothing is uploaded.
        var removed = new LivePdfSelection(race, [replaced.Reports[1]]);
        await LivePdfSynchronization.SyncAsync(publisher, removed, default, removalsOnly: true);
        Assert.Equal([LiveDocuments.Id(map)], (await ListedAsync(http, server, session)).Select(x => x.Id));
        await LivePdfSynchronization.SyncAsync(publisher, new(race, []), default);
        Assert.Empty(await ListedAsync(http, server, session));
    }

    [Fact]
    public async Task TwoSelectedCopiesOfTheSamePdfPublishOnceAndNameTheDuplicateWithoutBlockingOtherPdfs()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient();
        var session = await PublishAsync(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var race = Guid.NewGuid();
        var map = LiveDocumentTests.Pdf(3000, 2);
        var rules = LiveDocumentTests.Pdf(2000, 1);
        var selection = new LivePdfSelection(race, [Source("map-a.pdf", "Course map", map), Source("map-b.pdf", "Map again", map), Source("rules.pdf", "Event rules", rules)]);
        var result = await LivePdfSynchronization.SyncAsync(publisher, selection, default);
        var messages = result.Reports.ToDictionary(x => x.FileName, x => x.Message);
        Assert.Equal("Published", messages["map-a.pdf"]);
        Assert.Equal("Published", messages["rules.pdf"]);
        Assert.Equal("Same content as \"Course map\", which is published instead. Uncheck one of the two copies.", messages["map-b.pdf"]);
        Assert.Null(result.Error);
        Assert.Equal([("Course map", "map-a.pdf"), ("Event rules", "rules.pdf")],
            (await ListedAsync(http, server, session)).Select(x => (x.Title, x.FileName)).Order());

        // Removing the first copy offers the second one under its own name; the duplicate name is retracted, not retained.
        var onlySecond = new LivePdfSelection(race, [selection.Reports[1], selection.Reports[2]]);
        await LivePdfSynchronization.SyncAsync(publisher, onlySecond, default);
        Assert.Equal([("Event rules", "rules.pdf"), ("Map again", "map-b.pdf")],
            (await ListedAsync(http, server, session)).Select(x => (x.Title, x.FileName)).Order());
    }

    [Fact]
    public async Task DocumentCountAndSessionSizeLimitsRejectTheSelectionWithActionableMessagesAndPublishNothing()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var session = await PublishAsync(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var race = Guid.NewGuid();

        var many = Enumerable.Range(0, 21).Select(i => Source($"doc-{i}.pdf", $"Document {i}", LiveDocumentTests.Pdf(200 + i, 100 + i))).ToArray();
        var tooMany = await LivePdfSynchronization.SyncAsync(publisher, new(race, many), default);
        Assert.Contains("at most 20", tooMany.Error);
        Assert.All(tooMany.Reports, x => Assert.Contains("at most 20", x.Message));
        Assert.Empty(await ListedAsync(http, server, session));

        // Six PDFs of 9 MiB are each within the 10 MiB limit but together exceed the 50 MiB of one competition session.
        var large = Enumerable.Range(0, 6).Select(i => Source($"large-{i}.pdf", $"Large {i}", LiveDocumentTests.Pdf(9 * Mib, 200 + i))).ToArray();
        var tooLarge = await LivePdfSynchronization.SyncAsync(publisher, new(race, large), default);
        Assert.Contains("50 MiB", tooLarge.Error);
        Assert.Empty(await ListedAsync(http, server, session));

        // Over 10 MiB is refused for that PDF alone; a valid PDF in the same selection still publishes.
        var good = Source("good.pdf", "Good", LiveDocumentTests.Pdf(1000, 7));
        var oversize = Source("huge.pdf", "Huge", LiveDocumentTests.Pdf(10 * Mib + 1, 8));
        var mixed = await LivePdfSynchronization.SyncAsync(publisher, new(race, [oversize, good]), default);
        Assert.Equal("PDF size is invalid or exceeds 10 MiB.", mixed.Reports.Single(x => x.FileName == "huge.pdf").Message);
        Assert.Equal("Published", mixed.Reports.Single(x => x.FileName == "good.pdf").Message);
        Assert.Equal([LiveDocuments.Id(File.ReadAllBytes(good.Path!))], (await ListedAsync(http, server, session)).Select(x => x.Id));
    }

    [Fact]
    public async Task EmbeddedPdfFailuresNameThePdfToReplaceAndNeverPublishUnverifiedBytes()
    {
        await using var server = new ServerProcess(); await server.Start();
        using var http = new HttpClient();
        var session = await PublishAsync(http, server);
        using var publisher = new LiveDocumentPublisher(server.Endpoint, session);
        var pdf = LiveDocumentTests.Pdf(500, 11);
        var good = Source("good.pdf", "Good", pdf);
        var mismatch = good with { FileName = "mismatch.pdf", Title = "Mismatch", ReceiptHash = LiveDocuments.Id(LiveDocumentTests.Pdf(500, 12)) };
        var text = "synthetic text, not a pdf"u8.ToArray();
        var notPdf = Source("text.pdf", "Text", text);
        var missing = new LivePdfSource("missing.pdf", "Missing", Path.Combine(_root, "missing.pdf"), LiveDocuments.Id(pdf), null, Embedded: true);
        var unprepared = new LivePdfSource("unprepared.pdf", "Unprepared", null, null, null, Embedded: true);
        var result = await LivePdfSynchronization.SyncAsync(publisher, new(Guid.NewGuid(), [good, mismatch, notPdf, missing, unprepared]), default);
        string Message(string name) => result.Reports.Single(x => x.FileName == name).Message;
        Assert.Equal("Published", Message("good.pdf"));
        Assert.Equal("The prepared PDF differs from the embedded copy. Replace the custom PDF.", Message("mismatch.pdf"));
        Assert.Equal("The embedded file is not a PDF. Replace the custom PDF.", Message("text.pdf"));
        Assert.Equal("The prepared PDF is missing. Reopen PDF Factory to prepare it again.", Message("missing.pdf"));
        Assert.Equal("Could not prepare this PDF. Replace it or reopen the series.", Message("unprepared.pdf"));
        Assert.Equal([LiveDocuments.Id(pdf)], (await ListedAsync(http, server, session)).Select(x => x.Id));
    }
}
