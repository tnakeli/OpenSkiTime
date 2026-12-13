using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
    private const string SyntheticTimyA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&11";
    private const string SyntheticTimyB = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&13";

    private sealed class FakeDeviceCatalog : ITimingDeviceCatalog
    {
        public List<SerialPortInfo> Ports { get; } = [new("COM3", "USB Serial Port")];
        public List<TimyUsbDeviceInfo> Timys { get; } =
        [
            new(SyntheticTimyA, "Timy USB Device", "Port_#0011.Hub_#0002"),
            new(SyntheticTimyB, "Timy3 USB Device", "Port_#0013.Hub_#0002")
        ];
        public IReadOnlyList<SerialPortInfo> SerialPorts() => Ports.ToArray();
        public IReadOnlyList<TimyUsbDeviceInfo> TimyUsbDevices() => Timys.ToArray();
    }

    [AvaloniaFact]
    public async Task TimingSettingsChooseEachTimyAndComPortFromTheConnectedDevices()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-device-choices", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            var catalog = new FakeDeviceCatalog();
            using var vm = new MainViewModel(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root),
                timingPreferencesStore: preferences, deviceCatalog: catalog);
            vm.LoadTimingPreferences();
            vm.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm } }, Width = 1240, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                // Opening Settings → Timing lists the connected devices: automatic selection first, then each Timy by USB port.
                Assert.Equal([MainViewModel.AutomaticTimyLabel, "Timy · port 11, hub 2", "Timy3 · port 13, hub 2"], vm.TimyUsbChoices.Select(x => x.Label));
                Assert.Equal(["COM3 · USB Serial Port"], vm.TimingPortChoices.Select(x => x.Label));
                // The connection fields wrap inside their columns and never cover the signal monitor.
                foreach (var width in new[] { 1240, 900 })
                {
                    window.Width = width; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                    var picker = PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker");
                    var row = picker.GetVisualAncestors().OfType<FormRow>().First();
                    var signal = row.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "RoleSignalText");
                    var signalLeft = signal.TranslatePoint(default, window)!.Value.X;
                    var fields = picker.GetVisualParent()!.GetVisualChildren().OfType<Control>().Where(x => x.IsEffectivelyVisible).ToArray();
                    Assert.Equal(3, fields.Length);
                    Assert.All(fields, x => Assert.True(x.TranslatePoint(new(x.Bounds.Width, 0), window)!.Value.X <= signalLeft + 0.5,
                        $"{x.GetType().Name} ends past the signal column at {width} px"));
                }

                // Primary timing on one Timy and the B Clock on the other, both chosen in the lists.
                PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker").SelectedIndex = 1;
                PressSettingsControl(window, VisibleButton(window, "Add B Clock"));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                PickerOf(window, "BackupTimingRolesList", "TimyUsbDevicePicker").SelectedIndex = 2;
                Assert.Equal(SyntheticTimyA, vm.TimingStartRole.UsbId);
                Assert.Equal(SyntheticTimyB, vm.BackupTimingRoles[0].UsbId);
                Assert.True(vm.SaveTimingSettings(), vm.TimingSettingsStatus);
                var saved = preferences.Load()!;
                Assert.Equal(SyntheticTimyA, saved.Start!.Connection.UsbId);
                Assert.Equal(SyntheticTimyB, saved.BackupStart!.Connection.UsbId);

                // A chosen Timy that is unplugged stays chosen and is marked; refreshing never clears a choice.
                catalog.Timys.RemoveAt(1);
                PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().First(x => Equals(x.Content, "Refresh") && x.IsEffectivelyVisible));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(SyntheticTimyB, vm.BackupTimingRoles[0].UsbId);
                var unplugged = PickerOf(window, "BackupTimingRolesList", "TimyUsbDevicePicker");
                Assert.Equal("Not connected · Timy SYNTHETIC&0&13", ((TimingDeviceChoice)unplugged.SelectedItem!).Label);
                Assert.Equal("Timy · port 11, hub 2", ((TimingDeviceChoice)PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker").SelectedItem!).Label);
                catalog.Timys.Add(new(SyntheticTimyB, "Timy3 USB Device", "Port_#0013.Hub_#0002"));
                vm.RefreshTimingDevicesCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(unplugged.SelectedItem, vm.TimyUsbChoices.Single(x => x.Value == SyntheticTimyB));
                Assert.Equal("Timy3 · port 13, hub 2", ((TimingDeviceChoice)unplugged.SelectedItem!).Label);

                // COM ports come from the same list; a configured port that is not present stays visible.
                vm.BackupTimingRoles[1].UsesLeaderConnection = false;
                vm.BackupTimingRoles[1].Source = TimingSourceTypes.Mt1SerialLabel;
                vm.BackupTimingRoles[1].Port = "COM7";
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(["COM3 · USB Serial Port", "Not present · COM7"], vm.TimingPortChoices.Select(x => x.Label));
                var port = PickerOf(window, "BackupTimingRolesList", "TimingPortPicker");
                Assert.Equal("COM7", ((TimingDeviceChoice)port.SelectedItem!).Value);
                port.SelectedIndex = 0;
                Assert.Equal("COM3", vm.BackupTimingRoles[1].Port);

                // The timing report device read offers the same named lists; its own choice stays visible when absent.
                vm.ReportDevicePort = "COM9";
                Assert.Contains(vm.TimingPortChoices, x => x.Value == "COM9" && x.Label == "Not present · COM9");
                vm.ReportDevicePort = "";
                vm.RefreshReportDevicePortsCommand.Execute(null);
                Assert.Equal("COM3", vm.ReportDevicePort); // an empty choice starts on the first port of this computer
                vm.ReportDeviceUsbId = SyntheticTimyA.ToLowerInvariant();
                Assert.Equal(SyntheticTimyA, vm.ReportDeviceUsbId);
                vm.ReportDeviceUsbId = "";
                // Windows COM names are case-insensitive: a port saved as "com3" is the listed COM3.
                vm.BackupTimingRoles[1].Port = "com3";
                Assert.Equal("COM3", vm.BackupTimingRoles[1].Port);
                Assert.DoesNotContain(vm.TimingPortChoices, x => x.Label.Contains("not present", StringComparison.Ordinal) && x.Value == "COM3");

                // Replacing an unplugged Timy with one further down the list keeps picker and model in step.
                const string timyC = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&14";
                catalog.Timys.Add(new(timyC, "Timy3 USB Device", "Port_#0014.Hub_#0002"));
                catalog.Timys.RemoveAt(0); // Timy A, chosen for Start, is unplugged
                vm.RefreshTimingDevicesCommand.Execute(null);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var start = PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker");
                Assert.Equal("Not connected · Timy SYNTHETIC&0&11", ((TimingDeviceChoice)start.SelectedItem!).Label);
                start.SelectedItem = vm.TimyUsbChoices.Single(x => x.Value == timyC);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(timyC, vm.TimingStartRole.UsbId);
                Assert.Equal(timyC, ((TimingDeviceChoice)start.SelectedItem!).Value);
                start.SelectedIndex = 0; // and back to automatic: no stale index
                Assert.Equal("", vm.TimingStartRole.UsbId);
                vm.RefreshTimingDevicesCommand.Execute(null); // the unused unplugged Timy leaves the list on refresh
                Assert.DoesNotContain(vm.TimyUsbChoices, x => x.Value == SyntheticTimyA);

                // A Finish row's own Timy, kept while it shares the Start connection, is still listed when it stops sharing.
                vm.TimingFinishRole.UsesLeaderConnection = false;
                vm.TimingFinishRole.Source = vm.TimingStartRole.Source;
                vm.TimingFinishRole.UsbId = timyC;
                vm.TimingFinishRole.UsesLeaderConnection = true;
                catalog.Timys.RemoveAll(x => x.InstanceId == timyC);
                vm.RefreshTimingDevicesCommand.Execute(null);
                vm.TimingFinishRole.UsesLeaderConnection = false;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(timyC, vm.TimingFinishRole.UsbId);
                Assert.Contains(vm.TimyUsbChoices, x => x.Value == timyC);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ComboBox PickerOf(Window window, string list, string name) => window.GetVisualDescendants().OfType<ItemsControl>()
        .Single(x => x.Name == list).GetVisualDescendants().OfType<ComboBox>().First(x => x.Name == name && x.IsEffectivelyVisible);
}
