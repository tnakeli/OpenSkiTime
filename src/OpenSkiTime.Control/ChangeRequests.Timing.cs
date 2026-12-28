using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

internal sealed record PreparedTiming(CommandTarget Target, TimingOperation Operation,
    Func<CommandContext, CancellationToken, Task> Execute);

public sealed partial class ChangeRequests
{
    private sealed record TimingWork(CommandContext Context, PreparedTiming Plan, Task? StorageFailure)
    {
        public TaskCompletionSource<ControlReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ControlReply> ReplyAsync(CancellationToken ct)
        {
            if (StorageFailure is null) { return await Completion.Task; }
            // After a switch was dispatched the commit can already be durable. Do not cancel its
            // reconciliation, keep the desktop and supporting clocks following it through Retry.
            await Task.WhenAny(Completion.Task, StorageFailure).WaitAsync(ct);
            return Completion.Task.IsCompleted ? await Completion.Task : Unknown(Context.RequestId);
        }
    }

    private volatile TimingWork? _timingWork;

    // Claim the ID under admission, then release admission for the device barrier. Storage retry has to be
    // possible while a run change awaits its durable boundary. No other client command may replace this opening.
    internal async Task<ControlReply> SubmitTimingAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<PreparedTiming>> prepare, CancellationToken ct)
    {
        TimingWork? work = null;
        var reply = await AdmitAsync(client, request, localAction: false, async (attempt, generation) =>
        {
            var plan = await prepare(ct);
            if (plan.Target.Generation != generation || generation != workspace.Session.Generation ||
                plan.Target.SeriesId != workspace.Session.Series?.Id || plan.Target.ApprovedAt is not null)
            { throw new SeriesConflictException(); }
            if (Volatile.Read(ref _paused) != 0) { return Busy(request.Id); }
            var context = attempt with { Target = plan.Target };
            await workspace.RecordTimingOperationAsync(context, plan.Operation, RequestEvent.StepDone, ct);
            var failure = plan.Operation.Action == TimingAction.Open && workspace.Timing is { IsActive: true } timing
                ? timing.StorageFailure : null;
            _timingWork = work = new(context, plan, failure);
            return new(request.Id);
        }, ct);
        if (work is null) { return reply; }
        _ = FinishTimingAsync(work, ct);
        return await work.ReplyAsync(ct);
    }

    private async Task FinishTimingAsync(TimingWork work, CancellationToken ct)
    {
        var reply = Unknown(work.Context.RequestId);
        try
        {
            reply = await ExecuteTimingAsync(work, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* The durable claim prevents a second execution. */ }
        finally
        {
            _timingWork = null;
            work.Completion.TrySetResult(reply);
        }
    }

    private async Task<ControlReply> ExecuteTimingAsync(TimingWork work, CancellationToken ct)
    {
        var context = work.Context;
        var id = context.RequestId;
        ControlReply? refusal = null;
        try { await work.Plan.Execute(context, ct); }
        catch (SeriesConflictException) { refusal = Conflict(id); }
        catch (ControlException ex) { refusal = Error(id, ex.Code, ex.Message); }
        catch (TimingBlockedException ex) { refusal = Error(id, ControlErrors.Blocked, ex.Message); }
        catch (DomainValidationException ex) { refusal = Error(id, ControlErrors.Invalid, ex.Message); }
        catch (Exception ex) when (ex is SeriesFileException or IOException or UnauthorizedAccessException or OperationCanceledException)
        { return Unknown(id); }
        try
        {
            var outcome = refusal is null ? RequestEvent.Committed : RequestEvent.Failed;
            await workspace.RecordTimingOperationAsync(context, work.Plan.Operation, outcome, CancellationToken.None);
            return refusal ?? await RecoverAsync(context) ?? Unknown(id);
        }
        catch (Exception ex) when (ex is SeriesFileException or SeriesConflictException) { return Unknown(id); }
    }
}
