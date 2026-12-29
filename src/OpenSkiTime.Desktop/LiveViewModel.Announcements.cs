using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

public sealed partial class LiveViewModel
{
    [ObservableProperty] private bool _canManageAnnouncements;
    // Shown beside Live timing… while the control panel is open; without live it would only cost width in a narrow window.
    [ObservableProperty] private bool _showAnnouncementsButton;
    [ObservableProperty] private bool _canManageSelectedCompetitionAnnouncements;
    [ObservableProperty] private string _announcementServerNotice = "";
    [ObservableProperty] private bool _hasFisAnnouncementSession;

    internal void UpdateSelectedCompetitionAnnouncementAvailability()
        => CanManageSelectedCompetitionAnnouncements = Views.Competitions.SelectedCompetition is { } race && HasLiveAnnouncementSession(race.Id);

    private bool HasLiveAnnouncementSession(Guid id) => LivePanel?.IsConnected == true
        && LiveCompetitionId == id && (Views.Timing.TimingCompetition?.Id == id && _liveSnapshot is not null || PreDrawCompetition?.Id == id && _livePreDraw is not null)
        && (HasPostDrawFisAnnouncementSession(id) || LiveChannels.Any(channel => channel.IsStandalone && channel.HasAnnouncementSession));

    private bool HasPostDrawFisAnnouncementSession(Guid id) => LivePanel?.IsConnected == true
        && LiveCompetitionId == id && Views.Timing.TimingCompetition?.Id == id && _liveSnapshot is not null
        && LiveChannels.Any(channel => channel.IsFis && channel.HasAnnouncementSession);

    private void UpdateAnnouncementAvailability()
    {
        CanManageAnnouncements = Views.Timing.TimingCompetition is { } race && HasLiveAnnouncementSession(race.Id);
        ShowAnnouncementsButton = LivePanel?.IsConnected == true;
        HasFisAnnouncementSession = Views.Timing.TimingCompetition is { } timing && HasPostDrawFisAnnouncementSession(timing.Id);
        UpdateSelectedCompetitionAnnouncementAvailability();
        AnnouncementServerNotice = LiveCompetitionId is { } id && HasLiveAnnouncementSession(id)
            ? string.Join("\n", LiveChannels.Where(channel => channel.HasAnnouncementSession && channel.AnnouncementsSupported == false)
                .Select(channel => $"{channel.Label} server does not support announcements. Update the server to publish them."))
            : "";
    }

    private int _panelAnnouncementRequests;
    private AnnouncementDialog? _announcementDialog;

    // The control panel counts its Announcements… presses; a restarted panel counts from zero again.
    internal void HandlePanelAnnouncementRequests(int requests)
    {
        var opened = requests > _panelAnnouncementRequests;
        _panelAnnouncementRequests = requests;
        if (!opened) { return; }
        if (PanelAnnouncementCompetition() is not null) { _ = DesktopFailures.ObserveAsync(OpenAnnouncementsAsync(PanelAnnouncementCompetition, activate: true)); }
        // The status bar, not LiveTimingError: the panel's own error replaces that on every status line.
        else { Views.Window.SetStatus("Start Local, Cloud or post-draw FIS live timing for this competition to manage announcements.", error: true); }
    }

    // The panel shows the competition it publishes, whatever is selected in the desktop: before the draw the published
    // competition, after it the competition open in Timing.
    private Guid? PanelAnnouncementCompetition()
        => LiveCompetitionId is { } id && (PreDrawCompetition?.Id == id || Views.Timing.TimingCompetition?.Id == id) && HasLiveAnnouncementSession(id) ? id : null;

    [RelayCommand]
    private Task OpenAnnouncementsAsync() => OpenAnnouncementsAsync(() => Views.Timing.TimingCompetition?.Id);

    [RelayCommand]
    private Task OpenCompetitionAnnouncementsAsync() => OpenAnnouncementsAsync(() => Views.Competitions.SelectedCompetition?.Id);

    // target names the competition the command acts on; it is read again after the announcement history is loaded, so a
    // selection or live change meanwhile opens nothing.
    private async Task OpenAnnouncementsAsync(Func<Guid?> target, bool activate = false)
    {
        var race = target();
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner }
            || race is not { } id || !HasLiveAnnouncementSession(id)) { return; }
        if (_announcementDialog is { } open) { open.Activate(); return; }

        await RunLiveControlAsync(async () =>
        {
            bool CanOpen() => HasLiveAnnouncementSession(id) && target() == id;

            if (!CanOpen()) { return; }
            // SQLite operations can wait for another writer. Keep the desktop dispatcher free.
            var active = await Task.Run(() => workspace.ReadAnnouncementsAsync(id));
            if (CanOpen() && _announcementDialog is null)
            {
                // Opened from the control panel: bring OpenSkiTime forward so the dialog is not hidden behind the panel.
                if (activate) { owner.Activate(); }
                var dialog = new AnnouncementDialog(this, id, active);
                _announcementDialog = dialog;
                dialog.Closed += (_, _) => { if (ReferenceEquals(_announcementDialog, dialog)) { _announcementDialog = null; } };
                _ = DesktopFailures.ObserveAsync(dialog.ShowDialog(owner));
            }
        });
    }

    internal async Task<CompetitionAnnouncement[]> ChangeLiveAnnouncementsAsync(Guid id, AnnouncementChange change)
    {
        await _liveControlGate.WaitAsync();
        try
        {
            if (!HasLiveAnnouncementSession(id))
            { throw new SeriesFileException("Start live timing for this competition to manage announcements."); }
            return await SaveAndOfferAnnouncementsAsync(id, change, Views.Timing.Command() with { Operator = change.Operator });
        }
        finally { _liveControlGate.Release(); }
    }

    private async Task<CompetitionAnnouncement[]> SaveAndOfferAnnouncementsAsync(Guid id, AnnouncementChange change, CommandContext context)
    {
        var active = await Task.Run(() => workspace.ChangeAnnouncementsAsync(id, change, context));
        // PollLiveTiming can advance results while the database commits. Offer the newest projection.
        if (!LiveDisposed && LiveCompetitionId == id && Views.Timing.TimingCompetition?.Id == id && _liveSnapshot is { } latest)
        {
            _liveSnapshot = latest with
            {
                Version = ++_liveVersion, UpdatedAt = Views.Window.Clock.GetUtcNow(), Announcements = ToLiveAnnouncements(active)
            };
            LivePanel?.Offer(id, _liveSnapshot);
        }
        if (!LiveDisposed && LiveCompetitionId == id && _livePreDraw is { } preDraw)
        {
            _livePreDraw = preDraw with
            {
                Version = ++_liveVersion, UpdatedAt = Views.Window.Clock.GetUtcNow(), Announcements = ToLiveAnnouncements(active)
            };
            LivePanel?.OfferPreDraw(id, _livePreDraw, _liveLedger!.Name);
        }
        return active;
    }

    private static LiveAnnouncement[]? ToLiveAnnouncements(CompetitionAnnouncement[] active)
        => active.Length == 0 ? null : active.Select(a => new LiveAnnouncement(a.Id, a.Text, a.PostedAt)).ToArray();
}
