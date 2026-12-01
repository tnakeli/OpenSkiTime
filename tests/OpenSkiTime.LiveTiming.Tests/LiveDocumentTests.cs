using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Server;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

// PDF document rules and the RAM-only per-session storage, below the HTTP boundary (see LiveDocumentServerTests for the wire).
public sealed class LiveDocumentTests
{
    internal static byte[] Pdf(int size, int seed)
    {
        // Synthetic minimal PDF: valid prefix and trailer around deterministic filler, generated in code.
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        "%PDF-1.4\n"u8.CopyTo(data);
        "\n%%EOF\n"u8.CopyTo(data.AsSpan(size - 7));
        return data;
    }
    internal static LiveDocumentInfo Info(byte[] pdf, string title = "Start list", string fileName = "start-list.pdf")
        => new(LiveDocuments.Id(pdf), title, fileName, pdf.Length);
    private static SessionStore Store(TimeProvider? time = null, params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["LiveTiming:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        foreach (var (key, value) in settings) { values[key] = value; }
        return new(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), time ?? TimeProvider.System);
    }
    private static LiveSession Published(SessionStore store, string publisher = "a")
    {
        var session = store.Create("http://localhost", publisher);
        store.Replace(session.SessionId, new(session.ExpiresAt, publisher), SyntheticRace.Create(3));
        return session;
    }
    private static LiveDocumentManifest Manifest(params byte[][] pdfs) => new([.. pdfs.Select(x => Info(x, fileName: $"doc-{LiveDocuments.Id(x)[..6]}.pdf"))]);
    private static void Upload(SessionStore store, LiveSession session, params byte[][] pdfs)
    {
        store.SetDocuments(session.SessionId, Manifest(pdfs));
        foreach (var pdf in pdfs) { store.AddDocument(session.SessionId, LiveDocuments.Id(pdf), pdf); }
    }

