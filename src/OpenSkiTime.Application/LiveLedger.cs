namespace OpenSkiTime.Application;

public enum LiveLedgerAction { ReservePreDraw, PrepareLive, ConfirmLive, Read }

public sealed record LiveLedgerRequest(Guid CompetitionId, Guid SessionId, bool NewSession, LiveLedgerAction Action,
    string? QualifyingSnapshot = null);

public sealed record LiveLedgerState(long Sequence, bool FirstRunPublished, string? PendingTransition);

public interface ILiveLedgerStore
{
    Task<LiveLedgerState> UpdateLiveLedgerAsync(LiveLedgerRequest request, CommandContext context, CancellationToken ct);
}

public sealed partial class SeriesWorkspace
{
    public Task<LiveLedgerState> UpdateLiveLedgerAsync(string filePath, LiveLedgerRequest request, CancellationToken ct)
        => WithSessionAsync(s => s is ILiveLedgerStore ledger && s.FilePath == filePath
            ? ledger.UpdateLiveLedgerAsync(request, NewCommand(ChangeOrigin.System), ct)
            : throw new SeriesFileException("Reopen live timing for the current series."), ct);
}
