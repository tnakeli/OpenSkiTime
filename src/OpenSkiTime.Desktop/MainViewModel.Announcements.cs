using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    [ObservableProperty] private bool _canManageAnnouncements;
    [ObservableProperty] private bool _canManageSelectedCompetitionAnnouncements;
    [ObservableProperty] private string _announcementServerNotice = "";
    [ObservableProperty] private bool _hasFisAnnouncementSession;

    private void UpdateSelectedCompetitionAnnouncementAvailability()
        => CanManageSelectedCompetitionAnnouncements = SelectedCompetition is { } race && HasLiveAnnouncementSession(race.Id);

    private bool HasLiveAnnouncementSession(Guid id) => _livePanel?.IsConnected == true
        && _liveCompetitionId == id && (TimingCompetition?.Id == id && _liveSnapshot is not null || _preDrawCompetition?.Id == id && _livePreDraw is not null)
        && (HasPostDrawFisAnnouncementSession(id) || LiveChannels.Any(channel => channel.IsStandalone && channel.HasAnnouncementSession));

    private bool HasPostDrawFisAnnouncementSession(Guid id) => _livePanel?.IsConnected == true
        && _liveCompetitionId == id && TimingCompetition?.Id == id && _liveSnapshot is not null
        && LiveChannels.Any(channel => channel.IsFis && channel.HasAnnouncementSession);

    private void UpdateAnnouncementAvailability()
    {
        CanManageAnnouncements = TimingCompetition is { } race && HasLiveAnnouncementSession(race.Id);
        HasFisAnnouncementSession = TimingCompetition is { } timing && HasPostDrawFisAnnouncementSession(timing.Id);
        UpdateSelectedCompetitionAnnouncementAvailability();
        AnnouncementServerNotice = _liveCompetitionId is { } id && HasLiveAnnouncementSession(id)
            ? string.Join("\n", LiveChannels.Where(channel => channel.HasAnnouncementSession && channel.AnnouncementsSupported == false)
                .Select(channel => $"{channel.Label} server does not support announcements. Update the server to publish them."))
            : "";
    }

    [RelayCommand]
    private Task OpenAnnouncementsAsync() => OpenAnnouncementsAsync(competitionSelection: false);

    [RelayCommand]
    private Task OpenCompetitionAnnouncementsAsync() => OpenAnnouncementsAsync(competitionSelection: true);

    private async Task OpenAnnouncementsAsync(bool competitionSelection)
    {
        var race = competitionSelection ? SelectedCompetition : TimingCompetition;
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner }
            || race is null || !HasLiveAnnouncementSession(race.Id)) { return; }

        await RunLiveControlAsync(async () =>
        {
            bool CanOpen() => HasLiveAnnouncementSession(race.Id)
                && (competitionSelection ? SelectedCompetition : TimingCompetition)?.Id == race.Id;

            if (!CanOpen()) { return; }
            // SQLite operations can wait for another writer. Keep the desktop dispatcher free.
            var active = await Task.Run(() => workspace.ReadAnnouncementsAsync(race.Id));
            if (CanOpen())
            { _ = new AnnouncementDialog(this, race.Id, active).ShowDialog(owner); }
        });
    }

    internal async Task<CompetitionAnnouncement[]> ChangeLiveAnnouncementsAsync(Guid id, AnnouncementChange change)
    {
        await _liveControlGate.WaitAsync();
        try
        {
            if (!HasLiveAnnouncementSession(id))
            { throw new SeriesFileException("Start live timing for this competition to manage announcements."); }
            var active = await Task.Run(() => workspace.ChangeAnnouncementsAsync(id, change));
            // PollLiveTiming can advance results while the database commits. Offer the newest projection.
            if (!_liveDisposed && _liveCompetitionId == id && TimingCompetition?.Id == id && _liveSnapshot is { } latest)
            {
                _liveSnapshot = latest with
                {
                    Version = ++_liveVersion, UpdatedAt = DateTimeOffset.UtcNow, Announcements = ToLiveAnnouncements(active)
                };
                _livePanel?.Offer(id, _liveSnapshot);
            }
            if (!_liveDisposed && _liveCompetitionId == id && _livePreDraw is { } preDraw)
            {
                _livePreDraw = preDraw with
                {
                    Version = ++_liveVersion, UpdatedAt = DateTimeOffset.UtcNow, Announcements = ToLiveAnnouncements(active)
                };
                _livePanel?.OfferPreDraw(id, _livePreDraw, _liveLedger!.Name);
            }
            return active;
        }
        finally { _liveControlGate.Release(); }
    }

    private static LiveAnnouncement[]? ToLiveAnnouncements(CompetitionAnnouncement[] active)
        => active.Length == 0 ? null : active.Select(a => new LiveAnnouncement(a.Id, a.Text, a.PostedAt)).ToArray();
}
