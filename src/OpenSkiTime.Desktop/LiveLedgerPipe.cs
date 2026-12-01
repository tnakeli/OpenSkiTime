using System.IO.Pipes;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

internal sealed class LiveLedgerPipe(SeriesWorkspace workspace, string filePath) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    public string Name { get; } = "OpenSkiTime-live-ledger-" + Guid.NewGuid().ToString("N");

    public void Start()
    {
        var ct = _stop.Token;
        _ = Task.Run(() => ServeAsync(ct), ct);
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct);
                if (line is null || line.Length > 4 * 1024 * 1024) { continue; }
                var request = JsonSerializer.Deserialize<LivePublicationRequest>(line, LiveJson.Options);
                if (request is null) { continue; }
                var operation = request.Action switch
                {
                    LivePublicationAction.Read => LiveLedgerAction.Read,
                    LivePublicationAction.ReservePreDraw => LiveLedgerAction.ReservePreDraw,
                    LivePublicationAction.PrepareLive => LiveLedgerAction.PrepareLive,
                    LivePublicationAction.ConfirmLive => LiveLedgerAction.ConfirmLive,
                    _ => throw new SeriesFileException("Invalid publication ledger operation.")
                };
                var committed = await workspace.UpdateLiveLedgerAsync(filePath,
                    new(request.CompetitionId, request.SessionId, request.NewSession, operation, request.QualifyingSnapshot), ct);
                var state = new LivePublicationState(committed.Sequence, committed.FirstRunPublished, committed.PendingTransition);
                await writer.WriteLineAsync(JsonSerializer.Serialize(new LivePublicationReply(state), LiveJson.Options).AsMemory(), ct);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SeriesFileException or JsonException or ObjectDisposedException)
            { /* The disconnected or failed request has no acknowledgement. The worker retries from the durable ledger. */ }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
