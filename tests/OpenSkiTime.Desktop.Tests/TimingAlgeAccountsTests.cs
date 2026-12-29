using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task TimyStartFinishWithIntermediatesOnTwoClubAlgeAccountsUsesPerAccountDeviceLists()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-alge-accounts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences);
            vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.TimyUsbLabel;
            vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
            vm.TimingSettings.AddTimingIntermediateCommand.Execute(null); vm.TimingSettings.AddTimingIntermediateCommand.Execute(null);
            foreach (var (row, user, channel) in new[] { (vm.TimingSettings.TimingIntermediateRoles[0], "club-a@example.test", 0), (vm.TimingSettings.TimingIntermediateRoles[1], "club-b@example.test", 1) })
            {
                row.UsesLeaderConnection = false;
                row.Source = TimingSourceTypes.AlgeResultsLabel;
                row.AlgeUsername = user;
                row.Channel = channel;
            }
            Assert.Equal(["club-a@example.test", "club-b@example.test"], vm.TimingSettings.AlgeAccounts.Select(x => x.Username));
            Assert.All(vm.TimingSettings.TimingIntermediateRoles, x => Assert.True(x.ShowAlgeDeviceText));

            // Devices fetched for one account appear only in that account's role rows; choosing one fills the ID.
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new("231203037", "Club A split", "MT1"));
            vm.TimingSettings.TimingIntermediateRoles[0].Channel = 0; // any role edit refreshes the shared lists
            vm.TimingSettings.TimingIntermediateRoles[1].AlgeDeviceId = "231203016";
            Assert.True(vm.TimingSettings.TimingIntermediateRoles[0].ShowAlgeDeviceList);
            Assert.True(vm.TimingSettings.TimingIntermediateRoles[1].ShowAlgeDeviceText);
            vm.TimingSettings.TimingIntermediateRoles[0].SelectedAlgeDevice = vm.TimingSettings.TimingIntermediateRoles[0].AlgeDevices.Single();
            Assert.Equal("231203037", vm.TimingSettings.TimingIntermediateRoles[0].AlgeDeviceId);

            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var saved = preferences.Load()!;
            Assert.Equal(("club-a@example.test", "231203037"), (saved.Intermediates[0].Connection.AlgeUsername, saved.Intermediates[0].Connection.AlgeDeviceId));
            Assert.Equal(("club-b@example.test", "231203016"), (saved.Intermediates[1].Connection.AlgeUsername, saved.Intermediates[1].Connection.AlgeDeviceId));
            Assert.Equal(3, saved.PrimaryCapture(new DateOnly(2026, 10, 4)).Count);
            Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(root, "timing-roles.json")), StringComparison.Ordinal);

            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1280, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(x => Equals(x.Content, "Fetch devices") && x.IsEffectivelyVisible));
                Assert.Contains(window.GetVisualDescendants().OfType<ComboBox>(), x => x.IsEffectivelyVisible && x.SelectedItem is AlgeResultsDevice { Id: "231203037" });
                CaptureSettingsWindow(window, 1280, 900, "timing-roles-alge-accounts");
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The saved MT1 is not among the account's devices, so the list shows it as an extra entry. Choosing another device used
    // to take that entry out of the list during the click, which closed the program.
    [AvaloniaFact]
    public async Task ChoosingAnotherMt1InsteadOfOneThatTheAccountDoesNotListKeepsTheListIntact()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-alge-unlisted", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: new TimingPreferencesStore(root));
            var row = vm.TimingSettings.TimingStartRole;
            row.Source = TimingSourceTypes.AlgeResultsLabel;
            row.AlgeUsername = "club-a@example.test";
            row.AlgeDeviceId = "100000009";
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new("100000002", "Start", "MT1"));
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new("100000001", "Finish", "MT1"));
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new("100000001", "Finish", "MT1")); // duplicate in a device response
            row.Channel = 1; // any role edit refreshes the shared lists
            Assert.Equal(["100000002", "100000001", "100000009"], row.AlgeDevices.Select(x => x.Id));

            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1280, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                foreach (var id in new[] { "100000002", "100000001" })
                {
                    ChooseInOpenList(window, window.GetVisualDescendants().OfType<ComboBox>().First(x => x.IsEffectivelyVisible && ReferenceEquals(x.ItemsSource, row.AlgeDevices)),
                        row.AlgeDevices.Single(x => x.Id == id));
                    Assert.Equal(id, row.AlgeDeviceId);
                    Assert.DoesNotContain(row.AlgeDevices, x => x.Id == "100000009");
                    Assert.Equal(id, window.GetVisualDescendants().OfType<ComboBox>().Where(x => ReferenceEquals(x.ItemsSource, row.AlgeDevices))
                        .Select(x => (x.SelectedItem as AlgeResultsDevice)?.Id).First());
                }

                // Another account's devices replace the list; a device of the former account stays only as this row's own choice.
                row.AlgeUsername = "club-b@example.test";
                vm.TimingSettings.AlgeAccounts[0].Devices.Add(new("100000005", "Split", "MT1"));
                row.Channel = 2;
                Assert.Equal(["100000005", "100000001"], row.AlgeDevices.Select(x => x.Id));
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Chooses an entry as the operator does: opens the list and clicks the entry.
    private static void ChooseInOpenList(Window window, ComboBox list, object entry)
    {
        list.BringIntoView(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        list.IsDropDownOpen = true;
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        var item = Assert.IsAssignableFrom<Control>(list.ContainerFromItem(entry));
        var popup = TopLevel.GetTopLevel(item)!;
        popup.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var point = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), popup)!.Value;
        // Avalonia commits the selection before closing the popup. Any index shift here can
        // silently select the next entry even when no exception reaches the test runner.
        var source = list.ItemsSource;
        var before = list.Items.Cast<object>().ToArray();
        var changed = false;
        void Check(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (list.IsDropDownOpen) { changed = true; }
        }
        var observed = source as System.Collections.Specialized.INotifyCollectionChanged;
        if (observed is not null) { observed.CollectionChanged += Check; }
        try { popup.MouseDown(point, MouseButton.Left); popup.MouseUp(point, MouseButton.Left); }
        finally { if (observed is not null) { observed.CollectionChanged -= Check; } }
        Assert.False(changed, $"The list changed during selection in {list.Name}.");
        Assert.Same(source, list.ItemsSource);
        Assert.Contains(entry, before);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.False(list.IsDropDownOpen);
        Assert.Equal(entry, list.SelectedItem);
    }
}
