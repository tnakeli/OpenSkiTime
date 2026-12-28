namespace OpenSkiTime.Application;

public sealed partial class CaptureService
{
    // Reject a request that cannot be approved before showing a card. Repeat the check at the writer before stopping.
    public void CheckClientLeave()
    {
        if (workspace.Session.TimingVisible && OnCourse != 0)
        { throw new TimingBlockedException("Competitors are on course. Only the operator can leave Timing in OpenSkiTime."); }
        if (!workspace.Session.TimingVisible && !workspace.CanSwitchFileFromClient ||
            workspace.Timing is { IsStopping: true } or { Fault: not null } ||
            workspace.Auxiliary is { } support && Enum.GetValues<AuxiliaryTimingRole>()
                .Any(role => support.State(role) is { Fault: not null } or { IsActive: true, Live: false }))
        { throw new TimingBlockedException("Timing needs attention. Finish device reads or retry storage before leaving Timing."); }
    }

    /// <summary>For stop, restart, navigation and file changes. The operator's Stop and Retry remain available while this waits.</summary>
    public async Task StopFromClientAsync(CancellationToken ct = default)
    {
        CheckClientLeave();
        var timing = VisibleTiming();
        var support = workspace.Auxiliary;
        var stopping = false;
        try
        {
            await timing.StopFromClientAsync(() =>
            {
                if (!ReferenceEquals(workspace.Timing, timing) || !workspace.Session.TimingVisible)
                { throw new SeriesConflictException(); }
                CheckClientLeave();
                stopping = true;
                RequestAuxiliaryStops();
            }, ct);
        }
        finally
        {
            if (stopping && ReferenceEquals(workspace.Auxiliary, support) && !timing.IsReceiving)
            {
                StopBackupClock();
                StopHandClocks();
            }
        }
        await Task.WhenAll(_backupClockTask, _handClockTask);
        if (!ReferenceEquals(workspace.Timing, timing) || timing.IsActive || !workspace.Session.TimingVisible)
        { throw new SeriesConflictException(); }
        CheckClientLeave();
        if (support?.IsActive == true)
        { throw new TimingBlockedException("Supporting clocks are still saving input. Check storage before leaving Timing."); }
    }
}
