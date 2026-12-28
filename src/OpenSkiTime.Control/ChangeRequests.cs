using System.Collections.Concurrent;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>Built by a use case from saved data. Save closes over the exact values that were previewed.</summary>
public sealed record PreparedChange(CommandTarget Target, RiskClass Risk, string Title, string Preview, string Fingerprint,
    OpenEdit Edit, Func<CommandContext, CancellationToken, Task> Save);

/// <summary>Only the desktop sees the card key. The request ID can ask for status, never give consent.</summary>
public sealed record ApprovalCard(Guid Key, Guid RequestId, string Client, string Title, string Preview, DateTimeOffset Expires);

/// <summary>
/// Short, transactional changes to the open race. No admission is held while a client waits or the operator decides.
/// Operations that can wait for devices or external services must not run inside this gate.
/// </summary>
public sealed class ChangeRequests(SeriesWorkspace workspace, Func<bool> approvalsEnabled) : IAsyncDisposable
{
    private sealed record Pending(ApprovalCard Card, CommandContext Context, PreparedChange Change,
        Func<CancellationToken, Task<PreparedChange>> Prepare)
    {
        public TaskCompletionSource<ControlReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();
    private readonly SemaphoreSlim _admission = new(1, 1);
    private int _paused;
    private int _waiters;
    private DateTimeOffset Now => workspace.Environment.Clock.GetUtcNow();
    public ApprovalCard? First => _pending.Values.MinBy(p => p.Card.Expires)?.Card;
    public int Count => _pending.Count;

    private static ControlReply Error(Guid id, string code, string message) => new(id, Error: new(code, message));
    private static ControlReply Busy(Guid id) => Error(id, ControlErrors.Blocked, "Another change is in progress. Try again shortly.");
    private static ControlReply Conflict(Guid id) => Error(id, ControlErrors.Conflict, "The data or approval changed. Read again before deciding.");
    private static ControlReply Unknown(Guid id) => Error(id, ControlErrors.OutcomeUnknown, "Check this request in the original event before trying again.");
    private static ControlReply Waiting(ApprovalCard card) => Error(card.RequestId, ControlErrors.ApprovalRequired,
        $"Approve {card.Title} in OpenSkiTime. Wait using request ID {card.RequestId}.");

    private ControlReply Reply(Guid id, RequestRecord record) => record.Last switch
    {
        RequestEvent.Committed when record.Revision is { } revision =>
            new(id, JsonSerializer.SerializeToElement(new { revision = revision.ToString(System.Globalization.CultureInfo.InvariantCulture) })),
        RequestEvent.ApprovalAsked when _pending.TryGetValue(id, out var item) && item.Context.Origin.ConnectionId == record.ConnectionId &&
            item.Context.Target!.Generation == workspace.Session.Generation && item.Card.Expires > Now => Waiting(item.Card),
        RequestEvent.Rejected => Error(id, ControlErrors.Blocked, "The operator rejected this request."),
        RequestEvent.Expired or RequestEvent.Lapsed or RequestEvent.ApprovalAsked => Conflict(id),
        RequestEvent.Failed => Error(id, ControlErrors.Failed, "The change failed. Nothing was saved."),
        _ => Unknown(id)
    };

    private static string ContentHash(ControlRequest request)
    {
        if (request.Arguments is not { ValueKind: JsonValueKind.Object } args) { throw CommandArguments.Invalid("Give named arguments."); }
        var values = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var argument in args.EnumerateObject())
        {
            if (!values.TryAdd(argument.Name, argument.Value)) { throw CommandArguments.Invalid("Duplicate argument."); }
        }
        return ReadQuery.Digest(new { request.Command, values });
    }

    private void Check(PreparedChange change, long generation)
    {
        if (change.Target.Generation != generation || generation != workspace.Session.Generation ||
            change.Target.SeriesId != workspace.Session.Series?.Id || change.Target.ApprovedAt is not null)
        { throw new SeriesConflictException(); }
        if (change.Risk is not (RiskClass.Change or RiskClass.Approval or RiskClass.ApprovalAlways))
        { throw new ControlException(ControlErrors.Blocked, "Only the operator can do this in OpenSkiTime."); }
        if (workspace.Session.Edits.Blocking(change.Edit) is { } edit)
        { throw new ControlException(ControlErrors.Blocked, $"The operator is editing {edit.Kind} in OpenSkiTime."); }
        if (Volatile.Read(ref _paused) != 0) { throw new ControlException(ControlErrors.Blocked, "Changes are paused."); }
    }

