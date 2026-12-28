using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>A capture safeguard that an approval cannot override.</summary>
public sealed class TimingBlockedException(string message) : Exception(message);

public sealed record TimingTarget(Guid ListId, long RunSelection, long AuditVersion, long PositionVersion, bool Active,
    int Observations, long SeriesRevision, int? SupportingSessions = null, int? SupportingPackets = null);

public sealed partial class TimingWorkspace
{
    private long _positionVersion;
    public long PositionVersion => Interlocked.Read(ref _positionVersion);
    public bool FollowsOrder => _followOrder;

    // A client may stop waiting on a storage failure. The writer still owns an uncertain
    // transaction and must reconcile it on Retry before routing any later packets.
    public Task StorageFailure => Volatile.Read(ref _failed).Task;

    private void PositionChanged()
    {
        Interlocked.Increment(ref _positionVersion);
        Changes?.Publish(SessionScope.Timing);
    }

    public void CheckTarget(TimingTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var snapshot = ReadSnapshot(out var version);
        if (snapshot?.ListId != target.ListId || snapshot.AuditVersion != target.AuditVersion ||
            target.RunSelection != version || target.PositionVersion != PositionVersion || IsActive != target.Active ||
            target.Observations != snapshot.Observations.Count)
        { throw new SeriesConflictException(); }
    }

    private void CheckCorrection(CommandContext context)
    {
        if (context.Timing is not { } target) { return; }
        CheckTarget(target);
        if (Pending != 0 || IsStopping || Fault is not null) { throw new SeriesConflictException(); }
    }

    private static void RefuseUnchanged(CommandContext? context)
    {
        if (context?.Timing is not null) { throw new DomainValidationException("The selected timing value is already in effect."); }
    }

    public async Task SetPositionFromClientAsync(TimingOperation operation, TimingTarget target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _state.WaitAsync(ct);
        try
        {
            CheckTarget(target);
            if (operation.ListId != target.ListId || !IsReceiving || Fault is not null)
            { throw new TimingBlockedException("Start receiving on this run first."); }
            switch (operation.Action)
            {
                case TimingAction.Follow when operation.Enabled is { } enabled:
                    SetFollowOrder(enabled);
                    break;
                case TimingAction.Clear:
                    _expected[0] = _expected[1] = 0;
                    PositionChanged();
                    break;
                case TimingAction.Hold or TimingAction.Resume or TimingAction.Expect when operation.Position is { } channel:
                    if (channel >= 2 && !ActiveCaptureOptions.Any(x => x.Channel(channel) is not null))
                    { throw new DomainValidationException("Configure the intermediate channel and reconnect first."); }
                    SetPosition(channel, operation.Bib, operation.Action == TimingAction.Hold, operation.Action == TimingAction.Expect);
                    break;
                default: throw new DomainValidationException("Choose a timing position action.");
            }
        }
        finally { _state.Release(); }
    }

