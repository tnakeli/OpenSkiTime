using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

internal sealed record PreparedTiming(CommandTarget Target, TimingOperation Operation,
    Func<CommandContext, CancellationToken, Task> Execute);

public sealed partial class ChangeRequests
{
    private sealed record TimingWork(CommandContext Context, PreparedTiming Plan)
    {
        public TaskCompletionSource<ControlReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            _timingWork = work = new(context, plan);
            return new(request.Id);
        }, ct);
        if (work is null) { return reply; }
        reply = Unknown(request.Id);
        try
        {
            reply = await ExecuteTimingAsync(work, ct);
            return reply;
        }
        finally
        {
            work.Completion.TrySetResult(reply);
            _timingWork = null;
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