    public async Task<ControlReply> SubmitAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedChange>> prepare, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(prepare);
        var id = request.Id;
        if (id == Guid.Empty) { throw CommandArguments.Invalid("Give a request ID."); }
        var hash = ContentHash(request);
        var generation = workspace.Session.Generation;
        if (!await _admission.WaitAsync(0, ct)) { return Busy(id); }
        try
        {
            if (!workspace.IsOpen) { return Error(id, ControlErrors.Blocked, "Open the event first."); }
            if (await workspace.FindRequestAsync(id, ct) is { } previous)
            {
                return previous.ContentHash == hash && previous.Command == request.Command ? Reply(id, previous)
                    : Error(id, ControlErrors.Invalid, "This request ID was already used with different content.");
            }
            if (Volatile.Read(ref _paused) != 0) { return Busy(id); }
            var change = await prepare(ct);
            Check(change, generation);
            var origin = new ChangeOrigin(client.Channel == "mcp" ? ChangeChannel.Mcp : ChangeChannel.Cli,
                client.Client, client.ClientVersion, workspace.Environment.NewRequestId());
            var context = new CommandContext(id, origin, workspace.Session.Operator, Now)
            { Command = request.Command, ContentHash = hash, Target = change.Target };
            if (change.Risk == RiskClass.ApprovalAlways || change.Risk == RiskClass.Approval && approvalsEnabled())
            {
                if (_pending.Count >= 8) { return Error(id, ControlErrors.Blocked, "Finish the pending approvals first."); }
                var card = new ApprovalCard(workspace.Environment.NewRequestId(), id, client.Client, change.Title,
                    change.Preview, context.At.AddMinutes(10));
                await workspace.RecordRequestAsync(context, RequestEvent.ApprovalAsked, context.At, ct: ct);
                _pending[id] = new(card, context, change, prepare);
                return Waiting(card);
            }
            return await SaveAsync(change, context, ct);
        }
        catch (SeriesConflictException) { return Conflict(id); }
        catch (DomainValidationException ex) { return Error(id, ControlErrors.Invalid, ex.Message); }
        catch (ControlException ex) { return Error(id, ex.Code, ex.Message); }
        catch (SeriesFileException) { return Error(id, ControlErrors.Failed, "Cannot read or record this request. Check the event file."); }
        finally { _admission.Release(); }
    }

    private async Task<ControlReply> SaveAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        var id = context.RequestId;
        try
        {
            await change.Save(context, ct);
        }
        catch (Exception ex) when (ex is SeriesConflictException or DomainValidationException or SeriesFileException or OperationCanceledException)
        {
            // A failure after commit (such as reading back the new series) must return the saved result.
            var result = await RecoverAsync(context);
            if (result is not null) { return result; }
            if (ex is SeriesConflictException) { return Conflict(id); }
            if (ex is DomainValidationException invalid) { return Error(id, ControlErrors.Invalid, invalid.Message); }
            return Error(id, ControlErrors.Failed, "The change failed. Check the race and storage in OpenSkiTime.");
        }
        return await RecoverAsync(context) ?? Unknown(id);
    }

    private async Task<ControlReply?> RecoverAsync(CommandContext context)
    {
        if (context.Target!.Generation != workspace.Session.Generation) { return Unknown(context.RequestId); }
        try
        {
            var record = await workspace.FindRequestAsync(context.RequestId);
            if (record is null || record.Last == RequestEvent.ApprovalAsked) { return null; }
            return record.ContentHash == context.ContentHash ? Reply(context.RequestId, record) : Conflict(context.RequestId);
        }
        catch (SeriesFileException) { return Unknown(context.RequestId); }
    }

    public async Task<ControlReply> WaitAsync(Guid id, TimeSpan wait, CancellationToken ct = default)
    {
        if (wait < TimeSpan.Zero || wait > ControlProtocol.CommandTimeout) { throw CommandArguments.Invalid("Wait at most 45 seconds."); }
        if (wait > TimeSpan.Zero && _pending.TryGetValue(id, out var item) && item.Card.Expires > Now &&
            item.Context.Target!.Generation == workspace.Session.Generation)
        {
            try
            {
                if (Interlocked.Increment(ref _waiters) > ControlProtocol.MaxConnections / 2) { return Waiting(item.Card); }
                return await item.Completion.Task.WaitAsync(wait, ct);
            }
            catch (TimeoutException) { /* Check the durable answer in case the change just finished. */ }
            finally { Interlocked.Decrement(ref _waiters); }
        }
        if (workspace.IsOpen && await workspace.FindRequestAsync(id, ct) is { } record) { return Reply(id, record); }
        return Unknown(id);
    }

    public async Task<ControlReply?> DecideAsync(Guid key, bool approve)
    {
        await _admission.WaitAsync();
        try
        {
            var item = _pending.Values.FirstOrDefault(x => x.Card.Key == key);
            if (item is null) { return null; }
            if (item.Card.Expires <= Now) { return await EndAsync(item, RequestEvent.Expired); }
            if (!approve) { return await EndAsync(item, RequestEvent.Rejected); }
            var context = item.Context;
            try
            {
                var current = await item.Prepare(CancellationToken.None);
                Check(current, context.Target!.Generation);
                if (current.Target != item.Change.Target || current.Fingerprint != item.Change.Fingerprint ||
                    current.Risk != item.Change.Risk || current.Title != item.Card.Title || current.Preview != item.Card.Preview ||
                    context.Operator != workspace.Session.Operator) { return await EndAsync(item, RequestEvent.Lapsed); }
                var at = Now;
                if (item.Card.Expires <= at) { return await EndAsync(item, RequestEvent.Expired); }
                var result = await SaveAsync(item.Change, context with { Target = context.Target with { ApprovedAt = at } }, CancellationToken.None);
                if (result.Error?.Code == ControlErrors.Conflict) { return await EndAsync(item, RequestEvent.Lapsed); }
                if (result.Error is { Code: not ControlErrors.OutcomeUnknown }) { return await EndAsync(item, RequestEvent.Failed); }
                return Complete(item, result);
            }
            catch (Exception ex) when (ex is ControlException or SeriesConflictException or DomainValidationException or SeriesFileException)
            { return await EndAsync(item, RequestEvent.Lapsed); }
        }
        finally { _admission.Release(); }
    }

    private ControlReply Complete(Pending item, ControlReply reply)
    {
        _pending.TryRemove(item.Card.RequestId, out _);
        item.Completion.TrySetResult(reply);
        return reply;
    }

    private async Task<ControlReply> EndAsync(Pending item, RequestEvent transition)
    {
        var context = item.Context;
        try
        {
            await workspace.RecordRequestAsync(context, transition, Now);
            return Complete(item, Reply(context.RequestId, new(context.Command!, context.ContentHash, context.Origin.ConnectionId, transition, null)));
        }
        catch (SeriesConflictException) { return Complete(item, Conflict(context.RequestId)); }
        catch (SeriesFileException) { return Complete(item, Unknown(context.RequestId)); }
    }

    public async Task ExpireAsync()
    {
        if (_pending.IsEmpty || !await _admission.WaitAsync(0)) { return; }
        try
        {
            foreach (var item in _pending.Values)
            {
                if (item.Card.Expires <= Now) { await EndAsync(item, RequestEvent.Expired); }
                else if (item.Context.Target!.Generation != workspace.Session.Generation) { await EndAsync(item, RequestEvent.Lapsed); }
            }
        }
        finally { _admission.Release(); }
    }

    public async Task PauseAsync()
    {
        Volatile.Write(ref _paused, 1);
        await _admission.WaitAsync();
        try { foreach (var item in _pending.Values) { await EndAsync(item, RequestEvent.Lapsed); } }
        finally { _admission.Release(); }
    }

    public void Resume() => Volatile.Write(ref _paused, 0);

    public async ValueTask DisposeAsync()
    {
        await PauseAsync().ConfigureAwait(false);
        _admission.Dispose();
    }
}