    private sealed record ClientBoundary(long Version, Task? Writer, Task Failed, Func<Task> Begin, RunChange? Change,
        CancellationToken Token)
    {
        public TaskCompletionSource<Task> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Decide after earlier input and automatic assignments. Only the operator can stop with racers on course.</summary>
    public Task StopFromClientAsync(CancellationToken ct = default)
        => StopFromClientAsync(null, ct);

    internal Task StopFromClientAsync(Action? stopSupportingClocks, CancellationToken ct)
        => AtClientBoundaryAsync(() =>
        {
            stopSupportingClocks?.Invoke();
            // A source can deliver a final packet while cancelling. Preserve it without arming a new starter after the cutoff.
            if (IsActive) { Array.Fill(_held, true); Array.Clear(_expected); }
            return StopAsync();
        }, ct);

    // Begin must initiate the stop synchronously. Its drain is awaited by the caller, never by the writer itself.
    internal Task AtClientBoundaryAsync(Func<Task> begin, CancellationToken ct)
        => AtClientBoundaryAsync(begin, null, ct);

    internal Task SwitchFromClientAsync(Guid listId, CancellationToken ct)
        => AtClientBoundaryAsync(() => Task.CompletedTask, new(listId, NewSignal()), ct);

    private async Task AtClientBoundaryAsync(Func<Task> begin, RunChange? change, CancellationToken ct)
    {
        ReadSnapshot(out var version);
        var boundary = new ClientBoundary(version, _writer, _failed.Task, begin, change, ct);
        if (Fault is not null || IsStopping) { throw Unavailable(); }
        var queue = _queue;
        var writer = boundary.Writer;
        if (writer is null)
        {
            if (change is not null) { throw new SeriesConflictException(); }
            await DecideBoundaryAsync(boundary, changingRun: false);
        }
        else
        {
            if (IsReceiving)
            {
                var reader = _readCancellation ?? throw new SeriesConflictException();
                try
                {
                    using var delivery = CancellationTokenSource.CreateLinkedTokenSource(ct, reader.Token);
                    await DeliverReceivedAsync(_sources, delivery.Token);
                }
                catch (ObjectDisposedException) when (reader != _readCancellation || IsStopping || !IsActive)
                { throw new SeriesConflictException(); }
                catch (SeriesFileException)
                { throw new TimingBlockedException("The device has not delivered all received input. Check the source in Settings."); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SeriesConflictException(); }
            }
            if (queue != _queue || writer != _writer) { throw new SeriesConflictException(); }
            if (boundary.Failed.IsCompleted || IsStopping) { throw Unavailable(); }
            // A completed source can still have an entire queue ahead of us. Its writer drains and closes the sessions.
            if (!queue!.Writer.TryWrite(new(Boundary: boundary)))
            {
                if (change is not null) { throw new TimingBlockedException("The capture queue is full or the source has stopped. Check Timing."); }
                if (_producer is { IsCompleted: false } && !queue.Reader.Completion.IsCompleted)
                { throw new TimingBlockedException("Timing input is still being saved. Wait for the queue to drain."); }
                await Task.WhenAny(writer, boundary.Failed).WaitAsync(ct);
                if (!writer.IsCompletedSuccessfully || boundary.Failed.IsCompleted) { throw Unavailable(); }
                if (writer != _writer) { throw new SeriesConflictException(); }
                await DecideBoundaryAsync(boundary, changingRun: false);
            }
            else
            {
                await Task.WhenAny(boundary.Decision.Task, writer, boundary.Failed).WaitAsync(ct);
                if (!boundary.Decision.Task.IsCompleted) { throw Unavailable(); }
            }
        }
        await boundary.Decision.Task.Unwrap();
    }

    private async Task DecideBoundaryAsync(ClientBoundary boundary, bool changingRun)
    {
        // The writer must keep processing later packets if this particular caller disconnects.
        await _state.WaitAsync();
        try
        {
            boundary.Token.ThrowIfCancellationRequested();
            if (boundary.Version != _runSelectionVersion || boundary.Writer != _writer) { throw new SeriesConflictException(); }
            if (boundary.Failed.IsCompleted || IsStopping || Fault is not null) { throw Unavailable(); }
            if (changingRun || _decoders.HasPendingInput || Pending != 0)
            { throw new TimingBlockedException("Timing is processing input or changing runs. Wait for it to finish."); }
            if (_snapshot is { } snapshot && RaceFlow.OnCourse(snapshot).Count > 0)
            { throw new TimingBlockedException("Competitors are on course. Only the operator can stop capture in OpenSkiTime."); }
            boundary.Decision.TrySetResult(boundary.Change?.Completion.Task ?? boundary.Begin());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { boundary.Decision.TrySetException(ex); }
        finally { _state.Release(); }
    }

    private static TimingBlockedException Unavailable() =>
        new("Timing is stopping or input could not be saved. Check storage and retry before leaving Timing.");
}
