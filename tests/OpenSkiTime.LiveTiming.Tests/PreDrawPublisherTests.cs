using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Publishing;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

[Collection("Live timing processes")]
public sealed class PreDrawPublisherTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FirstTransitionRecoversAcrossLostWritesAndProcessRestart(bool commit, bool restart)
    {
        await using var server = new ServerProcess();
        await server.Start();
        var run1 = SyntheticRace.Create(4);
        var run2 = run1 with { Version = 2, CurrentRun = 2, Runs = [run1.Runs[0] with { Number = 2 }] };
        var ledger = new Ledger();
        using var failures = new LostWrite { LosePreDraw = true };
        using var original = new StandalonePublisher(server.Endpoint, publisherKey: server.PublisherKey, handler: failures);
        original.UsePublicationLedger(ledger.Record);
        var preDraw = new LivePreDraw(1, run1.Competition, [], run1.UpdatedAt);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<HttpRequestException>(() => original.PublishPreDrawAsync(preDraw, timeout.Token));
        var session = Assert.IsType<LiveSession>(original.Session);
        Assert.Equal(1, ledger.State.Sequence);
        using var http = new HttpClient { BaseAddress = new(server.Endpoint) };
        var path = $"api/sessions/{session.SessionId}/state";
        var before = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options, timeout.Token);
        Assert.Equal(LiveSessionStatusV2.PreDraw, before!.Status);

        failures.Transition = commit ? LostWrite.TransitionFailure.After : LostWrite.TransitionFailure.Before;
        await Assert.ThrowsAsync<HttpRequestException>(() => original.PublishAsync(run1, false, timeout.Token));
        Assert.True(ledger.State.FirstRunPublished);
        Assert.NotNull(ledger.State.PendingTransition);
        Assert.Equal(1, Assert.Single(failures.ConditionalRuns));
        if (restart)
        {
            await server.Kill();
            await server.Start();
        }

        using var recovery = new LostWrite();
        using var resumed = new StandalonePublisher(server.Endpoint, session, handler: recovery);
        resumed.UsePublicationLedger(ledger.Record);
        await resumed.PublishPreDrawAsync(preDraw, timeout.Token);
        Assert.Equal(0, recovery.PreDrawUploads);
        await resumed.PublishAsync(run2, true, timeout.Token);

        var final = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options, timeout.Token);
        Assert.Equal(LiveSessionStatusV2.Live, final!.Status);
        Assert.Equal(2, final.State!.CurrentRun);
        Assert.NotEqual(before.Generation, final.Generation);
        Assert.Null(ledger.State.PendingTransition);
        if (!commit) { Assert.Equal(1, Assert.Single(recovery.ConditionalRuns)); }
        else { Assert.Empty(recovery.ConditionalRuns); }

        if (restart)
        {
            // A publisher that loses its durable ledger and misclassifies an existing session as new can downgrade it.
            await server.Kill();
            await server.Start();
            using var broken = new StandalonePublisher(server.Endpoint, session);
            var lostLedger = new Ledger();
            broken.UsePublicationLedger(lostLedger.Record);
            await broken.PublishPreDrawAsync(preDraw, timeout.Token);
            var downgraded = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options, timeout.Token);
            Assert.Equal(LiveSessionStatusV2.PreDraw, downgraded!.Status);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransitionConflictReReadsAfterCompetingCommitOrRestart(bool restart)
    {
        await using var server = new ServerProcess();
        await server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var drawn = SyntheticRace.Create(4);
        var ledger = new Ledger();
        using var writes = new LostWrite();
        using var publisher = new StandalonePublisher(server.Endpoint, publisherKey: server.PublisherKey, handler: writes);
        publisher.UsePublicationLedger(ledger.Record);
        Assert.True(await publisher.PublishPreDrawAsync(new(1, drawn.Competition, [], drawn.UpdatedAt), ct));

        var session = Assert.IsType<LiveSession>(publisher.Session);
        using var http = new HttpClient { BaseAddress = new(server.Endpoint) };
        writes.BeforeConditional = async request =>
        {
            if (restart)
            {
                await server.Kill();
                await server.Start();
                return;
            }

            using var competing = new HttpRequestMessage(HttpMethod.Put, request.RequestUri)
            { Content = JsonContent.Create(drawn, options: LiveJson.Options) };
            foreach (var header in request.Headers) { competing.Headers.TryAddWithoutValidation(header.Key, header.Value); }
            using var committed = await http.SendAsync(competing, ct);
            Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
        };

        await publisher.PublishAsync(drawn, false, ct);
        var current = await http.GetFromJsonAsync<LiveSyncStateV2>($"api/sessions/{session.SessionId}/state?api=2", LiveJson.Options, ct);
        Assert.Equal(LiveSessionStatusV2.Live, current!.Status);
        Assert.Equal(1, current.State!.CurrentRun);
        Assert.Single(writes.ConditionalRuns);
        Assert.Null(ledger.State.PendingTransition);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("published")]
    [InlineData("restarted")]
    public async Task PreDrawConflictsRespectTheServerStateAndDurableSequence(string conflict)
    {
        await using var server = new ServerProcess();
        await server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var drawn = SyntheticRace.Create(4);
        var preDraw = new LivePreDraw(1, drawn.Competition, [], drawn.UpdatedAt);
        var ledger = new Ledger();
        using var writes = new LostWrite();
        using var publisher = new StandalonePublisher(server.Endpoint, publisherKey: server.PublisherKey, handler: writes);
        publisher.UsePublicationLedger(ledger.Record);
        using var http = new HttpClient();
        writes.BeforePreDraw = async request =>
        {
            if (conflict == "restarted")
            {
                await server.Kill();
                await server.Start();
                return;
            }

            var path = conflict == "stale" ? request.RequestUri! : new Uri(request.RequestUri!, "state");
            using var competing = new HttpRequestMessage(HttpMethod.Put, path);
            if (conflict == "stale")
            {
                var value = await request.Content!.ReadFromJsonAsync<LivePreDraw>(LiveJson.Options, ct);
                competing.Content = JsonContent.Create(value, options: LiveJson.Options);
            }
            else { competing.Content = JsonContent.Create(drawn, options: LiveJson.Options); }

            foreach (var header in request.Headers) { competing.Headers.TryAddWithoutValidation(header.Key, header.Value); }
            using var committed = await http.SendAsync(competing, ct);
            Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
        };

        if (conflict == "restarted")
        {
            var rejected = await Assert.ThrowsAsync<HttpRequestException>(() => publisher.PublishPreDrawAsync(preDraw, ct));
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.True(await publisher.PublishPreDrawAsync(preDraw, ct));
            Assert.Equal(2, ledger.State.Sequence);
        }
        else
        {
            Assert.Equal(conflict == "stale", await publisher.PublishPreDrawAsync(preDraw, ct));
            Assert.Equal(1, ledger.State.Sequence);
        }

        Assert.Equal(conflict == "published", ledger.State.FirstRunPublished);
        var state = await http.GetFromJsonAsync<LiveSyncStateV2>($"{server.Endpoint}/api/sessions/{publisher.Session!.SessionId}/state?api=2", LiveJson.Options, ct);
        Assert.Equal(conflict == "published" ? LiveSessionStatusV2.Live : LiveSessionStatusV2.PreDraw, state!.Status);
        Assert.Equal(1, state.Revision);
    }

    [Fact]
    public async Task MalformedRecoveryReadsCannotConfirmLiveAndPublishingCanRetry()
    {
        await using var server = new ServerProcess();
        await server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var ledger = new Ledger();
        using var writes = new LostWrite { ReportStalePreDraw = true };
        using var publisher = new StandalonePublisher(server.Endpoint, publisherKey: server.PublisherKey, handler: writes);
        publisher.UsePublicationLedger(ledger.Record);
        var drawn = SyntheticRace.Create(4);
        var preDraw = new LivePreDraw(1, drawn.Competition, [], drawn.UpdatedAt);

        writes.StateReadOverride = ("{}", "1, 2");
        await Assert.ThrowsAsync<IOException>(() => publisher.PublishPreDrawAsync(preDraw, ct));
        Assert.Equal(new LivePublicationState(1, false, null), ledger.State);

        var validLookingLive = new LiveSyncStateV2(LiveSessionStatusV2.Live, "synthetic-generation", 1, drawn);
        (string Body, string? Versions)[] invalidResponses =
        [
            ("{}", "1, 2"),
            ("{", "1, 2"),
            (JsonSerializer.Serialize(validLookingLive, LiveJson.Options), null),
            (JsonSerializer.Serialize(validLookingLive, LiveJson.Options), "1, 12"),
            (JsonSerializer.Serialize(validLookingLive with { State = null }, LiveJson.Options), "1, 2"),
            (JsonSerializer.Serialize(validLookingLive with { Generation = "" }, LiveJson.Options), "1, 2"),
            (JsonSerializer.Serialize(validLookingLive with { Revision = 0 }, LiveJson.Options), "1, 2")
        ];
        var expectedRetained = JsonSerializer.Serialize(drawn, LiveJson.Options);
        foreach (var response in invalidResponses)
        {
            writes.StateReadOverride = response;
            await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync(drawn, false, ct));
            Assert.Equal(new LivePublicationState(1, true, expectedRetained), ledger.State);
            Assert.Equal(0, writes.LiveUploads);
        }

        writes.StateReadOverride = null;
        await publisher.PublishAsync(drawn, false, ct);
        Assert.Equal(1, Assert.Single(writes.ConditionalRuns));
        Assert.Equal(1, writes.LiveUploads);
        Assert.Equal(new LivePublicationState(1, true, null), ledger.State);
    }

    [Fact]
    public async Task OlderServerRejectsPreDrawBeforeCreatingSessionButAcceptsFirstLiveDuringRunTwo()
    {
        using var handler = new OlderServer();
        using var publisher = new StandalonePublisher("http://localhost:5078", handler: handler);
        var ledger = new Ledger();
        publisher.UsePublicationLedger(ledger.Record);
        var initial = SyntheticRace.Create(4);
        var preDraw = new LivePreDraw(1, initial.Competition, [], initial.UpdatedAt);
        var unsupported = await Assert.ThrowsAsync<LiveValidationException>(() => publisher.PublishPreDrawAsync(preDraw, CancellationToken.None));
        Assert.Contains("Update the live timing server", unsupported.Message, StringComparison.Ordinal);
        Assert.Null(publisher.Session);
        Assert.Equal(0, handler.Creates);

        var run2 = initial with { CurrentRun = 2, Runs = [initial.Runs[0] with { Number = 2 }] };
        await publisher.PublishAsync(run2, false, CancellationToken.None);
        Assert.Equal(1, handler.Creates);
        Assert.Equal(2, handler.SentRun);
        Assert.True(ledger.State.FirstRunPublished);
        Assert.Null(ledger.State.PendingTransition);
    }

    private sealed class Ledger
    {
        public LivePublicationState State { get; private set; } = new(0, false, null);

        public Task<LivePublicationState> Record(Guid id, bool fresh, LivePublicationAction action, string? snapshot, CancellationToken ct)
        {
            State = action switch
            {
                LivePublicationAction.ReservePreDraw when !State.FirstRunPublished => State with { Sequence = State.Sequence + 1 },
                LivePublicationAction.PrepareLive when !State.FirstRunPublished => State with
                { FirstRunPublished = true, PendingTransition = State.Sequence > 0 ? snapshot : null },
                LivePublicationAction.ConfirmLive => State with { FirstRunPublished = true, PendingTransition = null },
                _ => State
            };
            return Task.FromResult(State);
        }
    }

    private sealed class LostWrite() : DelegatingHandler(new HttpClientHandler())
    {
        public enum TransitionFailure { None, Before, After }
        public bool LosePreDraw { get; set; }
        public bool ReportStalePreDraw { get; set; }
        public (string Body, string? Versions)? StateReadOverride { get; set; }
        public Func<HttpRequestMessage, Task>? BeforeConditional { get; set; }
        public Func<HttpRequestMessage, Task>? BeforePreDraw { get; set; }
        public TransitionFailure Transition { get; set; }
        public List<int> ConditionalRuns { get; } = [];
        public int PreDrawUploads { get; private set; }
        public int LiveUploads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/state", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put) { LiveUploads++; }
                if (request.Method == HttpMethod.Get && request.RequestUri.Query == "?api=2"
                    && StateReadOverride is { } stateRead)
                {
                    var invalid = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(stateRead.Body, Encoding.UTF8, "application/json") };
                    if (stateRead.Versions is { } versions) { invalid.Headers.Add("X-OpenSkiTime-Live-Api", versions); }
                    return invalid;
                }
            }
            var preDraw = request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/pre-draw", StringComparison.Ordinal);
            if (preDraw)
            {
                PreDrawUploads++;
                if (BeforePreDraw is { } before)
                {
                    BeforePreDraw = null;
                    await before(request);
                }
            }
            var conditional = request.Headers.Contains(LivePreDraw.TransitionHeader);
            if (conditional)
            {
                var state = await request.Content!.ReadFromJsonAsync<LiveSnapshot>(LiveJson.Options, ct);
                ConditionalRuns.Add(state!.CurrentRun);
                if (BeforeConditional is { } before)
                {
                    BeforeConditional = null;
                    await before(request);
                }
                if (Transition == TransitionFailure.Before) { throw new HttpRequestException("Synthetic write lost before delivery."); }
            }
            var response = await base.SendAsync(request, ct);
            if (preDraw && ReportStalePreDraw)
            {
                using (response) { response.EnsureSuccessStatusCode(); }
                return new(HttpStatusCode.Conflict) { Content = new StringContent(LivePreDraw.StaleWrite) };
            }
            if ((preDraw && LosePreDraw) || (conditional && Transition == TransitionFailure.After))
            {
                using (response) { response.EnsureSuccessStatusCode(); }
                throw new HttpRequestException("Synthetic response lost after commit.");
            }
            return response;
        }
    }

    private sealed class OlderServer : HttpMessageHandler
    {
        public int Creates { get; private set; }
        public int SentRun { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("2", Assert.Single(request.Headers.GetValues(LiveProtocol.Header)));
            if (request.RequestUri!.AbsolutePath == "/health")
            { return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { protocol = 2 }) }; }
            if (request.Method == HttpMethod.Post)
            {
                Creates++;
                return new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new LiveSession(Guid.NewGuid(), "synthetic-token", DateTimeOffset.UtcNow.AddDays(1), "http://localhost:5078/r/test"), options: LiveJson.Options) };
            }
            Assert.False(request.Headers.Contains(LivePreDraw.TransitionHeader));
            var state = await request.Content!.ReadFromJsonAsync<LiveSnapshot>(LiveJson.Options, cancellationToken);
            SentRun = state!.CurrentRun;
            return new(HttpStatusCode.OK);
        }
    }
}
