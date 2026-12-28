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

    public async Task<bool> OpenRunAsync(StartListRevision list, bool entering, bool followOrder)
    {
        ArgumentNullException.ThrowIfNull(list);
        var timing = VisibleTiming();
        if (entering && timing.IsActive && timing.ListId is not null) { await timing.HoldAllAsync(); }
        var changingRun = timing.ListId != list.Id;
        if (changingRun || !timing.IsActive) { await SelectTimingRunAsync(timing, list.Id); }
        else if (timing.ReadProjection()?.List.Plan.Competition.IntermediateCount !=
            workspace.Session.Series?.Competitions.Single(x => x.Id == list.Plan.CompetitionId).Values.IntermediateCount)
        { await timing.RefreshIntermediateCountAsync(); }
        if (changingRun && timing.IsActive && workspace.Auxiliary is { } auxiliary
            && auxiliary.State(AuxiliaryTimingRole.B) is { IsActive: true, Live: true })
        { QueueLiveBackupRunSwitch(auxiliary, list.Id); }
        if (changingRun && timing.IsActive) { QueueLiveHandRunSwitches(); }
        await timing.FollowStartOrderAsync(followOrder);
        if (entering || changingRun) { await timing.HoldAllAsync(); }
        return changingRun;
    }

    public async Task ReturnAsync()
    {
        var timing = VisibleTiming();
        if (timing.IsActive) { await timing.HoldAllAsync(); }
    }

    // Changing runs while timing is received keeps the device open. A run the running capture cannot continue into (for
    // example one with training times) is still opened; the view then says why nothing is received.
    private async Task SelectTimingRunAsync(TimingWorkspace timing, Guid listId)
    {
        try
        {
            var change = timing.SelectRunAsync(listId);
            var waits = !change.IsCompleted && timing.IsReceivingDeviceMemory;
            if (waits) { WaitingForMemory?.Invoke(true); }
            await change;
            if (waits) { WaitingForMemory?.Invoke(false); }
        }
        // Input the source had received but not delivered keeps the run: stopping to change it anyway would lose its place.
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException && ex.InnerException is not TimingInputUndeliveredException
            && timing is { IsActive: true, Fault: null, Snapshot: { } snapshot } && RaceFlow.OnCourse(snapshot).Count == 0)
        {
            await StopAsync();
            await timing.SelectRunAsync(listId);
        }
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

    public Task FollowStartOrderAsync(bool follow) => VisibleTiming().FollowStartOrderAsync(follow);

    public Task TogglePositionAsync(int channel)
    {
        var timing = VisibleTiming();
        if (channel is < 0 or >= 22) { throw new DomainValidationException("Choose a configured timing position."); }
        if (channel >= 2 && !timing.ActiveCaptureOptions.Any(x => x.Channel(channel) is not null))
        { throw new DomainValidationException($"Configure the channel for intermediate {channel - 1} in Settings, then reconnect timing."); }
        return timing.ExpectAsync(channel, null, !timing.IsHeld(channel));
    }

    public Task ExpectFinishAsync(int bib) => VisibleTiming().ExpectAsync(1, bib);

    public Task ArmAsync(int? start, int? finish) => VisibleTiming().ArmAsync(start, finish);
}
