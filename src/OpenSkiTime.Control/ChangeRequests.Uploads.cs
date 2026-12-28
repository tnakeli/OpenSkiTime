using System.Collections.Concurrent;
using System.Text.Json;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed record ControlSubmissions(Func<FisDispatch, CancellationToken, Task<FisSubmissionResponse>> Upload,
    Func<Guid, CancellationToken, Task<FisSubmissionResponse>> Status);

internal sealed record PreparedUpload(ControlSubmissions Client, FisUploadTestScenario? Scenario);

public sealed partial class ChangeRequests
{
    private sealed class UploadWork(CommandContext context)
    {
        public CommandContext Context { get; } = context;
        public CancellationTokenSource Cancellation { get; } = new(TimeSpan.FromMinutes(2));
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, UploadWork> _uploads = new();
    private const string UnresolvedUpload = "UnresolvedFisUpload";
    private const string UploadLimit = "FisUploadLimit";
    private bool UploadBusy(PreparedChange change) => change.Upload is not null && _uploads.Count >= 3;

    private static ControlReply Uploading(Guid id) =>
        new(id, JsonSerializer.SerializeToElement(new { operation = id, state = "sending" }));

    private static ControlReply DeliveryReply(Guid id, FisDeliveryResult result) =>
        new(id, JsonSerializer.SerializeToElement(new
        {
            operation = id, state = result.Failure is null ? "received" : "refused", submission = result.SubmissionId,
            test = result.Test, failure = result.Failure, summary = result.Summary
        }, JsonSerializerOptions.Web));

    private async Task<ControlReply> StartUploadAsync(PreparedChange change, PreparedUpload upload,
        CommandContext context, CancellationToken ct)
    {
        var dispatch = workspace.BeginFisSend(context, upload.Scenario);
        try
        {
            await change.Save(dispatch.Context, ct);
            var work = new UploadWork(context);
            _uploads[context.RequestId] = work;
            // Decouple the transfer from this connection. The claim is already durable on return.
            _ = Task.Run(() => UploadAsync(work, upload.Client, dispatch), CancellationToken.None);
            return Uploading(context.RequestId);
        }
        catch { dispatch.Dispose(); throw; }
    }

    private async Task UploadAsync(UploadWork work, ControlSubmissions client, FisDispatch dispatch)
    {
        try
        {
            await client.Upload(dispatch, work.Cancellation.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The durable receipt alone answers wait and replay. No exception, token or response text goes to the client.
        }
        finally
        {
            dispatch.Dispose();
            _uploads.TryRemove(work.Context.RequestId, out _);
            work.Done.TrySetResult();
            work.Cancellation.Dispose();
        }
    }

    private void CancelUploads()
    {
        // Never hold admission while waiting for HTTP. A late answer cannot be written into a different opening.
        foreach (var upload in _uploads.Values)
        {
            try { _ = upload.Cancellation.CancelAsync(); }
            catch (ObjectDisposedException) { /* Already completed. */ }
        }
    }
}
