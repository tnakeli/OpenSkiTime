using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

internal sealed class LiveLedgerPipe(SeriesWorkspace workspace, string filePath) : IDisposable
{
    private const int MaxRequestLength = 4 * 1024 * 1024;
    internal static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource _stop = new();
    public string Name { get; } = "OpenSkiTime-live-ledger-" + Guid.NewGuid().ToString("N");

    public void Start()
    {
        var ct = _stop.Token;
        _ = DesktopFailures.ObserveAsync(Task.Run(() => ServeAsync(ct), ct));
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
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(IoTimeout);
                var line = await ReadRequestAsync(reader, readTimeout.Token);
                if (line is null) { continue; }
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
                var reply = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new LivePublicationReply(state), LiveJson.Options) + "\n");
                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(IoTimeout);
                await pipe.WriteAsync(reply, writeTimeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SeriesFileException or JsonException or ObjectDisposedException)
            { /* The disconnected or failed request has no acknowledgement. The worker retries from the durable ledger. */ }
        }
    }

    private static async Task<string?> ReadRequestAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[4096];
        var request = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            var newline = Array.IndexOf(buffer, '\n', 0, read);
            var length = newline >= 0 ? newline : read;
            if (request.Length + length > MaxRequestLength) { return null; }
            request.Append(buffer, 0, length);
            if (newline >= 0) { return request.ToString(); }
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
