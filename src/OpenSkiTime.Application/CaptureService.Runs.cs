using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public sealed partial class CaptureService
{
    // Resolve the list before navigation so a missing or obsolete list leaves the current view alone.
    public async Task<StartListRevision> FindRunAsync(Guid competitionId, int run)
    {
        var lists = await workspace.ReadStartListsAsync(competitionId);
        var list = lists.Revisions.Where(x => x.Plan.RunNumber == run).MaxBy(x => x.Revision)
            ?? throw new DomainValidationException("Draw and save this run's start list first.");
        if (list.SourceNeedsRebuild && !list.HasCapture)
        { throw new DomainValidationException("The source start list changed. Recreate this run's start list in Start lists before opening Timing."); }
        return list;
    }

    public Task<bool> OpenRunAsync(StartListRevision list, bool entering, bool followOrder)
        => OpenRunCoreAsync(list, entering, followOrder, fromClient: false, CancellationToken.None);

    public Task<bool> OpenRunFromClientAsync(StartListRevision list, bool entering, bool followOrder, CancellationToken ct = default)
        => OpenRunCoreAsync(list, entering, followOrder, fromClient: true, ct);

    private async Task<bool> OpenRunCoreAsync(StartListRevision list, bool entering, bool followOrder, bool fromClient, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(list);
        var timing = VisibleTiming();
        if (entering && timing.IsActive && timing.ListId is not null) { await timing.HoldAllAsync(ct); }
        var changingRun = timing.ListId != list.Id;
        if (changingRun || !timing.IsActive)
        {
            if (fromClient && !entering && changingRun) { CheckClientLeave(); }
            lock (_clockStatus) { _desiredRun = list.Id; }
            try { await SelectTimingRunAsync(timing, list.Id, fromClient, ct); }
            finally { lock (_clockStatus) { if (_desiredRun == list.Id) { _desiredRun = null; } } }
        }
        else if (timing.ReadProjection()?.List.Plan.Competition.IntermediateCount !=
            workspace.Session.Series?.Competitions.Single(x => x.Id == list.Plan.CompetitionId).Values.IntermediateCount)
        { await timing.RefreshIntermediateCountAsync(ct); }
        if (changingRun && timing.IsActive && workspace.Auxiliary is { } auxiliary
            && auxiliary.State(AuxiliaryTimingRole.B) is { IsActive: true, Live: true })
        { QueueLiveBackupRunSwitch(auxiliary, list.Id); }
        if (changingRun && timing.IsActive) { QueueLiveHandRunSwitches(); }
        await timing.FollowStartOrderAsync(followOrder, CancellationToken.None);
        if (entering || changingRun) { await timing.HoldAllAsync(CancellationToken.None); }
        if (!fromClient && (entering || changingRun)) { await RecordDesktopAsync(new(list.Id, TimingAction.Open)); }
        return changingRun;
    }

    public async Task ReturnAsync()
    {
        var timing = VisibleTiming();
        if (timing.IsActive) { await timing.HoldAllAsync(); }
    }

    // A client's live switch must be atomic. Never turn a refusal (including an obsolete
    // revision or incompatible input) into permission to stop and open the rejected run.
    private async Task SelectTimingRunAsync(TimingWorkspace timing, Guid listId, bool fromClient, CancellationToken ct)
    {
        // A failed restart of A can leave B and the hands protecting the old run. Without
        // a primary session there is no live switch to follow, so drain them before selection.
        var supportingOnly = !timing.IsActive && timing.ListId != listId &&
            (HasLiveClocks || !_backupClockTask.IsCompleted || !_handClockTask.IsCompleted);
        if (fromClient && (timing.IsActive || supportingOnly))
        {
            if (timing.IsReceiving)
            {
                try { await timing.SwitchFromClientAsync(listId, ct); return; }
                catch (DomainValidationException ex)
                { throw new TimingBlockedException(ex.Message + " The active run has been kept. Check Timing before stopping it."); }
            }
            await StopFromClientAsync(ct);
            await timing.SelectRunAsync(listId, ct);
            return;
        }
        if (supportingOnly) { await StopBeforeSelectionAsync(); }
        try
        {
            var change = timing.SelectRunAsync(listId, ct);
            var waits = !change.IsCompleted && timing.IsReceivingDeviceMemory;
            if (waits) { WaitingForMemory?.Invoke(true); }
            await change;
            if (waits) { WaitingForMemory?.Invoke(false); }
        }
        // Input the source had received but not delivered keeps the run: stopping to change it anyway would lose its place.
        catch (Exception ex) when (!fromClient && ex is DomainValidationException or SeriesFileException && ex.InnerException is not TimingInputUndeliveredException
            && timing is { IsActive: true, Fault: null, Snapshot: { } snapshot } && RaceFlow.OnCourse(snapshot).Count == 0)
        {
            await StopBeforeSelectionAsync();
            await timing.SelectRunAsync(listId, ct);
        }
    }

    private async Task StopBeforeSelectionAsync()
    {
        await StopAsync();
        await Task.WhenAll(_backupClockTask, _handClockTask);
        if (HasLiveClocks)
        { throw new SeriesFileException("A clock is still saving input for this run. Check storage before changing runs."); }
    }

    public Task ConfigureActiveRunAsync(Guid listId, TimingRoleConfiguration settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var timing = VisibleTiming();
        CheckRun(timing, listId);
        return ApplyRaceIntermediatesAsync(timing, listId, Primary(settings).Intermediates.Count);
    }

    // The race's intermediate count is not entered anywhere: it is the number of intermediates of the validated primary
    // timing configuration (Settings > Timing devices), saved to the race in the event file each time timing starts for
    // one of its runs, before capture opens, so results, reports and the file on another computer use it. A race that
    // already has timing input keeps its intermediates when fewer are configured, so splits already timed stay in its
    // results. The race is read with its revision, so a concurrent change is a conflict, never overwritten; a failure
    // stops timing from starting and the start is retried. Only the saved series snapshot is updated: unsaved editors stay.
    private async Task<string> ApplyRaceIntermediatesAsync(TimingWorkspace timing, Guid listId, int configured)
    {
        var note = "";
        var competitionId = timing.ReadProjection()?.List.Plan.CompetitionId ?? throw new SeriesConflictException();
        var series = await workspace.ReadAsync();
        var competition = series.Competitions.Single(x => x.Id == competitionId);
        var saved = competition.Values.IntermediateCount;
        if (configured != saved)
        {
            if (configured < saved && (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Any(x => x.HasCapture))
            { note = $" The race keeps {saved} intermediate(s): it has timing already, and fewer are configured in Settings."; }
            else
            {
                CheckRun(timing, listId);
                series = await workspace.SaveCompetitionAsync(competition.Id, competition.Values with { IntermediateCount = configured }, series.Revision, workspace.NewCommand());
                competition = series.Competitions.Single(x => x.Id == competitionId);
            }
        }
        CheckRun(timing, listId);
        // Only adopt this race. Unseen edits in another window must still cause a revision conflict.
        if (workspace.Session.Series?.Id == series.Id) { workspace.Session.AdoptCompetition(competition); }
        CompetitionUpdated?.Invoke(competition);
        if (timing.ReadProjection()?.List.Plan.Competition.IntermediateCount != competition.Values.IntermediateCount)
        { await timing.RefreshIntermediateCountAsync(); }
        return note;
    }

    private Task RecordDesktopAsync(TimingOperation operation)
        => workspace.RecordTimingOperationAsync(workspace.NewCommand(), operation, RequestEvent.Committed);

    public async Task FollowStartOrderAsync(bool follow)
    {
        var timing = VisibleTiming();
        var list = timing.ListId;
        await timing.FollowStartOrderAsync(follow);
        if (list is { } id) { await RecordDesktopAsync(new(id, TimingAction.Follow, Enabled: follow)); }
    }

    public async Task TogglePositionAsync(int channel)
    {
        var timing = VisibleTiming();
        if (channel is < 0 or >= 22) { throw new DomainValidationException("Choose a configured timing position."); }
        if (channel >= 2 && !timing.ActiveCaptureOptions.Any(x => x.Channel(channel) is not null))
        { throw new DomainValidationException($"Configure the channel for intermediate {channel - 1} in Settings, then reconnect timing."); }
        var list = timing.ListId;
        var hold = !timing.IsHeld(channel);
        await timing.ExpectAsync(channel, null, hold);
        await RecordDesktopAsync(new(list!.Value, hold ? TimingAction.Hold : TimingAction.Resume, Position: channel));
    }

    public async Task ExpectFinishAsync(int bib)
    {
        var timing = VisibleTiming();
        var list = timing.ListId;
        await timing.ExpectAsync(1, bib);
        await RecordDesktopAsync(new(list!.Value, TimingAction.Expect, Position: 1, Bib: bib));
    }

    public async Task ArmAsync(int? start, int? finish, int? position = null)
    {
        var timing = VisibleTiming();
        var list = timing.ListId ?? throw new DomainValidationException("Choose a timing run first.");
        await timing.ArmAsync(start, finish);
        await RecordDesktopAsync(new(list, position is null ? TimingAction.Clear : TimingAction.Expect,
            Position: position, Bib: position == 0 ? start : finish));
    }
}
