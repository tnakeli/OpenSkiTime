using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class AnnouncementDialog : Window
{
    private readonly LiveViewModel _owner = null!;
    private readonly Guid _competitionId;
    private bool _saving;

    public AnnouncementDialog() => InitializeComponent();

    internal AnnouncementDialog(LiveViewModel owner, Guid competitionId, CompetitionAnnouncement[] active) : this()
    {
        _owner = owner;
        _competitionId = competitionId;
        DataContext = owner;
        AnnouncementOperator.Text = owner.Views.Timing.Operator;
        ActiveAnnouncements.ItemsSource = active;
        AnnouncementText.TextChanged += (_, _) => UpdateFisWarning();
        Opened += (_, _) =>
        {
            owner.PropertyChanged += OnOwnerPropertyChanged;
            UpdateFisWarning();
            AnnouncementText.Focus();
        };
        Closed += (_, _) => owner.PropertyChanged -= OnOwnerPropertyChanged;
        Closing += (_, args) => args.Cancel = _saving;
    }

    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LiveViewModel.HasFisAnnouncementSession)) { UpdateFisWarning(); }
    }

    private void UpdateFisWarning() => FisTruncationWarning.IsVisible = _owner.HasFisAnnouncementSession
        && (AnnouncementText.Text ?? "").Trim().EnumerateRunes().Count() > 200;

    private async void Post(object? sender, RoutedEventArgs e)
        => await ChangeAsync(AnnouncementAction.Post, AnnouncementText.Text ?? "");

    private async void ClearSelected(object? sender, RoutedEventArgs e)
    {
        if (ActiveAnnouncements.SelectedItem is CompetitionAnnouncement selected)
        { await ChangeAsync(AnnouncementAction.Clear, id: selected.Id); }
        else { AnnouncementStatus.Text = "Select an active announcement to clear."; }
    }

    private async void ClearAll(object? sender, RoutedEventArgs e) => await ChangeAsync(AnnouncementAction.ClearAll);
    private void CloseDialog(object? sender, RoutedEventArgs e) => Close();

    private async Task ChangeAsync(AnnouncementAction action, string? text = null, long? id = null)
    {
        if (_saving) { return; }
        _saving = true;
        var selectedIndex = ActiveAnnouncements.SelectedIndex;
        Editor.IsEnabled = false;
        AnnouncementStatus.Text = "";
        try
        {
            var change = new AnnouncementChange(action, AnnouncementOperator.Text ?? "", _owner.Views.Window.Clock.GetUtcNow(), text, id);
            var active = await _owner.ChangeLiveAnnouncementsAsync(_competitionId, change);
            ActiveAnnouncements.ItemsSource = active;
            if (action == AnnouncementAction.Clear && active.Length > 0)
            { ActiveAnnouncements.SelectedIndex = Math.Min(selectedIndex, active.Length - 1); }
            if (action == AnnouncementAction.Post) { AnnouncementText.Clear(); }
            AnnouncementStatus.Text = action == AnnouncementAction.Post ? "Announcement saved." : "Announcements updated.";
        }
        catch (SeriesFileException ex) { AnnouncementStatus.Text = ex.Message; }
        catch (InvalidOperationException) { AnnouncementStatus.Text = "Announcements are unavailable. Check the selected live competition."; }
        finally
        {
            _saving = false;
            Editor.IsEnabled = true;
            if (action == AnnouncementAction.Clear && ActiveAnnouncements.SelectedIndex >= 0) { ActiveAnnouncements.Focus(); }
            else { AnnouncementText.Focus(); }
        }
    }
}
