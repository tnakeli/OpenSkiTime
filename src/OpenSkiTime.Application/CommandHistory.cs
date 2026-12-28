namespace OpenSkiTime.Application;

/// <summary>The opening and race a client read. Only the operator's decision can supply the approval time.</summary>
public sealed record CommandTarget(long Generation, Guid SeriesId, Guid? CompetitionId = null, int? Run = null,
    DateTimeOffset? ApprovedAt = null);

public enum RequestEvent { ApprovalAsked, Approved, Rejected, Expired, Lapsed, Failed, Committed, OutcomeUnknown, Started, StepDone,
    SendStarted, ResponseReceived, Reconciled }

public sealed record RequestRecord(string Command, string? ContentHash, Guid? ConnectionId, RequestEvent Last, long? Revision,
    FisDeliveryResult? Delivery = null, string? FailureReason = null, PdfWrite? RenderedPdf = null);

public enum TimingAction { Open, Start, Stop, Hold, Resume, Expect, Clear, Follow, RetryStorage, Reconnect, Restart, Pulse, SimulationClock, IgnoreWarning }

/// <summary>Operational requests have no effect on a replay. Only a deliberate action is recorded, never a screen refresh.</summary>
public sealed record TimingOperation(Guid ListId, TimingAction Action, CaptureRole Role = CaptureRole.A,
    int? Position = null, int? Bib = null, bool? Enabled = null, long? TimeTicks = null);

public interface ICommandHistory
{
    Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct);
    Task RecordTimingOperationAsync(CommandContext context, TimingOperation operation, RequestEvent transition,
        DateTimeOffset at, CancellationToken ct);
    Task RecordRequestAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, string? reason, CancellationToken ct);
}

/// <summary>Per-user history for work outside an open event. No paths, settings, credentials or command arguments.</summary>
public interface ILocalCommandHistory
{
    Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct = default);
    Task AppendAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, Guid? seriesId = null,
        long? revision = null, CancellationToken ct = default);
}

public sealed partial class SeriesWorkspace
{
    private void CheckTarget(CommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Target is { } target && (target.Generation != Session.Generation || target.SeriesId != Session.Series?.Id))
        { throw new SeriesConflictException(); }
    }

    private static ICommandHistory History(ISeriesFileSession session) => session as ICommandHistory
        ?? throw new SeriesFileException("The event file has no command history.");

    public Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct = default)
        => WithSessionAsync(s => History(s).FindRequestAsync(requestId, ct), ct);

    public Task ChangeTimingAsync(CommandContext context, Func<TimingWorkspace, CommandContext, Task> change, CancellationToken ct)
        => WithSessionAsync(async _ =>
        {
            ArgumentNullException.ThrowIfNull(change);
            CheckTarget(context);
            if (!Session.TimingVisible || Timing is not { } timing || context.Timing is not { } target)
            { throw new SeriesConflictException(); }
            timing.CheckTarget(target);
            await change(timing, context);
            return true;
        }, ct);

    public Task RecordTimingOperationAsync(CommandContext context, TimingOperation operation, RequestEvent transition,
        CancellationToken ct = default)
        => WithSessionAsync(async session =>
        {
            CheckTarget(context);
            await History(session).RecordTimingOperationAsync(context, operation, transition, Environment.Clock.GetUtcNow(), ct);
            return true;
        }, ct);

    public Task RecordRequestAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, string? reason = null,
        CancellationToken ct = default)
        => WithSessionAsync(async session =>
        {
            CheckTarget(context);
            await History(session).RecordRequestAsync(context, transition, at, reason, ct);
            return true;
        }, ct);
}
