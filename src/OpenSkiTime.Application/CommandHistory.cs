namespace OpenSkiTime.Application;

/// <summary>The opening and race a client read. Only the operator's decision can supply the approval time.</summary>
public sealed record CommandTarget(long Generation, Guid SeriesId, Guid? CompetitionId = null, int? Run = null,
    DateTimeOffset? ApprovedAt = null);

public enum RequestEvent { ApprovalAsked, Approved, Rejected, Expired, Lapsed, Failed, Committed, OutcomeUnknown, Started }

public sealed record RequestRecord(string Command, string? ContentHash, Guid? ConnectionId, RequestEvent Last, long? Revision);

public interface ICommandHistory
{
    Task<RequestRecord?> FindRequestAsync(Guid requestId, CancellationToken ct);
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

    public Task RecordRequestAsync(CommandContext context, RequestEvent transition, DateTimeOffset at, string? reason = null,
        CancellationToken ct = default)
        => WithSessionAsync(async session =>
        {
            CheckTarget(context);
            await History(session).RecordRequestAsync(context, transition, at, reason, ct);
            return true;
        }, ct);
}
