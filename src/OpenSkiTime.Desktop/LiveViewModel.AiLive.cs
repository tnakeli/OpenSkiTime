using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

public sealed partial class LiveViewModel(DesktopViewModels views, SeriesWorkspace workspace) : WorkspaceViewModel(views), IDisposable
{
    internal async Task LiveFromClientAsync(LiveWork work, CommandContext context, CancellationToken ct) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!await _liveControlGate.WaitAsync(0, ct))
            { throw new ControlException(ControlErrors.Blocked, "Another Live action is in progress."); }
            try
            {
                void Check()
                {
                    if (_liveDisposed || context.Target is not { } target || target.Generation != workspace.Session.Generation ||
                        target.SeriesId != workspace.Session.Series?.Id || Views.Window._changingSeriesFile || _announcementDialog is not null)
                    { throw new SeriesConflictException(); }
                }
                Check();
                if (work.Instruction is not { } instruction)
                {
                    _stagingLive = true;
                    await OpenLiveFromClientAsync(work.Competition, Check, ct);
                    return;
                }
                if (_livePanel is not { IsConnected: true } panel || _liveGeneration != workspace.Session.Generation ||
                    LiveCompetitionId != work.Competition || panel.State.Review != instruction.Expected)
                { throw new SeriesConflictException(); }

                CompetitionDetails? race = null;
                LivePreDraw? entries = null;
                LiveProjection? projection = null;
                var refresh = instruction.Action is LiveAction.Start or LiveAction.Refresh;
                _stagingLive = refresh || instruction.Action == LiveAction.Entries;
                if (instruction.Action == LiveAction.Entries || refresh && instruction.Expected.PreDraw)
                {
                    if (_preDrawCompetition is not { } before || before.Id != work.Competition) { throw new SeriesConflictException(); }
                    (race, entries) = await ReadPreDrawAsync(before, instruction.Entries ?? instruction.Expected.Entries, requirePreDraw: true);
                }
                else if (refresh)
                {
                    if (Views.Timing.TimingCompetition is not { } timed || timed.Id != work.Competition) { throw new SeriesConflictException(); }
                    projection = await ReadLiveSnapshotAsync(timed, instruction.Expected.TimeZone);
                }
                if (work.Announcement is not null && !HasLiveAnnouncementSession(work.Competition))
                { throw new ControlException(ControlErrors.Blocked, "Start a Live session that supports announcements for this race."); }
                Check();
                var result = await panel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Reviewed, work.Competition,
                    Snapshot: projection?.State, PreDraw: entries, Instruction: instruction,
                    DetachThrough: instruction.Action == LiveAction.DetachFis ? _liveVersion : null), ct);
                // A file dialog may be waiting for this request to finish. A confirmed side effect
                // must still be recorded, even if the operator has just asked to leave this file.
                if (result.ReviewChanged) { throw new SeriesConflictException(); }
                if (_livePanel != panel || _liveGeneration != workspace.Session.Generation || LiveCompetitionId != work.Competition)
                { throw new IOException("The Live panel changed during the request."); }
                if (result.Error.Length != 0)
                { throw new ControlException(ControlErrors.Blocked, "Check the selected race, settings and channel in Live."); }
                if (refresh) { LiveTimeZone = instruction.Expected.TimeZone; }
                if (projection is not null) { AdoptLiveSnapshot(work.Competition, projection); }
                if (race is not null && entries is not null) { AdoptPreDraw(race, entries, offer: false); }
                ApplyLivePanelState(result);
                if (work.Announcement is not null || work.Commit is not null) { Check(); }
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
                _stagingLive = false;
                if (_livePanel?.IsConnected != true) { ReleaseLiveDestination(); }
                _liveControlGate.Release();
            }
        });

    private async Task OpenLiveFromClientAsync(Guid competition, Action check, CancellationToken ct)
    {
        if (_livePanel is not null && _liveGeneration != workspace.Session.Generation)
        {
            await EndPanelAsync();
            check();
        }
        if (_livePanel is { IsConnected: true } && LiveCompetitionId is { } current && current != competition &&
            (_livePanel.State.Review is not { } review || review.Local.Publishing || review.Cloud.Publishing || review.Fis.Publishing))
        { throw new SeriesConflictException(); }
        var view = await Task.Run(() => workspace.ReadOverviewAsync(ct: ct), ct);
        var race = view.Series.Competitions.SingleOrDefault(x => x.Id == competition) ?? throw new SeriesConflictException();
        check();
        if (view.Runs.Any(x => x.CompetitionId == competition && x.Number == 1) &&
            (Views.Timing.TimingCompetition?.Id != competition || Views.Timing._timingList is null || workspace.Timing?.Snapshot is null))
        { throw new ControlException(ControlErrors.Blocked, "Open the saved run in Timing before opening Live."); }
        // Keep the previous destination and projection until the panel has checked its actual
        // channels under the same gate as an operator Start. No background Offer may switch early.
        await WithLiveDestinationAsync(competition, async () =>
        {
            LiveProjection? projection = null;
            LivePreDraw? entries = null;
            if (Views.Timing.TimingCompetition is { } timed && timed.Id == competition && Views.Timing._timingList is not null && workspace.Timing?.Snapshot is not null)
            { projection = await ReadLiveSnapshotAsync(timed, LiveTimeZone); }
            else
            {
                (race, entries) = await ReadPreDrawAsync(race, EntriesVisible(competition), requirePreDraw: true);
            }
            check();
            EnsureLiveLedger();
            await EnsureLivePanelAsync(offer: false);
            check();
            if (_livePanel?.SeriesId != view.Series.Id) { throw new SeriesConflictException(); }
            var response = await _livePanel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Activate, competition,
                projection?.State, PreDraw: entries, LedgerPipe: _liveLedger?.Name), ct);
            if (response.ReviewChanged) { throw new SeriesConflictException(); }
            if (_liveGeneration != workspace.Session.Generation || response.Review?.Competition != competition)
            { throw new IOException("The Live panel did not confirm the selected competition."); }
            if (projection is not null) { AdoptLiveSnapshot(competition, projection); }
            else { AdoptPreDraw(race, entries!, offer: true); }
            ApplyLivePanelState(response);
        });
    }

    partial void OnLiveCloudEndpointChanged(string value) => Views.Settings.RefreshLivePublisherKeyStatus();
}