    [Fact]
    public void TheContentIdIsTheLowercaseSha256AndMetadataMustBeInSanitizedForm()
    {
        // Independent expected value: SHA-256 of the ASCII text "abc".
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", LiveDocuments.Id("abc"u8));
        Assert.True(LiveDocuments.IsId(new string('a', 64)));
        foreach (var bad in new[] { "", new string('a', 63), new string('A', 64), new string('g', 64), new string('a', 63) + "/" })
        { Assert.False(LiveDocuments.IsId(bad), bad); }
        Assert.True(LiveDocuments.IsTitle("Start list, run 1 – Åre"));
        foreach (var title in new[] { "", " padded", "trailing ", "line\nbreak", "tab\there", "<b>bold</b>", "quote\"d", "back\\slash", "evil‮fdp",
            "zero​width", "nbsp here", new string('x', 101), "lone\uD800surrogate", "privateuse" })
        { Assert.False(LiveDocuments.IsTitle(title), title); }
        Assert.True(LiveDocuments.IsFileName("Start list-1_final.PDF"));
        foreach (var name in new[] { "", ".pdf", "a.txt", "../a.pdf", "a/b.pdf", "a\\b.pdf", "a\"b.pdf", "a\r\nX: y.pdf", "a..b.pdf", "-a.pdf", " a.pdf", "a .pdf", "å.pdf", new string('a', 100) + ".pdf" })
        { Assert.False(LiveDocuments.IsFileName(name), name); }
        Assert.Equal("inline; filename=\"start-list.pdf\"", LiveDocuments.ContentDisposition("start-list.pdf"));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.ContentDisposition("a\"; x=\".pdf"));
        // A browser's PDF viewer needs these two to be absent from the policy.
        Assert.DoesNotContain("sandbox", LiveDocuments.ContentSecurityPolicy, StringComparison.Ordinal);
        Assert.DoesNotContain("object-src 'none'", LiveDocuments.ContentSecurityPolicy, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", LiveDocuments.ContentSecurityPolicy, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestLimitsAre20DocumentsAnd10MibEachAnd50MibPerSession()
    {
        var one = Info(Pdf(100, 1));
        LiveDocuments.Validate(new LiveDocumentManifest([one]));
        LiveDocuments.Validate(new LiveDocumentManifest([]));
        LiveDocuments.Validate(new LiveDocumentManifest([.. Enumerable.Range(0, 20).Select(i => Info(Pdf(100, i), fileName: $"d{i}.pdf"))]));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest([.. Enumerable.Range(0, 21).Select(i => Info(Pdf(100, i), fileName: $"d{i}.pdf"))])));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest([one, one]))); // Duplicate ID.
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest([one with { Bytes = 10 * 1024 * 1024 + 1 }])));
        LiveDocuments.Validate(new LiveDocumentManifest([one with { Bytes = 10 * 1024 * 1024 }]));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest([one with { Bytes = 0 }])));
        static string Id(int i) => Convert.ToHexStringLower(SHA256.HashData([(byte)i]));
        static LiveDocumentInfo Big(int i, int bytes) => new(Id(i), "Big", $"big{i}.pdf", bytes);
        const int Ten = 10 * 1024 * 1024;
        LiveDocuments.Validate(new LiveDocumentManifest([Big(1, Ten), Big(2, Ten), Big(3, Ten), Big(4, Ten), Big(5, Ten)])); // Exactly 50 MiB.
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest([Big(1, Ten), Big(2, Ten), Big(3, Ten), Big(4, Ten), Big(5, Ten), Big(6, 5)])));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate((LiveDocumentManifest?)null));
        Assert.Throws<LiveValidationException>(() => LiveDocuments.Validate(new LiveDocumentManifest(null!)));
    }

    [Fact]
    public void RejectedUploadsAndManifestsLeaveTheStoredStateUntouched()
    {
        var store = Store();
        var session = Published(store);
        var good = Pdf(2000, 1);
        Upload(store, session, good);
        var other = Pdf(2000, 2);
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good), Info(other, "Other", "other.pdf")]));
        // Wrong hash: the declared ID is not the SHA-256 of the bytes.
        Assert.Throws<LiveValidationException>(() => store.AddDocument(session.SessionId, LiveDocuments.Id(other), Pdf(2000, 3)));
        // Right hash and size, but not a PDF: the %PDF- prefix is missing.
        var notPdf = new byte[2000]; RandomNumberGenerator.Fill(notPdf);
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good), Info(notPdf, "Text", "text.pdf")]));
        Assert.Throws<LiveValidationException>(() => store.AddDocument(session.SessionId, LiveDocuments.Id(notPdf), notPdf));
        // Wrong size: bytes that differ in length from the declaration.
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good), Info(other, "Other", "other.pdf") with { Bytes = 1999 }]));
        Assert.Throws<LiveValidationException>(() => store.AddDocument(session.SessionId, LiveDocuments.Id(other), other));
        // Not listed at all.
        var unlisted = Pdf(500, 9);
        Assert.Throws<LiveConflictException>(() => store.AddDocument(session.SessionId, LiveDocuments.Id(unlisted), unlisted));
        Assert.Equal(["Start list"], store.Documents(session.SessionId).Select(x => x.Title));
        Assert.Null(store.Document(session.SessionId, LiveDocuments.Id(other)));
        Assert.Null(store.Document(session.SessionId, LiveDocuments.Id(notPdf)));
        // An invalid manifest is rejected completely: the active manifest and its bytes stay.
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good)]));
        var before = store.Documents(session.SessionId);
        foreach (var bad in new[] { Info(other, "Bad <title>"), Info(other, fileName: "../x.pdf"), Info(other) with { Id = "ABC" }, Info(other) with { Bytes = 11 * 1024 * 1024 } })
        { Assert.Throws<LiveValidationException>(() => store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good), bad]))); }
        Assert.Equal(before, store.Documents(session.SessionId));
        Assert.NotNull(store.Document(session.SessionId, LiveDocuments.Id(good)));
        // A kept document must be declared with its real size.
        Assert.Throws<LiveValidationException>(() => store.SetDocuments(session.SessionId, new LiveDocumentManifest([Info(good) with { Bytes = 1999 }])));
        Assert.Equal(before, store.Documents(session.SessionId));
    }

    [Fact]
    public void ADocumentIsStoredOnceAndOnlyListedDocumentsAreServed()
    {
        var store = Store();
        var session = Published(store);
        var a = Pdf(1000, 1); var b = Pdf(1000, 2);
        var reply = store.SetDocuments(session.SessionId, Manifest(a, b));
        Assert.Equal([LiveDocuments.Id(a), LiveDocuments.Id(b)], reply.Missing);
        Assert.Empty(store.Documents(session.SessionId)); // Listed but not received: nothing to download yet.
        Assert.Null(store.Document(session.SessionId, LiveDocuments.Id(a)));
        store.AddDocument(session.SessionId, LiveDocuments.Id(a), a);
        store.AddDocument(session.SessionId, LiveDocuments.Id(a), a); // Repeated upload changes nothing.
        Assert.Equal([LiveDocuments.Id(b)], store.SetDocuments(session.SessionId, Manifest(a, b)).Missing);
        Assert.Equal(a, store.Document(session.SessionId, LiveDocuments.Id(a))!.Value.Bytes);
        // Replacing the manifest removes every document it no longer lists at once.
        store.AddDocument(session.SessionId, LiveDocuments.Id(b), b);
        Assert.Equal(2, store.Documents(session.SessionId).Length);
        Assert.Empty(store.SetDocuments(session.SessionId, Manifest(b)).Missing);
        Assert.Null(store.Document(session.SessionId, LiveDocuments.Id(a)));
        Assert.Equal([LiveDocuments.Id(b)], store.Documents(session.SessionId).Select(x => x.Id));
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([]));
        Assert.Empty(store.Documents(session.SessionId));
        // The removed bytes are gone, not hidden: listing the document again asks for it again.
        Assert.Equal([LiveDocuments.Id(a)], store.SetDocuments(session.SessionId, Manifest(a)).Missing);
    }

    [Fact]
    public void TheServerWideLimitRefusesTheUploadAndNeverEvictsAnotherSessionsDocuments()
    {
        var store = Store(settings: ("LiveTiming:DocumentMaxMegabytes", "1"));
        Assert.Equal(1024 * 1024, store.DocumentCapability.MaxServerBytes);
        var victim = Published(store, "b"); var attacker = Published(store, "a");
        var kept = Pdf(600_000, 1); var refused = Pdf(600_000, 2); var fits = Pdf(400_000, 3);
        Upload(store, victim, kept);
        store.SetDocuments(attacker.SessionId, Manifest(refused, fits));
        Assert.Throws<LiveCapacityException>(() => store.AddDocument(attacker.SessionId, LiveDocuments.Id(refused), refused));
        Assert.Equal(kept, store.Document(victim.SessionId, LiveDocuments.Id(kept))!.Value.Bytes);
        Assert.Empty(store.Documents(attacker.SessionId));
        store.AddDocument(attacker.SessionId, LiveDocuments.Id(fits), fits); // 1,000,000 of 1,048,576 bytes.
        Assert.NotNull(store.Document(victim.SessionId, LiveDocuments.Id(kept)));
        // Freeing bytes anywhere frees room: the victim removes its document and the refused upload now fits.
        store.SetDocuments(victim.SessionId, new LiveDocumentManifest([]));
        store.AddDocument(attacker.SessionId, LiveDocuments.Id(refused), refused);
        Assert.Equal(2, store.Documents(attacker.SessionId).Length);
        // The defaults: 256 MiB server-wide, 20 documents, 10 MiB each, 50 MiB per session.
        var defaults = Store().DocumentCapability;
        Assert.Equal((20, 10 * 1024 * 1024, 50 * 1024 * 1024, 256L * 1024 * 1024), (defaults.MaxDocuments, defaults.MaxDocumentBytes, defaults.MaxSessionBytes, defaults.MaxServerBytes));
    }

    [Fact]
    public void SessionsNeverSeeListOrOverwriteEachOthersDocuments()
    {
        var store = Store();
        var first = Published(store, "a"); var second = Published(store, "b");
        var secret = Pdf(1500, 1);
        Upload(store, first, secret);
        var id = LiveDocuments.Id(secret);
        Assert.Null(store.Document(second.SessionId, id));
        Assert.Empty(store.Documents(second.SessionId));
        Assert.Null(store.DocumentSlot(second.SessionId, id));
        // Another session cannot upload into the first one's slot nor reach its bytes by declaring the same ID.
        Assert.Throws<LiveConflictException>(() => store.AddDocument(second.SessionId, id, secret));
        Assert.Equal(id, store.SetDocuments(second.SessionId, new LiveDocumentManifest([Info(secret, "Mine", "mine.pdf")])).Missing.Single());
        Assert.Null(store.Document(second.SessionId, id)); // Declared, not received: nothing is shared from the first session.
        store.AddDocument(second.SessionId, id, secret);
        // Removing it in the second session leaves the first one's copy; titles stay per session.
        store.SetDocuments(second.SessionId, new LiveDocumentManifest([]));
        Assert.Equal("Start list", store.Document(first.SessionId, id)!.Value.Info.Title);
        // Unknown sessions have no documents and cannot get a manifest.
        Assert.Null(store.Document(Guid.NewGuid(), id));
        Assert.Throws<LiveConflictException>(() => store.SetDocuments(Guid.NewGuid(), Manifest(secret)));
    }

    [Fact]
    public void DocumentsAreRamOnlyAndGoWithTheSessionOnDeleteAndExpiry()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var store = Store(time);
        var deleted = Published(store); var expiring = Published(store); var pdf = Pdf(1000, 4);
        Upload(store, deleted, pdf); Upload(store, expiring, pdf);
        store.Delete(deleted.SessionId, new LiveGrant(deleted.ExpiresAt, "a"));
        Assert.Null(store.Document(deleted.SessionId, LiveDocuments.Id(pdf)));
        Assert.Empty(store.Documents(deleted.SessionId));
        // The deleted session cannot take new documents with its old credential either.
        Assert.Throws<LiveConflictException>(() => store.SetDocuments(deleted.SessionId, Manifest(pdf)));
        // Session expiry (the token lifetime) removes them.
        Assert.NotNull(store.Document(expiring.SessionId, LiveDocuments.Id(pdf)));
        time.Advance(TimeSpan.FromDays(15));
        Assert.Null(store.Document(expiring.SessionId, LiveDocuments.Id(pdf)));
        Assert.Empty(store.Documents(expiring.SessionId));
    }

    [Fact]
    public void AfterARestartTheServerReportsEveryDocumentMissingOnceTheStateIsRestored()
    {
        var before = Store();
        var session = Published(before); var pdf = Pdf(3000, 5);
        Upload(before, session, pdf);
        var after = Store(); // A new process: no state, no documents.
        var grant = new LiveGrant(session.ExpiresAt, "a");
        Assert.Empty(after.Documents(session.SessionId));
        Assert.Throws<LiveConflictException>(() => after.SetDocuments(session.SessionId, Manifest(pdf))); // State first, like results.
        after.Replace(session.SessionId, grant, SyntheticRace.Create(3));
        Assert.Equal([LiveDocuments.Id(pdf)], after.SetDocuments(session.SessionId, Manifest(pdf)).Missing);
        after.AddDocument(session.SessionId, LiveDocuments.Id(pdf), pdf);
        Assert.Equal(pdf, after.Document(session.SessionId, LiveDocuments.Id(pdf))!.Value.Bytes);
        // Publishing a new full state later does not drop the documents.
        after.Replace(session.SessionId, grant, SyntheticRace.Create(4));
        Assert.Single(after.Documents(session.SessionId));
    }

    [Fact]
    public void UploadsInFlightCountAgainstTheServerWideLimitBeforeAnyByteIsReadAndAreReleasedOnEveryExit()
    {
        var store = Store(settings: ("LiveTiming:DocumentMaxMegabytes", "1"));
        var first = Published(store, "a"); var second = Published(store, "b");
        var a = Pdf(600_000, 1); var b = Pdf(600_000, 2); var c = Pdf(400_000, 3);
        store.SetDocuments(first.SessionId, Manifest(a, c)); store.SetDocuments(second.SessionId, Manifest(b));
        var reserved = store.ReserveUpload(first.SessionId, LiveDocuments.Id(a));
        // A second upload that would overshoot the limit together with the one in flight is refused at once, nothing is evicted.
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(second.SessionId, LiveDocuments.Id(b)));
        // The same document twice at once is a conflict; a document that fits next to the first is accepted.
        Assert.Throws<LiveConflictException>(() => store.ReserveUpload(first.SessionId, LiveDocuments.Id(a)));
        using (var fits = store.ReserveUpload(first.SessionId, LiveDocuments.Id(c))) { Assert.NotNull(fits); }
        // The reservation moves into stored bytes on success; releasing it afterwards changes nothing.
        store.AddDocument(first.SessionId, LiveDocuments.Id(a), a);
        reserved.Dispose();
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(second.SessionId, LiveDocuments.Id(b)));
        using (var stored = store.ReserveUpload(first.SessionId, LiveDocuments.Id(a))) { Assert.True(stored.AlreadyStored); } // Stored: nothing to upload.
        // A failed upload releases its share: after the stored document is removed the other session fits.
        store.SetDocuments(first.SessionId, new LiveDocumentManifest([]));
        using var again = store.ReserveUpload(second.SessionId, LiveDocuments.Id(b));
        Assert.NotNull(again);
    }

    [Fact]
    public void RetriesOfStoredDocumentsTakeUploadSlotsAreConflictsWhenDuplicatedAndLeaveSlotsFree()
    {
        // 10 connections allow 5 uploads at once, retries of stored documents included.
        var store = Store(settings: ("LiveTiming:MaxConnections", "10"));
        var session = Published(store);
        var pdfs = Enumerable.Range(1, 6).Select(i => Pdf(1000 + i, i)).ToArray();
        store.SetDocuments(session.SessionId, Manifest(pdfs));
        foreach (var pdf in pdfs) { store.AddDocument(session.SessionId, LiveDocuments.Id(pdf), pdf); }
        var held = pdfs.Take(5).Select(x => store.ReserveUpload(session.SessionId, LiveDocuments.Id(x))).ToArray();
        Assert.All(held, x => Assert.True(x.AlreadyStored));
        Assert.Throws<LiveConflictException>(() => store.ReserveUpload(session.SessionId, LiveDocuments.Id(pdfs[0]))); // Duplicate retry.
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(session.SessionId, LiveDocuments.Id(pdfs[5]))); // No slot left.
        held[0].Dispose();
        using var freed = store.ReserveUpload(session.SessionId, LiveDocuments.Id(pdfs[5]));
        Assert.True(freed.AlreadyStored);
        foreach (var x in held) { x.Dispose(); }
    }

    [Fact]
    public void AValidatedRetryIsOnlyAcknowledgedWhileTheDocumentIsStillStored()
    {
        var store = Store();
        var session = Published(store);
        var pdf = Pdf(2000, 1); var info = Info(pdf, fileName: "a.pdf");
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([info]));
        store.AddDocument(session.SessionId, info.Id, pdf);
        Assert.True(store.IsStored(session.SessionId, info));
        // Removed and declared again while a retry streams: the copy is gone, so the retry must not be acknowledged.
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([]));
        store.SetDocuments(session.SessionId, new LiveDocumentManifest([info]));
        Assert.False(store.IsStored(session.SessionId, info));
        Assert.Equal([info.Id], store.SetDocuments(session.SessionId, new LiveDocumentManifest([info])).Missing);
    }

    [Fact]
    public void AReservationKeepsItsExactSizeWhenTheManifestChangesAroundTheUpload()
    {
        var store = Store(settings: ("LiveTiming:DocumentMaxMegabytes", "1"));
        var first = Published(store, "a"); var second = Published(store, "b");
        var big = Pdf(900_000, 1); var other = Pdf(600_000, 2);
        store.SetDocuments(first.SessionId, Manifest(big)); store.SetDocuments(second.SessionId, Manifest(other));
        using var reservation = store.ReserveUpload(first.SessionId, LiveDocuments.Id(big));
        Assert.Equal(900_000, reservation.Declared.Bytes);
        // The publisher declares the same ID with a tiny size while the body streams in: the reserved 900,000 bytes stay counted.
        store.SetDocuments(first.SessionId, new LiveDocumentManifest([new(LiveDocuments.Id(big), "Start list", "start-list.pdf", 5)]));
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(second.SessionId, LiveDocuments.Id(other)));
        Assert.Throws<LiveValidationException>(() => store.AddDocument(first.SessionId, LiveDocuments.Id(big), big));
        Assert.Null(store.Document(first.SessionId, LiveDocuments.Id(big)));
        // Declared again with the real size, the commit is accepted and the limit still holds for everyone else.
        store.SetDocuments(first.SessionId, Manifest(big));
        store.AddDocument(first.SessionId, LiveDocuments.Id(big), big);
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(second.SessionId, LiveDocuments.Id(other)));
        Assert.Equal(big, store.Document(first.SessionId, LiveDocuments.Id(big))!.Value.Bytes);
    }

    [Fact]
    public void ARemovedDocumentStaysChargedToTheServerLimitUntilItsDownloadEnds()
    {
        var store = Store(settings: ("LiveTiming:DocumentMaxMegabytes", "1"));
        var session = Published(store);
        var a = Pdf(600_000, 1); var b = Pdf(600_000, 2);
        store.SetDocuments(session.SessionId, Manifest(a)); store.AddDocument(session.SessionId, LiveDocuments.Id(a), a);
        var download = store.LeaseDocument(session.SessionId, LiveDocuments.Id(a))!.Value;
        store.SetDocuments(session.SessionId, Manifest(b));
        Assert.Null(store.Document(session.SessionId, LiveDocuments.Id(a)));
        // The response still holds the buffer: the replacement does not fit next to it.
        Assert.Throws<LiveCapacityException>(() => store.ReserveUpload(session.SessionId, LiveDocuments.Id(b)));
        download.Lease.Dispose(); download.Lease.Dispose(); // Releasing twice is harmless.
        using var fits = store.ReserveUpload(session.SessionId, LiveDocuments.Id(b));
        Assert.False(fits.AlreadyStored);
    }

    [Fact]
    public void DownloadSlotsAreSharedBySessionsAndReleasedWithTheLease()
    {
        var store = Store(settings: ("LiveTiming:MaxConnections", "10"));
        var first = Published(store, "a");
        var second = Published(store, "b");
        var pdf = Pdf(1000, 1);
        var id = LiveDocuments.Id(pdf);
        foreach (var session in new[] { first, second })
        {
            store.SetDocuments(session.SessionId, Manifest(pdf));
            store.AddDocument(session.SessionId, id, pdf);
        }

        using var one = store.LeaseDocument(first.SessionId, id)!.Value.Lease;
        using var two = store.LeaseDocument(first.SessionId, id)!.Value.Lease;
        Assert.Throws<LiveCapacityException>(() => store.LeaseDocument(second.SessionId, id));
        one.Dispose();
        one.Dispose();

        using var recovered = store.LeaseDocument(second.SessionId, id)!.Value.Lease;
        Assert.Throws<LiveCapacityException>(() => store.LeaseDocument(first.SessionId, id));
    }

    private sealed class LimitFeature : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get => _limit; set { _limit = value; Changes++; } }
        public int Changes { get; private set; }
        private long? _limit = 2 * 1024 * 1024;
    }
    private static (Microsoft.AspNetCore.Http.DefaultHttpContext Context, LimitFeature Limit) UploadRequest(string? token, byte[] body)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext(); var limit = new LimitFeature();
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(limit);
        context.Request.ContentType = "application/pdf"; context.Request.ContentLength = body.Length; context.Request.Body = new MemoryStream(body);
        if (token is not null) { context.Request.Headers.Authorization = "Bearer " + token; }
        return (context, limit);
    }

    [Fact]
    public async Task TheBodyLimitIsNotTouchedBeforeAuthorizationAndIsRaisedOnlyToTheDeclaredSize()
    {
        var store = Store(); var session = Published(store); var stranger = Published(store, "b");
        var pdf = Pdf(3 * 1024 * 1024, 1);
        store.SetDocuments(session.SessionId, Manifest(pdf));
        foreach (var token in new[] { null, "not-a-token", stranger.PublisherToken })
        {
            var (context, limit) = UploadRequest(token, pdf);
            var result = await LiveDocumentEndpoints.Upload(session.SessionId, LiveDocuments.Id(pdf), context, store, TimeSpan.FromSeconds(30));
            Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.UnauthorizedHttpResult>(result);
            Assert.Equal(0, limit.Changes); Assert.Equal(2 * 1024 * 1024, limit.MaxRequestBodySize);
        }
        var (authorized, raised) = UploadRequest(session.PublisherToken, pdf);
        await LiveDocumentEndpoints.Upload(session.SessionId, LiveDocuments.Id(pdf), authorized, store, TimeSpan.FromSeconds(30));
        Assert.Equal(pdf.Length, raised.MaxRequestBodySize);
        Assert.Equal(pdf, store.Document(session.SessionId, LiveDocuments.Id(pdf))!.Value.Bytes);
    }

    [Fact]
    public async Task ARepeatedUploadOfAStoredDocumentIsValidatedLikeTheFirstOne()
    {
        var store = Store(); var session = Published(store);
        var pdf = Pdf(5000, 1); var id = LiveDocuments.Id(pdf);
        store.SetDocuments(session.SessionId, Manifest(pdf));
        async Task<int> Put(byte[] body)
        {
            var (context, _) = UploadRequest(session.PublisherToken, body);
            IResult result;
            try { result = await LiveDocumentEndpoints.Upload(session.SessionId, id, context, store, TimeSpan.FromSeconds(30)); }
            catch (LiveValidationException) { return 400; } // The server maps this to 400.
            return ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode ?? 200;
        }
        var wrongHash = Pdf(5000, 2); var notPdf = new byte[5000]; new Random(4).NextBytes(notPdf);
        // Before and after the document is stored, the same bodies get the same refusals and a valid retry is accepted.
        for (var round = 0; round < 2; round++)
        {
            Assert.Equal(400, await Put(wrongHash)); Assert.Equal(400, await Put(notPdf)); Assert.Equal(400, await Put(pdf[..4999]));
            Assert.Equal(413, await Put([.. pdf, 0]));
            Assert.Equal(200, await Put(pdf));
        }
        Assert.Equal(pdf, store.Document(session.SessionId, id)!.Value.Bytes);
    }
}
