using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenSkiTime.LiveTiming.Publishing;

/// <summary>One PDF the operator shares with the viewers. The content ID is calculated from the bytes.</summary>
public sealed record LiveDocument(string Title, string FileName, byte[] Content, DateTimeOffset? UpdatedAt = null)
{
    public string Id => LiveDocuments.Id(Content);
    public LiveDocumentInfo Info => new(Id, Title, FileName, Content.Length, UpdatedAt);
}
/// <summary>The live server does not offer PDF documents (a server older than the feature). Result publishing is unaffected.</summary>
public sealed class LiveDocumentsUnsupportedException()
    : Exception("Update this live timing server to share PDF documents. Results are published as usual.");
/// <summary>What one synchronization did: the IDs the server asked for and uploaded, those it already held, and those still to upload because results were pending (call SyncAsync again).</summary>
public sealed record LiveDocumentSync(string[] Uploaded, string[] AlreadyStored, string[]? Deferred = null);

/// <summary>
/// Content-addressed PDF transport to a standalone live server, separate from <see cref="StandalonePublisher"/>: it has its own
/// connection and its own timeouts. Uploads yield to result publishing in the same process targeting the same endpoint, or
/// when the caller reports pending results (<c>resultsPending</c>). Every upload is bounded by <c>uploadTimeout</c>. Use after the
/// state was published: the server holds documents only for a session with state, so after a server restart publish the state
/// again, then call <see cref="SyncAsync(IReadOnlyList{LiveDocument}, CancellationToken)"/>; the server names the missing documents and only those are uploaded again.
/// </summary>
public sealed class LiveDocumentPublisher : IDisposable
{
    public static readonly TimeSpan DefaultUploadTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxUploadTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private readonly HttpClient _http;
    private readonly string _sessionPath;
    private readonly string _selectionPath;
    private readonly TimeSpan _uploadTimeout;
    private readonly Uri _endpoint;
    private readonly Func<bool>? _resultsPending;
    private readonly Action<string> _log;
    private LiveDocumentCapability? _capability;
    public LiveDocumentPublisher(string endpoint, LiveSession session, Action<string>? log = null, TimeSpan? uploadTimeout = null,
        Func<bool>? resultsPending = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint); ArgumentNullException.ThrowIfNull(session);
        _log = log ?? (_ => { });
        _uploadTimeout = uploadTimeout is { } timeout && timeout > TimeSpan.Zero ? (timeout < MaxUploadTimeout ? timeout : MaxUploadTimeout) : DefaultUploadTimeout;
        var uri = new Uri(endpoint.TrimEnd('/') + "/");
        _endpoint = uri;
        _resultsPending = resultsPending;
        if (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
        { throw new LiveValidationException("Cloud publishing requires HTTPS (HTTP permitted only on loopback)."); }
        if (string.IsNullOrWhiteSpace(session.PublisherToken) || session.PublisherToken.Any(char.IsControl)) { throw new LiveValidationException("Missing session credential."); }
        _sessionPath = $"api/sessions/{session.SessionId}/documents";
        _selectionPath = $"api/sessions/{session.SessionId}/document-selection";
        _http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = uri, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add(LiveProtocol.Header, LiveProtocol.Version.ToString(CultureInfo.InvariantCulture));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.PublisherToken);
    }
    /// <summary>
    /// Asks the server for its optional features. A server without the capabilities endpoint (404 or 405) or without document
    /// support is reported explicitly with <see cref="LiveDocumentsUnsupportedException"/>; any other failure is a network or
    /// server error to retry. The answer is kept for this publisher.
    /// </summary>
    public async Task<LiveDocumentCapability> NegotiateAsync(CancellationToken ct)
    {
        if (_capability is not null) { return _capability; }
        using var response = await SendAsync(token => _http.GetAsync("api/capabilities", token), RequestTimeout, ct);
        _log($"Server capabilities HTTP {(int)response.StatusCode}");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) { throw new LiveDocumentsUnsupportedException(); }
        Ensure(response);
        LiveCapabilities? capabilities;
        try { capabilities = await response.Content.ReadFromJsonAsync<LiveCapabilities>(LiveJson.Options, ct); }
        catch (JsonException) { throw new IOException("Invalid server capabilities response."); }
        if (capabilities is null) { throw new IOException("Invalid server capabilities response."); }
        if (capabilities.Documents is not { MaxDocuments: > 0, MaxDocumentBytes: > 0, MaxSessionBytes: > 0, MaxServerBytes: > 0 } documents) { throw new LiveDocumentsUnsupportedException(); }
        return _capability = documents;
    }
    /// <summary>
    /// Makes the server's documents exactly <paramref name="documents"/>: declares the manifest, then uploads only the documents
    /// the server reports missing, one at a time. Everything is validated, also against the server's limits, before the first request.
    /// </summary>
    public Task<LiveDocumentSync> SyncAsync(IReadOnlyList<LiveDocument> documents, CancellationToken ct)
        => SyncAsync(documents, null, ct);

    public async Task<LiveDocumentSync> SyncAsync(IReadOnlyList<LiveDocument> documents, string[]? keepFileNames, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        // Local checks first: what the server would reject is never sent.
        if (documents.Any(x => x is null || x.Content is null || !LiveDocuments.HasPdfPrefix(x.Content))) { throw new LiveValidationException("Invalid live document."); }
        var capability = await NegotiateAsync(ct);
        if (keepFileNames is not null && capability.AtomicReplacement != true) { throw new LiveDocumentsUnsupportedException(); }
        var manifest = new LiveDocumentManifest([.. documents.Select(x => x.Info)], keepFileNames);
        LiveDocuments.Validate(manifest);
        if (manifest.Documents.Length > capability.MaxDocuments || manifest.Documents.Any(x => x.Bytes > capability.MaxDocumentBytes)
            || manifest.Documents.Sum(x => (long)x.Bytes) > capability.MaxSessionBytes)
        { throw new LiveValidationException("The documents exceed the limits of the live timing server."); }
        var manifestPath = keepFileNames is null ? _sessionPath : _selectionPath;
        using var declared = await SendAsync(token => _http.PutAsJsonAsync(manifestPath, manifest, LiveJson.Options, token), RequestTimeout, ct);
        _log($"Document manifest HTTP {(int)declared.StatusCode}, {manifest.Documents.Length} documents");
        if (declared.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            await ServerLostDocumentsAsync(ct);
            if (keepFileNames is not null && _capability?.AtomicReplacement != true) { throw new LiveDocumentsUnsupportedException(); }
        }
        if (declared.StatusCode == HttpStatusCode.Conflict) { throw new IOException("The live timing server has no published state for this session yet; publish the results first."); }
        if (keepFileNames is not null && declared.StatusCode == HttpStatusCode.BadRequest)
        { throw new LiveValidationException("The live server rejected the selected PDF manifest or its limits."); }
        Ensure(declared);
        LiveDocumentManifestReply? reply;
        try { reply = await declared.Content.ReadFromJsonAsync<LiveDocumentManifestReply>(LiveJson.Options, ct); }
        catch (JsonException) { throw new IOException("Invalid document manifest response."); }
        if (reply?.Missing is null) { throw new IOException("Invalid document manifest response."); }
        var wanted = documents.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First());
        if (reply.Missing.Any(x => !wanted.ContainsKey(x))) { throw new IOException("Invalid document manifest response."); }
        var uploaded = new List<string>();
        var missing = reply.Missing.Distinct().ToArray(); var deferred = new List<string>();
        for (var i = 0; i < missing.Length; i++)
        {
            // Results come first: a pending result is the caller's to publish, and uploads wait their turn (at most a few seconds).
            // When results are still pending afterwards no upload starts; the rest is reported as deferred for the next synchronization.
            for (var waited = 0; waited < 100 && ResultsPending(); waited++) { await Task.Delay(50, ct); }
            if (ResultsPending()) { deferred.AddRange(missing[i..]); break; }
            // An upload that is running when results become pending is cancelled and retried by the next synchronization.
            if (!await UploadAsync(wanted[missing[i]], ct)) { deferred.AddRange(missing[i..]); break; }
            uploaded.Add(missing[i]);
        }
        var held = manifest.Documents.Select(x => x.Id).Except(uploaded).Except(deferred);
        return new([.. uploaded], [.. held], [.. deferred]);
    }
    private async Task<bool> UploadAsync(LiveDocument document, CancellationToken ct)
    {
        using var content = new ByteArrayContent(document.Content);
        content.Headers.ContentType = new MediaTypeHeaderValue(LiveDocuments.ContentType);
        // Expect: 100-continue lets the server refuse (credential, listing, limits) before the megabytes are sent.
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{_sessionPath}/{document.Id}") { Content = content };
        request.Headers.ExpectContinue = true;
        // The upload yields to results: when results become pending while it runs, it is cancelled (false) so the uplink is free.
        using var yield = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = YieldToResultsAsync(yield, watchStop.Token);
        try
        {
            yield.Token.ThrowIfCancellationRequested();
            using var response = await SendAsync(token => _http.SendAsync(request, token), _uploadTimeout, yield.Token);
            _log($"Document upload HTTP {(int)response.StatusCode}, {document.Content.Length} bytes");
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) { await ServerLostDocumentsAsync(ct); }
            Ensure(response);
            return true;
        }
        catch (OperationCanceledException) when (yield.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _log("Document upload yielded to pending results");
            return false;
        }
        finally { watchStop.Cancel(); await watcher; }
    }

    private bool ResultsPending() => ResultPublishingPriority.IsActive(_endpoint) || _resultsPending?.Invoke() == true;

    private async Task YieldToResultsAsync(CancellationTokenSource upload, CancellationToken stop)
    {
        var publication = ResultPublishingPriority.WaitForPublicationAsync(_endpoint, stop);
        try
        {
            if (_resultsPending is null) { await publication; }
            else
            {
                while (!publication.IsCompleted && !_resultsPending())
                {
                    await Task.WhenAny(publication, Task.Delay(50, stop));
                    stop.ThrowIfCancellationRequested();
                }
            }
            if (!stop.IsCancellationRequested) { upload.Cancel(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { /* The upload ended. */ }
        finally
        {
            // If the caller signalled queued work first, keep the watcher alive until its registration is removed.
            try { await publication; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
    // A document endpoint answering 404/405 may mean the server was rolled back to a release without documents: forget the cached
    // capability and ask again, which reports an unsupported server explicitly. A server that still offers documents stays an HTTP error.
    private async Task ServerLostDocumentsAsync(CancellationToken ct)
    {
        _capability = null;
        await NegotiateAsync(ct);
    }
    // The whole exchange, including a slow body, is bounded; running out of time is a network failure to retry, not cancellation.
    private static async Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send, TimeSpan limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try { return await send(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The live timing server did not answer in time."); }
    }
    private static void Ensure(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.UpgradeRequired)
        { throw new LiveValidationException("The live timing server uses an incompatible protocol version. Update OpenSkiTime or choose a compatible server."); }
        if (response.StatusCode == HttpStatusCode.Unauthorized) { throw new LiveValidationException("The live timing server rejected the session credential."); }
        response.EnsureSuccessStatusCode();
    }
    public void Dispose() => _http.Dispose();
}
