using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Radio;
using OpenSkiTime.LiveTiming.Radio.Providers;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

// Viewer synchronization against the real server process: revision order per connection under concurrent publishes and
// subscriptions, deltas and full states, beacons, resync, session statuses across deletion and restart, and older pages.
[Collection("Live timing processes")]
public sealed class LiveSyncE2ETests
{
    private static readonly Dictionary<string, string> s_fastBeacon = new() { ["LiveTiming__SyncBeaconSeconds"] = "1" };

    [Fact]
    public async Task PreDrawIsVersionedAndReplayedWritesCannotUndoWithdrawalOrTransition()
    {
        await using var server = new ServerProcess(environment: s_fastBeacon);
        await server.Start();
        using var http = new HttpClient { BaseAddress = new(server.Endpoint), Timeout = TimeSpan.FromSeconds(10) };
        var session = await Create(server, http);
        var path = $"api/sessions/{session.SessionId}";
        using var health = await http.GetAsync("health");
        var instance = Assert.Single(health.Headers.GetValues(LivePreDraw.InstanceHeader));
        Assert.Equal("1, 2", Assert.Single(health.Headers.GetValues("X-OpenSkiTime-Live-Api")));
        var drawn = SyntheticRace.Create(20);
        var entry = new LivePreDrawEntry("one", "TESTER", "Demo", "", "", "");
        var published = new LivePreDraw(1, drawn.Competition, [entry, entry with { Id = "two" }], drawn.UpdatedAt, EntriesPublished: true);
        var hidden = new LivePreDraw(2, drawn.Competition, [], drawn.UpdatedAt);

        using var initial = await SendPreDraw(published, instance, 1);
        initial.EnsureSuccessStatusCode();
        var first = (await initial.Content.ReadFromJsonAsync<LiveSyncStateV2>(LiveJson.Options))!;
        Assert.Equal(LiveSessionStatusV2.PreDraw, first.Status);
        Assert.Equal(1, first.Revision);
        Assert.Equal(2, first.PreDraw!.Entries.Length);
        Assert.Empty((await http.GetFromJsonAsync<LiveSessionSummary[]>("api/sessions", LiveJson.Options))!);
        Assert.Equal(LiveSessionStatusV2.PreDraw,
            Assert.Single((await http.GetFromJsonAsync<LiveSessionSummaryV2[]>("api/sessions?api=2", LiveJson.Options))!).Status);
        using var v1State = await http.GetAsync(path + "/state");
        Assert.Equal(HttpStatusCode.NotFound, v1State.StatusCode);

        await using var v1 = await HubViewer.ConnectAsync(server.Endpoint);
        await using var v2 = await HubViewer.ConnectAsync(server.Endpoint);
        await using var legacy = await HubViewer.ConnectAsync(server.Endpoint);
        await v1.WatchAsync(session.SessionId, sync: true);
        await v2.WatchV2Async(session.SessionId);
        await legacy.WatchAsync(session.SessionId, sync: false);
        var awaiting = await v1.WaitAsync(m => m.Target == "Sync");
        Assert.Equal("Awaiting", awaiting.Argument.GetProperty("status").GetString());
        var preDraw = await v2.WaitAsync(m => m.Target == "Sync");
        Assert.Equal("PreDraw", preDraw.Argument.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, (await legacy.WaitAsync(m => m.Target == "State")).Argument.ValueKind);

        using var duplicate = await SendPreDraw(published with { Entries = [entry, entry] }, instance, 2);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        using var withdrawal = await SendPreDraw(hidden, instance, 2);
        withdrawal.EnsureSuccessStatusCode();
        using var equalSequence = await SendPreDraw(published, instance, 2);
        Assert.Equal(HttpStatusCode.Conflict, equalSequence.StatusCode);
        Assert.Equal(LivePreDraw.StaleWrite, await equalSequence.Content.ReadAsStringAsync());
        using var delayed = await SendPreDraw(published, instance, 1);
        Assert.Equal(HttpStatusCode.Conflict, delayed.StatusCode);
        Assert.Equal(LivePreDraw.StaleWrite, await delayed.Content.ReadAsStringAsync());
        var next = (await v2.WaitAsync(m => m.Target == "Sync" && m.Argument.GetProperty("revision").GetInt64() == 2))
            .Argument.Deserialize<LiveSyncStateV2>(LiveJson.Options)!;
        Assert.Equal(first.Generation, next.Generation);
        Assert.False(next.PreDraw!.EntriesPublished);
        Assert.Empty(next.PreDraw.Entries);
        Assert.Equal("Awaiting", (await v1.WaitAsync(m => m.Target == "Beacon")).Argument.GetProperty("status").GetString());
        Assert.Single(v1.Messages, m => m.Target == "Sync");
        Assert.Single(legacy.Messages, m => m.Target == "State");

        var radio = (await v2.WaitAsync(m => m.Target == "Radio")).Argument;
        Assert.False(radio.GetProperty("available").GetBoolean());
        Assert.Empty(radio.GetProperty("clips").EnumerateArray());
        using var preDrawHeartbeat = await http.PutAsJsonAsync(path + "/radio/status", new RadioStatusUpdate(true, false), LiveJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, preDrawHeartbeat.StatusCode);
        var audio = OpenSkiTime.LiveTiming.Radio.Providers.SimulationTts.Tone(400, 440);
        var clip = new RadioClipUpload(Guid.NewGuid(), Guid.NewGuid(), 0, 1, "Testhost", 3, true,
            120, [], [], "audio/wav", 400, Convert.ToBase64String(audio));
        using var preDrawClip = await http.PostAsJsonAsync(path + "/radio/clips", clip, LiveJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, preDrawClip.StatusCode);

        using var sink = new RadioServerSink(new(PublisherKind.Local, server.Endpoint, session.SessionId, session.PublisherToken));
        var retryClip = new RadioClip(clip.ClipId, clip.BatchId, 0, 1, "Testhost", 3, true,
            DateTimeOffset.UtcNow.AddMinutes(2), [], [], new(audio, "audio/wav", 400), "Synthetic line");
        var heartbeatConflict = await Assert.ThrowsAsync<RadioProviderException>(() =>
            sink.HeartbeatAsync(new(true, false), CancellationToken.None));
        Assert.Contains("HTTP 409", heartbeatConflict.Message);
        var clipConflict = await Assert.ThrowsAsync<RadioProviderException>(() => sink.UploadAsync(retryClip, CancellationToken.None));
        Assert.Contains("HTTP 409", clipConflict.Message);
        Assert.Null(sink.Failure);

        var pdf = "%PDF-1.4\n%%EOF"u8.ToArray();
        var docId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf));
        var doc = new LiveDocumentInfo(docId, "Synthetic notice", "notice.pdf", pdf.Length);
        using var manifest = await http.PutAsJsonAsync(path + "/documents", new LiveDocumentManifest([doc]), LiveJson.Options);
        manifest.EnsureSuccessStatusCode();
        using var pdfBody = new ByteArrayContent(pdf);
        pdfBody.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var upload = await http.PutAsync(path + $"/documents/{docId}", pdfBody);
        upload.EnsureSuccessStatusCode();
        Assert.Equal(pdf, await http.GetByteArrayAsync(path + $"/documents/{docId}"));
        using var pause = await http.PostAsync(path + "/pause", null);
        pause.EnsureSuccessStatusCode();
        var paused = (await v2.WaitAsync(m => m.Target == "Sync" && m.Argument.GetProperty("revision").GetInt64() == 3))
            .Argument.Deserialize<LiveSyncStateV2>(LiveJson.Options)!;
        Assert.True(paused.PreDraw!.Paused);
        Assert.Equal(first.Generation, paused.Generation);

        var run2 = drawn with { CurrentRun = 2, Runs = [drawn.Runs[0] with { Number = 2 }] };
        using var invalid = await WriteState(run2 with { Runs = [run2.Runs[0] with { StartOrder = [], Results = [] }] });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var accepted = await WriteState(run2);
        accepted.EnsureSuccessStatusCode();
        using var repeated = await WriteState(run2);
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal(LivePreDraw.TransitionNotApplicable, await repeated.Content.ReadAsStringAsync());
        using var afterLive = await SendPreDraw(hidden, instance, 3);
        Assert.Equal(HttpStatusCode.Conflict, afterLive.StatusCode);
        Assert.Equal(LivePreDraw.AlreadyPublished, await afterLive.Content.ReadAsStringAsync());

        foreach (var viewer in new[] { v1, v2 })
        {
            var live = (await viewer.WaitAsync(m => m.Target == "Sync" && m.Argument.GetProperty("status").GetString() == "Live"))
                .Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
            Assert.Equal(1, live.Revision);
            Assert.NotEqual(first.Generation, live.Generation);
            Assert.Equal(2, live.State!.CurrentRun);
            Assert.DoesNotContain(viewer.Messages, m => m.Target == "Delta");
        }
        await legacy.WaitAsync(m => m.Target == "State" && m.Argument.ValueKind == JsonValueKind.Object);
        await sink.HeartbeatAsync(new(true, false), CancellationToken.None);
        await v2.WaitAsync(m => m.Target == "Radio" && m.Argument.GetProperty("available").GetBoolean());
        var mark = v2.Messages.Count;
        await sink.HeartbeatAsync(new(false, false), CancellationToken.None);
        await v2.WaitAsync(m => m.Index >= mark && m.Target == "Radio" && !m.Argument.GetProperty("available").GetBoolean());
        mark = v2.Messages.Count;
        await sink.HeartbeatAsync(new(true, false), CancellationToken.None);
        await v2.WaitAsync(m => m.Index >= mark && m.Target == "Radio" && m.Argument.GetProperty("available").GetBoolean());
        mark = v2.Messages.Count;
        await sink.HeartbeatAsync(new(true, true), CancellationToken.None);
        await v2.WaitAsync(m => m.Index >= mark && m.Target == "Radio" && !m.Argument.GetProperty("available").GetBoolean());
        await sink.HeartbeatAsync(new(true, false), CancellationToken.None);
        await sink.UploadAsync(retryClip, CancellationToken.None);
        await v2.WaitAsync(m => m.Target == "Radio" && m.Argument.GetProperty("available").GetBoolean()
            && m.Argument.GetProperty("clips").GetArrayLength() == 1);

        await server.Kill();
        await server.Start();
        using var replayed = await SendPreDraw(published, instance, 3);
        Assert.Equal(HttpStatusCode.Conflict, replayed.StatusCode);
        Assert.Equal(LivePreDraw.InstanceChanged, await replayed.Content.ReadAsStringAsync());
        using var afterRestart = await WriteState(run2);
        Assert.Equal(HttpStatusCode.Conflict, afterRestart.StatusCode);
        using var awaitingAfterRestart = await http.GetAsync(path + "/state?api=2");
        Assert.Equal(HttpStatusCode.NotFound, awaitingAfterRestart.StatusCode);
        using var restore = await http.PutAsJsonAsync(path + "/state", run2, LiveJson.Options);
        restore.EnsureSuccessStatusCode();

        async Task<HttpResponseMessage> SendPreDraw(LivePreDraw value, string serverInstance, int sequence)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path + "/pre-draw")
            { Content = JsonContent.Create(value, options: LiveJson.Options) };
            request.Headers.Add(LivePreDraw.InstanceHeader, serverInstance);
            request.Headers.Add(LivePreDraw.SequenceHeader, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return await http.SendAsync(request);
        }

        async Task<HttpResponseMessage> WriteState(LiveSnapshot value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path + "/state")
            { Content = JsonContent.Create(value, options: LiveJson.Options) };
            request.Headers.Add(LivePreDraw.TransitionHeader, first.Generation);
            return await http.SendAsync(request);
        }
    }

    [Fact]
    public async Task AnnouncementValidationAndFullSyncWorkThroughServerWithoutLoggingText()
    {
        await using var server = new ServerProcess(environment: new Dictionary<string, string>
            { ["Logging__LogLevel__Default"] = "Information" });
        await server.Start();
        using var http = new HttpClient { BaseAddress = new(server.Endpoint), Timeout = TimeSpan.FromSeconds(10) };
        var session = await Create(server, http);
        var path = $"api/sessions/{session.SessionId}/state";
        var state = SyntheticRace.Create(20);
        using var initial = await http.PutAsJsonAsync(path, state, LiveJson.Options);
        initial.EnsureSuccessStatusCode();
        Assert.Equal("1", Assert.Single(initial.Headers.GetValues(LiveProtocol.AnnouncementsHeader)));
        await using var viewer = await HubViewer.ConnectAsync(server.Endpoint);
        await viewer.WatchAsync(session.SessionId, sync: true);
        await viewer.WaitAsync(m => m.Target == "Sync");

        const string marker = "<b>Jury announcement log sentinel</b>";
        var post = new LiveAnnouncement(1, marker, state.UpdatedAt);
        foreach (var invalid in new LiveAnnouncement[][]
        {
            [null!], [post with { Id = 0 }], [post with { PostedAt = default }],
            [post with { Text = marker + "\n" }], [post with { Text = "  " }],
            [post with { Text = new string('a', 251) }], [post, post],
            [post, post with { Id = 2 }],
            Enumerable.Range(1, 11).Reverse().Select(id => post with { Id = id }).ToArray()
        })
        {
            using var rejected = await http.PutAsJsonAsync(path, state with { Announcements = invalid }, LiveJson.Options);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.DoesNotContain(marker, await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Null((await Read(http, session)).Announcements);
        var changed = SyntheticRace.Update(state, 1, LiveStatus.OnCourse) with { Announcements = [post] };
        using var posted = await http.PutAsJsonAsync(path, changed, LiveJson.Options);
        posted.EnsureSuccessStatusCode();
        var sync = (await viewer.WaitAsync(m => m.Target == "Sync" && m.Argument.GetProperty("revision").GetInt64() == 2))
            .Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
        Assert.Equal(post, Assert.Single(sync.State!.Announcements!));
        Assert.Equal(LiveStatus.OnCourse, sync.State.Runs[0].Results.Single(r => r.Bib == 1).Status);
        using var cleared = await http.PutAsJsonAsync(path, changed with { Version = changed.Version + 1, Announcements = null }, LiveJson.Options);
        cleared.EnsureSuccessStatusCode();
        var clear = (await viewer.WaitAsync(m => m.Target == "Sync" && m.Argument.GetProperty("revision").GetInt64() == 3))
            .Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
        Assert.Null(clear.State!.Announcements);
        Assert.DoesNotContain(viewer.Messages, m => m.Target == "Delta");
        await server.Kill();
        Assert.NotEmpty(server.Log);
        Assert.DoesNotContain(server.Log, line => line.Contains("Jury announcement log sentinel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryViewerConvergesInRevisionOrderUnderConcurrentPublishesAndSubscriptions()
    {
        await using var server = new ServerProcess(environment: s_fastBeacon); await server.Start();
        using var http = new HttpClient { BaseAddress = new(server.Endpoint), Timeout = TimeSpan.FromSeconds(10) };
        var session = await Create(server, http);
        var states = SyntheticRace.Simulate(SyntheticRace.Create(40)).ToArray();
        (await http.PutAsJsonAsync($"api/sessions/{session.SessionId}/state", SyntheticRace.Create(40), LiveJson.Options)).EnsureSuccessStatusCode();
        var viewers = new List<HubViewer>();
        try
        {
            for (var i = 0; i < 3; i++) { viewers.Add(await HubViewer.ConnectAsync(server.Endpoint)); await viewers[^1].WatchAsync(session.SessionId, sync: true); }
            var legacy = await HubViewer.ConnectAsync(server.Endpoint); viewers.Add(legacy); await legacy.WatchAsync(session.SessionId, sync: false);
            // Six publishers replace the state at once while more viewers subscribe: a broadcast must never overtake an
            // earlier one, and no subscription reply may come after a newer broadcast.
            var joining = Task.Run(async () =>
            {
                var joined = new List<HubViewer>();
                for (var i = 0; i < 8; i++) { await Task.Delay(Random.Shared.Next(5, 40)); var v = await HubViewer.ConnectAsync(server.Endpoint); joined.Add(v); await v.WatchAsync(session.SessionId, sync: true); }
                return joined;
            });
            await Task.WhenAll(Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
            {
                for (var i = worker; i < states.Length; i += 6)
                { using var response = await http.PutAsJsonAsync($"api/sessions/{session.SessionId}/state", states[i], LiveJson.Options); response.EnsureSuccessStatusCode(); }
            })));
            viewers.AddRange(await joining);
            // Then the normal flow: contiguous events, a full replacement that re-ranks every finisher, and a pause.
            var state = await Read(http, session);
            foreach (var bib in new[] { 3, 5 })
            {
                var next = SyntheticRace.Update(state, bib, LiveStatus.DSQ) with { Version = state.Version + 1 };
                using var response = await http.PostAsJsonAsync($"api/sessions/{session.SessionId}/events",
                    new LiveEvent(next.Version, 1, LiveEventKind.DSQ, next.Runs[0].Results.Single(x => x.Bib == bib), next.UpdatedAt), LiveJson.Options);
                response.EnsureSuccessStatusCode();
                state = await Read(http, session);
            }
            var leader = SyntheticRace.Update(SyntheticRace.Update(state, 34, LiveStatus.OnCourse), 34, LiveStatus.Finished, 4000);
            (await http.PutAsJsonAsync($"api/sessions/{session.SessionId}/state", leader, LiveJson.Options)).EnsureSuccessStatusCode();
            (await http.PostAsync($"api/sessions/{session.SessionId}/pause", null)).EnsureSuccessStatusCode();
            var done = DateTime.UtcNow;
            var authoritative = JsonSerializer.Serialize(await Read(http, session), LiveJson.Options);
            // Every synchronizing viewer gets beacons after the last change; the legacy page gets the paused state.
            // The second beacon received after the last change was certainly sent after it.
            foreach (var viewer in viewers.Where(x => x != legacy))
            { await viewer.WaitAsync(x => x.Target == "Beacon" && x.At > done && viewer.Messages.Count(m => m.Target == "Beacon" && m.At > done) >= 2); }
            await legacy.WaitAsync(x => x.Target == "State" && x.Argument.GetProperty("paused").GetBoolean());
            var deltas = 0;
            foreach (var viewer in viewers.Where(x => x != legacy))
            {
                var (final, received) = Converge(viewer.Messages);
                Assert.Equal(authoritative, JsonSerializer.Serialize(final, LiveJson.Options));
                deltas += received;
            }
            Assert.True(deltas > 0, "no delta was sent");
            // An older page gets full states only, the last one equal to the published state.
            Assert.All(legacy.Messages, x => Assert.True(x.Target is not ("Sync" or "Delta" or "Beacon"), x.Target));
            var last = legacy.Messages.Last(x => x.Target == "State").Argument.Deserialize<LiveSnapshot>(LiveJson.Options)!;
            Assert.Equal(authoritative, JsonSerializer.Serialize(last, LiveJson.Options));
        }
        finally { foreach (var viewer in viewers) { await viewer.DisposeAsync(); } }
    }

    [Fact]
    public async Task SubscriptionsTellLiveAwaitingAndDeletedAcrossDeletionRestartAndRestore()
    {
        await using var server = new ServerProcess(environment: s_fastBeacon); await server.Start();
        using var http = new HttpClient { BaseAddress = new(server.Endpoint), Timeout = TimeSpan.FromSeconds(10) };
        var published = await Create(server, http); var unpublished = await Create(server, http);
        var state = SyntheticRace.Create(6);
        Authorize(http, published);
        (await http.PutAsJsonAsync($"api/sessions/{published.SessionId}/state", state, LiveJson.Options)).EnsureSuccessStatusCode();
        await using (var unknown = await HubViewer.ConnectAsync(server.Endpoint))
        {
            // An unknown session and a created but unpublished one are awaiting, also in their beacons.
            await unknown.WatchAsync(Guid.NewGuid(), sync: true);
            Assert.Equal("Awaiting", (await unknown.WaitAsync(x => x.Target == "Sync")).Argument.GetProperty("status").GetString());
            var beacon = (await unknown.WaitAsync(x => x.Target == "Beacon")).Argument;
            Assert.Equal(("Awaiting", JsonValueKind.Null, 0), (beacon.GetProperty("status").GetString(), beacon.GetProperty("generation").ValueKind, beacon.GetProperty("revision").GetInt32()));
            await Task.Delay(2100); // Subscription changes are paced like Resync (see below).
            var mark = unknown.Messages.Count;
            await unknown.WatchAsync(unpublished.SessionId, sync: true);
            Assert.Equal("Awaiting", (await unknown.WaitAsync(x => x.Index >= mark && x.Target == "Sync")).Argument.GetProperty("status").GetString());
            // A viewer that declares a sync version the server does not know is refused, so it can subscribe as an older page.
            await unknown.SendAsync("WatchSync", published.SessionId.ToString(), 99);
            Assert.Contains("Unsupported sync version", (await unknown.WaitAsync(x => x.Target == "Completion")).Argument.GetString(), StringComparison.Ordinal);
        }
        var first = await HubViewer.ConnectAsync(server.Endpoint);
        var legacy = await HubViewer.ConnectAsync(server.Endpoint);
        try
        {
            await first.WatchAsync(published.SessionId, sync: true); await legacy.WatchAsync(published.SessionId, sync: false);
            var live = (await first.WaitAsync(x => x.Target == "Sync")).Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
            Assert.Equal((LiveSessionStatus.Live, 1L), (live.Status, live.Revision));
            Assert.Equal(JsonSerializer.Serialize(state, LiveJson.Options), JsonSerializer.Serialize(live.State, LiveJson.Options));
            Assert.NotNull(await legacy.WaitAsync(x => x.Target == "State" && x.Argument.ValueKind == JsonValueKind.Object));
            // A subscription replies with the complete state too, so subscriptions are paced like Resync: within two seconds a
            // new subscription to the watched session is ignored and a switch to another session is refused.
            var subscribed = first.Messages.Count;
            await first.WatchAsync(published.SessionId, sync: true);
            await first.WatchAsync(unpublished.SessionId, sync: true);
            Assert.Contains("Too many subscription changes", (await first.WaitAsync(x => x.Index >= subscribed && x.Target == "Completion")).Argument.GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(first.Messages, x => x.Index >= subscribed && x.Target == "Sync");
            // A resync replies with the complete state; a second request within two seconds is ignored.
            var mark = first.Messages.Count;
            await first.SendAsync("Resync"); await first.SendAsync("Resync");
            var reply = (await first.WaitAsync(x => x.Index >= mark && x.Target == "Sync")).Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
            Assert.Equal((live.Generation, 1L), (reply.Generation, reply.Revision));
            await Task.Delay(1500);
            Assert.Single(first.Messages, x => x.Index >= mark && x.Target == "Sync");
            await Task.Delay(1000);
            await first.SendAsync("Resync");
            await first.WaitAsync(x => x.Target == "Sync" && first.Messages.Count(m => m.Index >= mark && m.Target == "Sync") == 2);
            // Deletion reaches both kinds of pages, and a page that subscribes later learns it too.
            (await http.DeleteAsync($"api/sessions/{published.SessionId}")).EnsureSuccessStatusCode();
            Assert.Equal("Deleted", (await first.WaitAsync(x => x.Target == "Sync" && x.Argument.GetProperty("status").GetString() == "Deleted")).Argument.GetProperty("status").GetString());
            await legacy.WaitAsync(x => x.Target == "State" && x.Argument.ValueKind == JsonValueKind.Null);
            await using (var late = await HubViewer.ConnectAsync(server.Endpoint))
            {
                await late.WatchAsync(published.SessionId, sync: true);
                Assert.Equal("Deleted", (await late.WaitAsync(x => x.Target == "Sync")).Argument.GetProperty("status").GetString());
                Assert.Equal("Deleted", (await late.WaitAsync(x => x.Target == "Beacon")).Argument.GetProperty("status").GetString());
            }
        }
        finally { await first.DisposeAsync(); await legacy.DisposeAsync(); }
        // A restarted server holds nothing in RAM: it cannot tell a deleted session from one not yet restored.
        Authorize(http, unpublished);
        (await http.PutAsJsonAsync($"api/sessions/{unpublished.SessionId}/state", state, LiveJson.Options)).EnsureSuccessStatusCode();
        await using (var before = await HubViewer.ConnectAsync(server.Endpoint))
        {
            await before.WatchAsync(unpublished.SessionId, sync: true);
            var generation = (await before.WaitAsync(x => x.Target == "Sync")).Argument.GetProperty("generation").GetString();
            await server.Kill(); await server.Start();
            await using var after = await HubViewer.ConnectAsync(server.Endpoint);
            await after.WatchAsync(unpublished.SessionId, sync: true);
            Assert.Equal("Awaiting", (await after.WaitAsync(x => x.Target == "Sync")).Argument.GetProperty("status").GetString());
            await using var deleted = await HubViewer.ConnectAsync(server.Endpoint);
            await deleted.WatchAsync(published.SessionId, sync: true);
            Assert.Equal("Awaiting", (await deleted.WaitAsync(x => x.Target == "Sync")).Argument.GetProperty("status").GetString());
            // The publisher restores the state: the waiting viewer gets it as a broadcast of a new generation.
            (await http.PutAsJsonAsync($"api/sessions/{unpublished.SessionId}/state", state, LiveJson.Options)).EnsureSuccessStatusCode();
            var restored = (await after.WaitAsync(x => x.Target == "Sync" && x.Argument.GetProperty("status").GetString() == "Live")).Argument;
            Assert.Equal(1, restored.GetProperty("revision").GetInt64());
            Assert.NotEqual(generation, restored.GetProperty("generation").GetString());
            var beacon = (await after.WaitAsync(x => x.Target == "Beacon" && x.Argument.GetProperty("status").GetString() == "Live")).Argument;
            Assert.Equal(restored.GetProperty("generation").GetString(), beacon.GetProperty("generation").GetString());
        }
    }

    // Applies a connection's messages with the browser's rules and checks the order the server promises: the first state
    // message is the subscription reply, every delta follows the revision before it, every full state is the next revision
    // of its generation (or a new generation), and a beacon always names the revision received last.
    private static (LiveSnapshot State, int Deltas) Converge(IReadOnlyList<HubMessage> messages)
    {
        LiveSnapshot? state = null; string? generation = null; long revision = 0; var deltas = 0;
        foreach (var message in messages)
        {
            switch (message.Target)
            {
                case "Sync":
                    var full = message.Argument.Deserialize<LiveSyncState>(LiveJson.Options)!;
                    Assert.Equal(LiveSessionStatus.Live, full.Status);
                    if (state is not null && full.Generation == generation) { Assert.Equal(revision + 1, full.Revision); }
                    (state, generation, revision) = (full.State, full.Generation, full.Revision);
                    break;
                case "Delta":
                    var delta = message.Argument.Deserialize<LiveDelta>(LiveJson.Options)!;
                    Assert.NotNull(state);
                    Assert.Equal((generation, revision, revision + 1), (delta.Generation, delta.BaseRevision, delta.Revision));
                    state = LiveSync.Apply(state, delta); Assert.NotNull(state);
                    revision = delta.Revision; deltas++;
                    break;
                case "Beacon":
                    Assert.NotNull(state);
                    var beacon = message.Argument.Deserialize<LiveSyncBeacon>(LiveJson.Options)!;
                    Assert.Equal((LiveSessionStatus.Live, generation, revision), (beacon.Status, beacon.Generation, beacon.Revision));
                    break;
            }
        }
        return (state!, deltas);
    }
    private static async Task<LiveSession> Create(ServerProcess server, HttpClient http)
    {
        using var request = server.CreateSession(); using var response = await http.SendAsync(request); response.EnsureSuccessStatusCode();
        var session = (await response.Content.ReadFromJsonAsync<LiveSession>(LiveJson.Options))!;
        Authorize(http, session);
        return session;
    }
    private static void Authorize(HttpClient http, LiveSession session) => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.PublisherToken);
    private static async Task<LiveSnapshot> Read(HttpClient http, LiveSession session) => (await http.GetFromJsonAsync<LiveSnapshot>($"api/sessions/{session.SessionId}/state", LiveJson.Options))!;
}

/// <summary>One received hub message: the target and its first argument (a completion's error text as "Completion").</summary>
internal sealed record HubMessage(int Index, string Target, JsonElement Argument, DateTime At);

/// <summary>A viewer connection speaking the SignalR JSON protocol like wwwroot/live.js, recording every message it receives.</summary>
internal sealed class HubViewer : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<HubMessage> _messages = [];
    private readonly Lock _gate = new();
    private Task _receiving = Task.CompletedTask, _pinging = Task.CompletedTask;

    public IReadOnlyList<HubMessage> Messages { get { lock (_gate) { return [.. _messages]; } } }

    public static async Task<HubViewer> ConnectAsync(string endpoint)
    {
        var viewer = new HubViewer();
        using (var http = new HttpClient { BaseAddress = new(endpoint) })
        using (var response = await http.PostAsync("live/negotiate?negotiateVersion=1", null))
        {
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var uri = new UriBuilder(new Uri(new Uri(endpoint), "live")) { Scheme = "ws", Query = "id=" + json.RootElement.GetProperty("connectionToken").GetString() };
            await viewer._socket.ConnectAsync(uri.Uri, CancellationToken.None);
        }
        await viewer.SendRawAsync("{\"protocol\":\"json\",\"version\":1}");
        viewer._receiving = viewer.ReceiveAsync();
        // The server closes a connection that sends nothing for 30 s; the page pings every 15 s.
        viewer._pinging = Task.Run(async () =>
        {
            try { while (true) { await Task.Delay(10000, viewer._stop.Token); await viewer.SendRawAsync("{\"type\":6}"); } }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        });
        return viewer;
    }
    public Task WatchV2Async(Guid id) => SendAsync("WatchSync", id.ToString(), LiveSync.Version2);
    public Task WatchAsync(Guid id, bool sync) => sync ? SendAsync("WatchSync", id.ToString(), LiveSync.Version) : SendAsync("Watch", id.ToString());
    public Task SendAsync(string target, params object[] arguments)
        => SendRawAsync(JsonSerializer.Serialize(new { type = 1, target, arguments, invocationId = "1" }));
    private async Task SendRawAsync(string json)
    {
        await _sending.WaitAsync();
        try { await _socket.SendAsync(Encoding.UTF8.GetBytes(json + "\u001e"), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sending.Release(); }
    }
    /// <summary>Waits for the first message (in arrival order) that matches.</summary>
    public async Task<HubMessage> WaitAsync(Func<HubMessage, bool> match, int seconds = 15)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            if (Messages.FirstOrDefault(match) is { } found) { return found; }
            if (_receiving.IsCompleted) { throw new IOException("Connection closed before the expected message."); }
            await Task.Delay(20, timeout.Token);
        }
    }
    private async Task ReceiveAsync()
    {
        var buffer = new byte[64 * 1024]; var pending = new StringBuilder(); var handshaken = false;
        try
        {
            while (true)
            {
                var read = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (read.MessageType == WebSocketMessageType.Close) { return; }
                pending.Append(Encoding.UTF8.GetString(buffer, 0, read.Count));
                var text = pending.ToString(); var end = text.LastIndexOf('\u001e');
                if (end < 0) { continue; }
                pending.Clear().Append(text[(end + 1)..]);
                foreach (var record in text[..end].Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var json = JsonDocument.Parse(record);
                    var root = json.RootElement;
                    if (!handshaken) { handshaken = true; continue; }
                    var type = root.TryGetProperty("type", out var t) ? t.GetInt32() : 0;
                    var message = type switch
                    {
                        1 => (root.GetProperty("target").GetString()!, root.GetProperty("arguments")[0].Clone()),
                        3 when root.TryGetProperty("error", out var error) => ("Completion", error.Clone()),
                        _ => ((string, JsonElement)?)null,
                    };
                    if (message is { } m) { lock (_gate) { _messages.Add(new(_messages.Count, m.Item1, m.Item2, DateTime.UtcNow)); } }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
    }
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { if (_socket.State == WebSocketState.Open) { await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } }
        catch (WebSocketException) { }
        await Task.WhenAll(_receiving, _pinging);
        _socket.Dispose(); _sending.Dispose(); _stop.Dispose();
    }
}
