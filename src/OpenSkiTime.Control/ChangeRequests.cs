using System.Collections.Concurrent;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>Built by a use case from saved data. Save closes over the exact values that were previewed.</summary>
public sealed record PreparedChange(CommandTarget Target, RiskClass Risk, string Title, string Preview, string Fingerprint,
    OpenEdit Edit, Func<CommandContext, CancellationToken, Task> Save)
{
    internal bool StorageRetry { get; init; }
    internal PreparedUpload? Upload { get; init; }
    internal PreparedPrint? Print { get; init; }
    internal bool ViaPanel { get; init; }
}

/// <summary>Only the desktop sees the card key. The request ID can ask for status, never give consent.</summary>
public sealed record ApprovalCard(Guid Key, Guid RequestId, string Client, string Title, string Preview, DateTimeOffset Expires);

/// <summary>
/// Short, transactional changes to the open race. No admission is held while a client waits or the operator decides.
/// Operations that can wait for devices or external services must not run inside this gate.
/// </summary>
public sealed partial class ChangeRequests(SeriesWorkspace workspace, Func<bool> approvalsEnabled,
    ILocalCommandHistory? localHistory = null) : IAsyncDisposable
{
    private sealed record Pending(ApprovalCard Card, CommandContext Context, PreparedChange Change,
        Func<CancellationToken, Task<PreparedChange>> Prepare, bool LocalAction)
    {
        public TaskCompletionSource<ControlReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();
    private readonly SemaphoreSlim _admission = new(1, 1);
    private TaskCompletionSource? _leavingTiming;
    private sealed record PanelWork(Guid Id, TaskCompletionSource Done);
    private PanelWork? _panelWork;
    private sealed record DeviceWork(Guid Id, CancellationTokenSource Stop, TaskCompletionSource Done);
    private DeviceWork? _deviceWork;
    private int _paused;
    private int _waiters;
    private DateTimeOffset Now => workspace.Environment.Clock.GetUtcNow();
    public ApprovalCard? First => _pending.Values.MinBy(p => p.Card.Expires)?.Card;
    public int Count => _pending.Count;

    private static ControlReply Error(Guid id, string code, string message) => new(id, Error: new(code, message));
    private static ControlReply Busy(Guid id) => Error(id, ControlErrors.Blocked, "Another change is in progress. Try again shortly.");
    // Test imports reopen the current file too. Check new requests and cards queued before panel or device work began.
    private static bool ChangesOpenFile(string? command) => command is "series.close" or "series.open" or
        "series.upgrade" or "series.create" or "fis.create" or "skialp.import";
    private static ControlReply Conflict(Guid id) => Error(id, ControlErrors.Conflict, "The data or approval changed. Read again before deciding.");
    private static ControlReply Unknown(Guid id) => Error(id, ControlErrors.OutcomeUnknown, "Check this request in the original event before trying again.");
    private static ControlReply Waiting(ApprovalCard card) => Error(card.RequestId, ControlErrors.ApprovalRequired,
        $"Approve {card.Title} in OpenSkiTime. Wait using request ID {card.RequestId}.");

    private ControlReply Reply(Guid id, RequestRecord record) => record.Last switch
    {
        RequestEvent.StepDone when record.RenderedPdf is not null => PrintIncomplete(id),
        RequestEvent.SendStarted when _uploads.TryGetValue(id, out var work) &&
            work.Context.Origin.ConnectionId == record.ConnectionId => Uploading(id),
        RequestEvent.ResponseReceived when record.Delivery is { } result => DeliveryReply(id, result),
        RequestEvent.Reconciled => Error(id, ControlErrors.Blocked, "The operator resolved this upload. Do not send it again."),
        RequestEvent.Started or RequestEvent.Committed when _lookups.TryGetValue(id, out var operation) =>
            LookupReply(id, operation),
        RequestEvent.Committed when IsLookup(record.Command) => Error(id, ControlErrors.Conflict, LookupUnavailable),
        RequestEvent.Committed when record.Revision is { } revision =>
            new(id, JsonSerializer.SerializeToElement(new { revision = revision.ToString(System.Globalization.CultureInfo.InvariantCulture) })),
        RequestEvent.ApprovalAsked when _pending.TryGetValue(id, out var item) && item.Context.Origin.ConnectionId == record.ConnectionId &&
            item.Context.Target!.Generation == workspace.Session.Generation && item.Card.Expires > Now => Waiting(item.Card),
        RequestEvent.Rejected => Error(id, ControlErrors.Blocked, "The operator rejected this request."),
        RequestEvent.Expired or RequestEvent.Lapsed or RequestEvent.ApprovalAsked => Conflict(id),
        RequestEvent.Failed when record.FailureReason == UnresolvedUpload => Error(id, ControlErrors.Blocked, FisSendBlockedException.Recovery),
        RequestEvent.Failed when record.FailureReason == UploadLimit => Busy(id),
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

    private void Check(PreparedChange change, long generation, bool localAction)
    {
        if (change.Target.Generation != generation || generation != workspace.Session.Generation ||
            change.Target.SeriesId != (workspace.Session.Series?.Id ?? Guid.Empty) || change.Target.ApprovedAt is not null)
        { throw new SeriesConflictException(); }
        if (change.Risk is not (RiskClass.Change or RiskClass.Approval or RiskClass.ApprovalAlways))
        { throw new ControlException(ControlErrors.Blocked, "Only the operator can do this in OpenSkiTime."); }
        if (!change.StorageRetry && workspace.Session.Edits.Blocking(change.Edit, navigation: localAction && !change.ViaPanel) is { } edit)
        { throw new ControlException(ControlErrors.Blocked, $"The operator is editing {edit.Kind} in OpenSkiTime."); }
        if (Volatile.Read(ref _paused) != 0) { throw new ControlException(ControlErrors.Blocked, "Changes are paused."); }
    }

    public Task<ControlReply> SubmitAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedChange>> prepare, CancellationToken ct = default)
        => SubmitCoreAsync(client, request, prepare, localAction: false, ct);

    public Task<ControlReply> SubmitLocalAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedChange>> prepare, CancellationToken ct = default)
        => SubmitCoreAsync(client, request, prepare, localAction: true, ct);

    internal Task<ControlReply> SubmitPdfAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedChange>> prepare, ControlFiles files, CancellationToken ct)
        => SubmitCoreAsync(client, request, prepare, localAction: false, ct, files);

    private Task<ControlReply> SubmitCoreAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedChange>> prepare, bool localAction, CancellationToken ct, ControlFiles? pdfFiles = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        return AdmitAsync(client, request, localAction, async (attempt, generation) =>
        {
            var id = request.Id;
            var change = await prepare(ct);
            Check(change, generation, localAction);
            if (change.ViaPanel && _panelWork is not null) { return Busy(id); }
            if (request.Command == "devices.configure" && _deviceWork is not null) { return Busy(id); }
            if (_printing is not null && (change.Print is not null || localAction && change.Edit.Kind == EditorKind.Pdf))
            { return Busy(id); }
            if (UploadBusy(change)) { return Busy(id); }
            var context = attempt with { Target = change.Target };
            if (change.Risk == RiskClass.ApprovalAlways || change.Risk == RiskClass.Approval && approvalsEnabled())
            {
                if (_pending.Count >= 8) { return Error(id, ControlErrors.Blocked, "Finish the pending approvals first."); }
                var card = new ApprovalCard(workspace.Environment.NewRequestId(), id, client.Client, change.Title,
                    change.Preview, context.At.AddMinutes(10));
                await RecordAsync(context, localAction, RequestEvent.ApprovalAsked, context.At, ct);
                _pending[id] = new(card, context, change, prepare, localAction);
                return Waiting(card);
            }
            if (localAction) { return await SaveLocalAsync(change, context, ct); }
            return await SaveAsync(change, context, ct);
        }, ct, pdfFiles);
    }

    private async Task<ControlReply> AdmitAsync(ControlHello client, ControlRequest request, bool localAction,
        Func<CommandContext, long, Task<ControlReply>> run, CancellationToken ct, ControlFiles? pdfFiles = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        var id = request.Id;
        if (id == Guid.Empty) { throw CommandArguments.Invalid("Give a request ID."); }
        var hash = ContentHash(request);
        var generation = workspace.Session.Generation;
        if (!await _admission.WaitAsync(0, ct)) { return Busy(id); }
        try
        {
            if (localAction && localHistory is null) { return Error(id, ControlErrors.Blocked, "Local history is unavailable."); }
            if (_printing?.RequestId == id || _panelWork?.Id == id || _deviceWork?.Id == id) { return Busy(id); }
            if (await FindAsync(id, ct) is { } previous)
            {
                if (previous.ContentHash == hash && previous.Command == request.Command && previous.RenderedPdf is { } proof &&
                    pdfFiles is not null && Volatile.Read(ref _paused) == 0 && _timingWork is null && _leavingTiming is null)
                { return await FinishPrintedAsync(id, generation, previous, proof, pdfFiles, ct); }
                return previous.ContentHash == hash && previous.Command == request.Command ? Reply(id, previous)
                    : Error(id, ControlErrors.Invalid, "This request ID was already used with different content.");
            }
            if ((_timingWork is not null || _leavingTiming is not null) && request.Command != "timing.retry-storage") { return Busy(id); }
            if ((_panelWork is not null || _deviceWork is not null) && ChangesOpenFile(request.Command)) { return Busy(id); }
            if (!localAction && !workspace.IsOpen) { return Error(id, ControlErrors.Blocked, "Open the event first."); }
            if (Volatile.Read(ref _paused) != 0) { return Busy(id); }
            var origin = new ChangeOrigin(client.Channel == "mcp" ? ChangeChannel.Mcp : ChangeChannel.Cli,
                client.Client, client.ClientVersion, workspace.Environment.NewRequestId());
            var context = new CommandContext(id, origin, workspace.Session.Operator, Now)
            { Command = request.Command, ContentHash = hash };
            return await run(context, generation);
        }
        catch (SeriesConflictException) { return Conflict(id); }
        catch (DomainValidationException ex) { return Error(id, ControlErrors.Invalid, ex.Message); }
        catch (ControlException ex) { return Error(id, ex.Code, ex.Message); }
        catch (TimingBlockedException ex) { return Error(id, ControlErrors.Blocked, ex.Message); }
        catch (SeriesFileException) { return Error(id, ControlErrors.Failed, "Cannot read or record this request. Check the event file."); }
        finally { _admission.Release(); }
    }

    private async Task<RequestRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        if (localHistory is not null && await localHistory.FindRequestAsync(id, ct) is { } local) { return local; }
        return workspace.IsOpen ? await workspace.FindRequestAsync(id, ct) : null;
    }

    private Task RecordAsync(CommandContext context, bool localAction, RequestEvent transition, DateTimeOffset at, CancellationToken ct,
        string? reason = null)
        => localAction ? localHistory!.AppendAsync(context, transition, at, workspace.Session.Series?.Id, ct: ct)
            : workspace.RecordRequestAsync(context, transition, at, reason, ct);

    // There is no transaction spanning the old file, the new file and the local log. Claim the ID
    // durably first. If the operation is interrupted, a retry can only report an unknown outcome.
    private async Task<ControlReply> SaveLocalAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        var id = context.RequestId;
        var previous = workspace.Session.Series;
        if (context.Target!.ApprovedAt is { } approved)
        { await RecordAsync(context, true, RequestEvent.Approved, approved, ct); }
        await RecordAsync(context, true, RequestEvent.Started, Now, ct);
        try
        {
            // Only replacing or closing the event invalidates unrelated pending approvals.
            if (change.Edit.Kind == EditorKind.Series)
            {
                foreach (var item in _pending.Values.Where(x => x.Context.RequestId != id))
                { await EndAsync(item, RequestEvent.Lapsed); }
            }
            Check(change, context.Target.Generation, localAction: true);
            // The desktop needs to distinguish an operator click from a skipped approval.
            if (change.Edit.Kind == EditorKind.Series || context.Command == "app.navigate")
            { await SaveAcrossDeviceDrainAsync(change, context, ct); }
            else if (context.Command == "devices.configure") { await SaveDevicesAsync(change, context, ct); }
            else if (change.ViaPanel) { await SaveThroughPanelAsync(change, context, ct); }
            else if (change.Edit.Kind == EditorKind.Pdf)
            { await WithPrinterAsync(id, () => change.Save(context, ct)); }
            else { await change.Save(context, ct); }
            var result = workspace.Session.Series ?? previous;
            await localHistory!.AppendAsync(context, RequestEvent.Committed, Now, result?.Id, result?.Revision ?? 0, CancellationToken.None);
            return Reply(id, new(context.Command!, context.ContentHash, context.Origin.ConnectionId, RequestEvent.Committed, result?.Revision ?? 0));
        }
        catch (Exception ex) when (ex is ControlException or TimingBlockedException or SeriesConflictException or DomainValidationException)
        {
            if (workspace.Session.Generation != context.Target.Generation) { return Unknown(id); }
            try { await RecordAsync(context, true, RequestEvent.Failed, Now, CancellationToken.None); }
            catch (Exception failure) when (failure is SeriesFileException or SeriesConflictException) { return Unknown(id); }
            return ex switch
            {
                ControlException error => Error(id, error.Code, error.Message),
                TimingBlockedException blocked => Error(id, ControlErrors.Blocked, blocked.Message),
                DomainValidationException invalid => Error(id, ControlErrors.Invalid, invalid.Message),
                _ => Conflict(id)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SeriesFileException or OperationCanceledException)
        { return Unknown(id); }
    }

    // Keep the reservation through the desktop transition, but let a separate request retry storage.
    // The local claim was written under admission, so duplicate IDs cannot repeat the transition.
    private async Task SaveAcrossDeviceDrainAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        _leavingTiming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _admission.Release();
        try { await change.Save(context, ct); }
        finally
        {
            await _admission.WaitAsync(CancellationToken.None);
            _leavingTiming.TrySetResult();
            _leavingTiming = null;
        }
    }

    // The local claim prevents a duplicate save. Keep unrelated commands and approval decisions available
    // while USB identification runs. The desktop rechecks the target and device state before saving.
    private async Task SaveDevicesAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var work = _deviceWork = new(context.RequestId, stop, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _admission.Release();
        try { await change.Save(context, stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { throw new TimingBlockedException("Timing device configuration was cancelled."); }
        finally
        {
            await _admission.WaitAsync(CancellationToken.None);
            _deviceWork = null;
            work.Done.TrySetResult();
        }
    }

    // Panel startup and worker commands can wait on another process. Keep a single reservation
    // for the panel while releasing admission to timing, including Stop and storage retries.
    private async Task SaveThroughPanelAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        var work = _panelWork = new(context.RequestId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _admission.Release();
        try { await change.Save(context, ct); }
        finally
        {
            await _admission.WaitAsync(CancellationToken.None);
            _panelWork = null;
            work.Done.TrySetResult();
        }
    }

    private async Task<ControlReply> SaveAsync(PreparedChange change, CommandContext context, CancellationToken ct)
    {
        var id = context.RequestId;
        try
        {
            if (change.Print is { } print) { return await PrintAsync(change, print, context, ct); }
            if (change.Upload is { } upload) { return await StartUploadAsync(change, upload, context, ct); }
            if (change.ViaPanel) { await SaveThroughPanelAsync(change, context, ct); }
            else { await change.Save(context, ct); }
        }
        catch (ControlException ex) when (change.ViaPanel)
        { return await RecoverAsync(context) ?? Error(id, ex.Code, ex.Message); }
        catch (IOException) when (change.ViaPanel)
        { return await RecoverAsync(context) ?? Unknown(id); }
        catch (Exception ex) when (ex is SeriesConflictException or DomainValidationException or SeriesFileException or OperationCanceledException)
        {
            // A failure after commit (such as reading back the new series) must return the saved result.
            var result = await RecoverAsync(context);
            if (result is not null) { return result; }
            if (ex is FisSendBlockedException) { return Error(id, ControlErrors.Blocked, ex.Message); }
            if (ex is SeriesConflictException) { return Conflict(id); }
            if (ex is DomainValidationException invalid) { return Error(id, ControlErrors.Invalid, invalid.Message); }
            return Error(id, ControlErrors.Failed, "The change failed. Check the race and storage in OpenSkiTime.");
        }
        return await RecoverAsync(context) ?? Unknown(id);
    }

    private async Task<ControlReply?> RecoverAsync(CommandContext context)
    {
        // A successful test import reopens the same event to drop the previous timing projection.
        // After a reopen only a committed receipt from this exact attempt can establish success.
        var reopened = context.Target!.Generation != workspace.Session.Generation;
        if (reopened && context.Target.SeriesId != workspace.Session.Series?.Id) { return Unknown(context.RequestId); }
        try
        {
            var record = await workspace.FindRequestAsync(context.RequestId);
            if (reopened && (record?.Last != RequestEvent.Committed || record.ConnectionId != context.Origin.ConnectionId))
            { return Unknown(context.RequestId); }
            if (record is null || record.Last == RequestEvent.ApprovalAsked) { return null; }
            return record.ContentHash == context.ContentHash ? Reply(context.RequestId, record) : Conflict(context.RequestId);
        }
        catch (SeriesFileException) { return Unknown(context.RequestId); }
    }

    public async Task<ControlReply> WaitAsync(Guid id, TimeSpan wait, CancellationToken ct = default)
    {
        if (wait < TimeSpan.Zero || wait > ControlProtocol.CommandTimeout) { throw CommandArguments.Invalid("Wait at most 45 seconds."); }
        if (wait > TimeSpan.Zero && _uploads.TryGetValue(id, out var upload) && upload.Context.Target!.Generation == workspace.Session.Generation)
        {
            try
            {
                if (Interlocked.Increment(ref _waiters) <= ControlProtocol.MaxConnections / 2)
                { await upload.Done.Task.WaitAsync(wait, ct); }
            }
            catch (TimeoutException) { return Uploading(id); }
            finally { Interlocked.Decrement(ref _waiters); }
        }
        if (wait > TimeSpan.Zero && _timingWork is { } timing && timing.Context.RequestId == id)
        {
            try
            {
                if (Interlocked.Increment(ref _waiters) <= ControlProtocol.MaxConnections / 2)
                { return await timing.Completion.Task.WaitAsync(wait, ct); }
            }
            catch (TimeoutException) { return Unknown(id); }
            finally { Interlocked.Decrement(ref _waiters); }
        }
        if (_lookups.TryGetValue(id, out var lookup))
        {
            if (wait > TimeSpan.Zero && !lookup.Completion.Task.IsCompleted)
            {
                try
                {
                    if (Interlocked.Increment(ref _waiters) <= ControlProtocol.MaxConnections / 2)
                    { await lookup.Completion.Task.WaitAsync(wait, ct); }
                }
                catch (TimeoutException) { /* Return the current state below. */ }
                finally { Interlocked.Decrement(ref _waiters); }
            }
            return LookupReply(id, lookup);
        }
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
        if (await FindAsync(id, ct) is { } record) { return Reply(id, record); }
        return Unknown(id);
    }

    public async Task<ControlReply?> DecideAsync(Guid key, bool approve)
    {
        await _admission.WaitAsync();
        try
        {
            var item = _pending.Values.FirstOrDefault(x => x.Card.Key == key);
            if (item is null) { return null; }
            if (_panelWork is not null && (item.Change.ViaPanel || ChangesOpenFile(item.Context.Command)) ||
                approve && _deviceWork is not null && ChangesOpenFile(item.Context.Command))
            { return Busy(item.Card.RequestId); }
            if (_printing is not null && (item.Change.Print is not null || _printing.RequestId == item.Card.RequestId))
            { return Busy(item.Card.RequestId); }
            if (_leavingTiming is not null) { return Busy(item.Card.RequestId); }
            if (item.Card.Expires <= Now) { return await EndAsync(item, RequestEvent.Expired); }
            if (!approve) { return await EndAsync(item, RequestEvent.Rejected); }
            if (_timingWork is not null) { return Busy(item.Card.RequestId); }
            var context = item.Context;
            try
            {
                var current = await item.Prepare(CancellationToken.None);
                Check(current, context.Target!.Generation, item.LocalAction);
                if (current.Target != item.Change.Target || current.Fingerprint != item.Change.Fingerprint ||
                    current.Risk != item.Change.Risk || current.Title != item.Card.Title || current.Preview != item.Card.Preview ||
                    context.Operator != workspace.Session.Operator) { return await EndAsync(item, RequestEvent.Lapsed); }
                var at = Now;
                if (item.Card.Expires <= at) { return await EndAsync(item, RequestEvent.Expired); }
                var approved = context with { Target = context.Target with { ApprovedAt = at } };
                if (item.LocalAction) { return Complete(item, await SaveLocalAsync(item.Change, approved, CancellationToken.None)); }
                if (UploadBusy(item.Change)) { return await EndAsync(item, RequestEvent.Failed, UploadLimit); }
                var result = await SaveAsync(item.Change, approved, CancellationToken.None);
                if (result.Error?.Code == ControlErrors.Conflict) { return await EndAsync(item, RequestEvent.Lapsed); }
                if (item.Change.Upload is not null && result.Error?.Code == ControlErrors.Blocked)
                { return await EndAsync(item, RequestEvent.Failed, UnresolvedUpload); }
                if (result.Error is { Code: not (ControlErrors.OutcomeUnknown or ControlErrors.Incomplete) }) { return await EndAsync(item, RequestEvent.Failed); }
                return Complete(item, result);
            }
            catch (Exception ex) when (ex is ControlException or TimingBlockedException or SeriesConflictException or DomainValidationException or SeriesFileException)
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

    private async Task<ControlReply> EndAsync(Pending item, RequestEvent transition, string? reason = null)
    {
        var context = item.Context;
        try
        {
            await RecordAsync(context, item.LocalAction, transition, Now, CancellationToken.None, reason);
            return Complete(item, Reply(context.RequestId, new(context.Command!, context.ContentHash, context.Origin.ConnectionId,
                transition, null, FailureReason: reason)));
        }
        catch (SeriesConflictException) { return Complete(item, Conflict(context.RequestId)); }
        catch (SeriesFileException) { return Complete(item, Unknown(context.RequestId)); }
    }

    public async Task ExpireAsync()
    {
        if (!await _admission.WaitAsync(0)) { return; }
        try
        {
            if (_leavingTiming is not null) { return; }
            if (Volatile.Read(ref _paused) == 0) { ForgetOldLookups(); }
            foreach (var item in _pending.Values)
            {
                if (_printing?.RequestId == item.Card.RequestId || _panelWork?.Id == item.Card.RequestId) { continue; }
                if (item.Card.Expires <= Now) { await EndAsync(item, RequestEvent.Expired); }
                else if (item.Context.Target!.Generation != workspace.Session.Generation) { await EndAsync(item, RequestEvent.Lapsed); }
            }
        }
        finally { _admission.Release(); }
    }

    public void StopAccepting() => Volatile.Write(ref _paused, 1);

    public async Task PauseAsync()
    {
        StopAccepting();
        await _admission.WaitAsync();
        try
        {
            if (_deviceWork is { } devices)
            {
                devices.Stop.Cancel();
                _admission.Release();
                await devices.Done.Task;
                await _admission.WaitAsync();
            }
            if (_leavingTiming is { } leaving)
            {
                _admission.Release();
                await leaving.Task;
                await _admission.WaitAsync();
            }
            if (_timingWork is { } timing) { await timing.ReplyAsync(CancellationToken.None); }
            if (_panelWork is { } work)
            {
                _admission.Release();
                await work.Done.Task;
                await _admission.WaitAsync();
            }
            if (_printing is { } print)
            {
                _admission.Release();
                await print.Done.Task;
                await _admission.WaitAsync();
            }
            CancelUploads();
            await CancelLookupsAsync();
            foreach (var item in _pending.Values) { await EndAsync(item, RequestEvent.Lapsed); }
        }
        finally { _admission.Release(); }
    }

    public void Resume() => Volatile.Write(ref _paused, 0);

    public async ValueTask DisposeAsync()
    {
        await PauseAsync().ConfigureAwait(false);
        _admission.Dispose();
    }
}
