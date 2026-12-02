using Microsoft.AspNetCore.Http.Features;

namespace OpenSkiTime.LiveTiming.Server;

/// <summary>The PDF document upload endpoint, separate from Program so that its ordering of authorization and body limit is testable.</summary>
public static class LiveDocumentEndpoints
{
    internal static int MaxConnections(IConfiguration config) =>
        Math.Clamp(config.GetValue("LiveTiming:MaxConnections", 1000), 10, 10000);

    /// <summary>
    /// One PDF as the raw request body. The session token is checked and the document must be listed before the body limit is raised to
    /// the declared size (at most 10 MiB) and any byte is read, so an unauthorized request never gets the larger limit.
    /// </summary>
    public static async Task<IResult> Upload(Guid id, string documentId, HttpContext context, SessionStore store, TimeSpan uploadTimeout, Func<Task>? listingChanged = null)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(store);
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || store.Authorize(id, header[7..]) is null) { return Results.Unauthorized(); }
        if (!LiveDocuments.IsId(documentId)) { return Results.BadRequest(); }
        // The manifest entry is looked up and its exact size reserved server-wide in one locked step (503 when over capacity, checked
        // before the limit is raised, the buffer is allocated or any byte is read, also for Expect: 100-continue). The entry returned
        // with the reservation is the only one used below. The reservation is released on every exit.
        using var reservation = store.ReserveUpload(id, documentId);
        var declared = reservation.Declared;
        if (!string.Equals(context.Request.ContentType, LiveDocuments.ContentType, StringComparison.OrdinalIgnoreCase)) { return Results.StatusCode(415); }
        if (context.Request.ContentLength is { } length && length != declared.Bytes) { return Results.StatusCode(length > declared.Bytes ? 413 : 400); }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        { limit.MaxRequestBodySize = declared.Bytes; }
        // A slow or stalled upload is dropped after a bounded time; nothing is stored for it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(uploadTimeout);
        byte[]? body = null; var received = 0;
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
            if (reservation.AlreadyStored)
            {
                // A retry of a stored document is validated like a first upload (streamed, no second full-size buffer), so wrong
                // bytes never get a success answer. Nothing is changed.
                using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                hash.AppendData(head);
                var chunk = new byte[81920]; int got;
                while ((got = await context.Request.Body.ReadAsync(chunk, deadline.Token)) > 0)
                {
                    received += got;
                    if (received > declared.Bytes) { return Results.StatusCode(413); }
                    hash.AppendData(chunk, 0, got);
                }
                if (received != declared.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != declared.Id) { return Results.BadRequest(); }
                // The document may have been removed (and declared again) while the body streamed: success only for a copy that is still stored.
                return store.IsStored(id, declared) ? Results.Ok() : Results.Conflict();
            }
            body = new byte[declared.Bytes]; head.CopyTo(body, 0);
            int count;
            while (received < body.Length && (count = await context.Request.Body.ReadAsync(body.AsMemory(received), deadline.Token)) > 0) { received += count; }
            // Exactly the declared size is expected: any further byte makes the upload too large.
            if (received == body.Length && await context.Request.Body.ReadAsync(new byte[1], deadline.Token) > 0) { return Results.StatusCode(413); }
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(408); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return Results.StatusCode(413); }
        if (body is null || received != body.Length) { return Results.BadRequest(); }
        var changed = store.AddDocument(id, documentId, body);
        if (changed && listingChanged is not null) { await listingChanged(); }
        return Results.Ok();
    }
}
