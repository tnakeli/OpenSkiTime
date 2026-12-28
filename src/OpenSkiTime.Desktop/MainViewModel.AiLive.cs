using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private async Task LiveFromClientAsync(LiveWork work, CommandContext context, CancellationToken ct) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!await _liveControlGate.WaitAsync(0, ct))
            { throw new ControlException(ControlErrors.Blocked, "Another Live action is in progress."); }
            try
            {
                void Check()
                {
                    if (_liveDisposed || context.Target is not { } target || target.Generation != workspace.Session.Generation ||
                        target.SeriesId != workspace.Session.Series?.Id || _changingSeriesFile || _announcementDialog is not null)
                    { throw new SeriesConflictException(); }
                }
                Check();
                if (work.Instruction is not { } instruction)
                {
                    await OpenLiveFromClientAsync(work.Competition, ct);
                    Check();
                    return;
                }
                if (_livePanel is not { IsConnected: true } panel || _liveGeneration != workspace.Session.Generation ||
                    LiveCompetitionId != work.Competition || panel.State.Review != instruction.Expected)
                { throw new SeriesConflictException(); }

                CompetitionDetails? race = null;
                LivePreDraw? entries = null;
                var refresh = instruction.Action is LiveAction.Start or LiveAction.Refresh;
                if (instruction.Action == LiveAction.Entries || refresh && instruction.Expected.PreDraw)
                {
                    if (_preDrawCompetition is not { } before || before.Id != work.Competition) { throw new SeriesConflictException(); }
                    (race, entries) = await ReadPreDrawAsync(before, instruction.Entries ?? instruction.Expected.Entries, requirePreDraw: true);
                }
                else if (refresh)
                {
                    if (TimingCompetition?.Id != work.Competition) { throw new SeriesConflictException(); }
                    await BuildLiveSnapshotAsync();
                    Check();
                    var state = await panel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.State, work.Competition,
                        _liveSnapshot, LedgerPipe: _liveLedger?.Name), ct);
                    if (state.Review != instruction.Expected) { throw new SeriesConflictException(); }
                }
                if (work.Announcement is not null && !HasLiveAnnouncementSession(work.Competition))
                { throw new ControlException(ControlErrors.Blocked, "Start a Live session that supports announcements for this race."); }
                Check();
                var result = await panel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, work.Competition,
                    PreDraw: entries, Instruction: instruction,
                    DetachThrough: instruction.Action == LiveAction.DetachFis ? _liveVersion : null), ct);
                Check();
                if (_livePanel != panel || result.ReviewChanged || LiveCompetitionId != work.Competition)
                { throw new SeriesConflictException(); }
                if (result.Error.Length != 0)
                { throw new ControlException(ControlErrors.Blocked, "Check the selected race, settings and channel in Live."); }
                if (race is not null && entries is not null) { AdoptPreDraw(race, entries, offer: false); }
                ApplyLivePanelState(result);
                if (work.Announcement is { } announcement)
                {
                    if (!HasLiveAnnouncementSession(work.Competition)) { throw new SeriesConflictException(); }
                    await SaveAndOfferAnnouncementsAsync(work.Competition, announcement with
                    { At = context.Target!.ApprovedAt ?? context.At, Operator = context.Operator }, context);
                }
                if (work.Commit is { } commit)
                {
                    if (instruction.Action == LiveAction.DetachFis)
                    {
                        // Only the owning window may lend its shared handle to this edit. The
                        // exclusive lease still refuses a second panel in another window.
                        _liveDestination?.Dispose();
                        _liveDestination = null;
                        try { await Task.Run(() => commit(context, ct), ct); }
                        finally
                        {
                            if (workspace.Session.Generation == context.Target!.Generation && _livePanel == panel)
                            { _liveDestination = LiveDestinationGuard.Publish(workspace, work.Competition); }
                        }
                    }
                    else { await Task.Run(() => commit(context, ct), ct); }
                }
            }
            catch (Exception ex) when (ex is LiveValidationException or TimeZoneNotFoundException or InvalidTimeZoneException)
            { throw new ControlException(ControlErrors.Blocked, "Check the race, clock and channel settings in the Live panel."); }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or UnauthorizedAccessException)
            { throw new IOException("The Live panel did not confirm the action.", ex); }
            finally
            {
                if (_livePanel?.IsConnected != true) { ReleaseLiveDestination(); }
                _liveControlGate.Release();
            }
        });

    private async Task OpenLiveFromClientAsync(Guid competition, CancellationToken ct)
    {
        if (_livePanel is { IsConnected: true } && LiveCompetitionId is { } current && current != competition &&
            (_livePanel.State.Review is not { } review || review.Local.Publishing || review.Cloud.Publishing || review.Fis.Publishing))
        { throw new SeriesConflictException(); }
        var generation = workspace.Session.Generation;
        var view = await Task.Run(() => workspace.ReadOverviewAsync(ct: ct), ct);
        var race = view.Series.Competitions.SingleOrDefault(x => x.Id == competition) ?? throw new SeriesConflictException();
        if (generation != workspace.Session.Generation) { throw new SeriesConflictException(); }
        if (TimingCompetition?.Id == competition && _timingList is not null && workspace.Timing?.Snapshot is not null)
        { await BuildLiveSnapshotAsync(); }
        else
        {
            if (view.Runs.Any(x => x.CompetitionId == competition && x.Number == 1))
            { throw new ControlException(ControlErrors.Blocked, "Open the saved run in Timing before opening Live."); }
            await BuildPreDrawAsync(race, _preDrawCompetition?.Id == competition && _publishEntries);
        }
        await EnsureLivePanelAsync();
        if (generation != workspace.Session.Generation || _livePanel?.SeriesId != view.Series.Id)
        { throw new SeriesConflictException(); }
        var response = await _livePanel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, competition,
            _liveSnapshot, PreDraw: _livePreDraw, LedgerPipe: _liveLedger?.Name), ct);
        if (response.Review?.Competition != competition) { throw new SeriesConflictException(); }
        ApplyLivePanelState(response);
    }
}
