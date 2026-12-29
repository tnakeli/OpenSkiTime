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
        // The serial numbers the Timys report, by USB port, and when they answer.
        public Dictionary<string, string> Serials { get; } = [];
        // The numbers printed under them and their program versions, for the Timys that report these.
        public Dictionary<string, (string Number, string Firmware)> Details { get; } = [];
        public Task Answered { get; set; } = Task.CompletedTask;
        public async Task<IReadOnlyList<TimyUsbDeviceInfo>> IdentifyTimysAsync(CancellationToken ct)
        {
            var timys = Timys.ToArray();
            await Answered;
            return timys.Select(x => x with { Serial = Serials.GetValueOrDefault(x.InstanceId, ""), PrintedNumber = Details.GetValueOrDefault(x.InstanceId).Number ?? "",
                Firmware = Details.GetValueOrDefault(x.InstanceId).Firmware ?? "" }).ToArray();
        }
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
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root),
                timingPreferencesStore: preferences, deviceCatalog: catalog);
            vm.TimingSettings.LoadTimingPreferences();
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1240, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                // Opening Settings → Timing lists the connected devices: automatic selection first, then each Timy by USB port.
                Assert.Equal([TimingSettingsViewModel.AutomaticTimyLabel, "Timy · port 11, hub 2", "Timy3 · port 13, hub 2"], vm.TimingSettings.TimyUsbChoices.Select(x => x.Label));
                Assert.Equal(["COM3 · USB Serial Port"], vm.TimingSettings.TimingPortChoices.Select(x => x.Label));
                // The connection fields wrap inside their columns and never cover the signal monitor.
                foreach (var width in new[] { 1240, 900 })
                {
                    window.Width = width; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                    var picker = PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker");
                    var row = picker.GetVisualAncestors().OfType<FormRow>().First();
                    var signal = row.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "RoleSignalText");
                    var signalLeft = signal.TranslatePoint(default, window)!.Value.X;
                    var fields = row.GetVisualDescendants().OfType<Control>().Single(x => x.Name == "RoleConnection").GetVisualDescendants()
                        .OfType<Control>().Where(x => x.IsEffectivelyVisible && x is ComboBox or Button { Content: "Refresh" } or TextBox { Name: not "PART_EditableTextBox" }).ToArray();
                    Assert.Equal(3, fields.Length); // the Timy list, Refresh and the firmware version
                    Assert.All(fields, x => Assert.True(x.TranslatePoint(new(x.Bounds.Width, 0), window)!.Value.X <= signalLeft + 0.5,
                        $"{x.GetType().Name} ends past the signal column at {width} px"));
                }

                // Primary timing on one Timy and the B Clock on the other, both chosen in the lists.
                PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker").SelectedIndex = 1;
                PressSettingsControl(window, VisibleButton(window, "Add B Clock"));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                PickerOf(window, "BackupTimingRolesList", "TimyUsbDevicePicker").SelectedIndex = 2;
                Assert.Equal(SyntheticTimyA, vm.TimingSettings.TimingStartRole.UsbId);
                Assert.Equal(SyntheticTimyB, vm.TimingSettings.BackupTimingRoles[0].UsbId);
                // Device rows must keep their source lists when Settings detaches the tab.
                var devices = window.GetVisualDescendants().OfType<TimingSettingsView>().Single();
                vm.Settings.SelectedSettingsTab = 0;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Same(vm.TimingSettings, devices.DataContext);
                SelectTimingSettingsTab(window);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(SyntheticTimyA, PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker").SelectedValue);
                Assert.Equal(SyntheticTimyB, PickerOf(window, "BackupTimingRolesList", "TimyUsbDevicePicker").SelectedValue);
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                var saved = preferences.Load()!;
                Assert.Equal(SyntheticTimyA, saved.Start!.Connection.UsbId);
                Assert.Equal(SyntheticTimyB, saved.BackupStart!.Connection.UsbId);

                // A chosen Timy that is unplugged stays chosen and is marked; refreshing never clears a choice.
                catalog.Timys.RemoveAt(1);
                PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().First(x => Equals(x.Content, "Refresh") && x.IsEffectivelyVisible));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(SyntheticTimyB, vm.TimingSettings.BackupTimingRoles[0].UsbId);
                var unplugged = PickerOf(window, "BackupTimingRolesList", "TimyUsbDevicePicker");
                Assert.Equal("Not connected · Timy SYNTHETIC&0&13", ((TimingDeviceChoice)unplugged.SelectedItem!).Label);
                Assert.Equal("Timy · port 11, hub 2", ((TimingDeviceChoice)PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker").SelectedItem!).Label);
                catalog.Timys.Add(new(SyntheticTimyB, "Timy3 USB Device", "Port_#0013.Hub_#0002"));
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(unplugged.SelectedItem, vm.TimingSettings.TimyUsbChoices.Single(x => x.Value == SyntheticTimyB));
                Assert.Equal("Timy3 · port 13, hub 2", ((TimingDeviceChoice)unplugged.SelectedItem!).Label);

                // COM ports come from the same list; a configured port that is not present stays visible.
                vm.TimingSettings.BackupTimingRoles[1].UsesLeaderConnection = false;
                vm.TimingSettings.BackupTimingRoles[1].Source = TimingSourceTypes.Mt1SerialLabel;
                vm.TimingSettings.BackupTimingRoles[1].Port = "COM7";
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(["COM3 · USB Serial Port", "Not present · COM7"], vm.TimingSettings.TimingPortChoices.Select(x => x.Label));
                var port = PickerOf(window, "BackupTimingRolesList", "TimingPortPicker");
                Assert.Equal("COM7", ((TimingDeviceChoice)port.SelectedItem!).Value);
                ChooseInOpenList(window, port, port.Items[0]!);
                Assert.Equal("COM3", vm.TimingSettings.BackupTimingRoles[1].Port);
                Assert.DoesNotContain(vm.TimingSettings.TimingPortChoices, x => x.Value == "COM7");

                // The timing report device read offers the same named lists; its own choice stays visible when absent.
                vm.TimingReport.ReportDevicePort = "COM9";
                Assert.Contains(vm.TimingSettings.TimingPortChoices, x => x.Value == "COM9" && x.Label == "Not present · COM9");
                vm.TimingReport.ReportDevicePort = "";
                vm.TimingReport.RefreshReportDevicePortsCommand.Execute(null);
                Assert.Equal("COM3", vm.TimingReport.ReportDevicePort); // an empty choice starts on the first port of this computer
                vm.TimingReport.ReportDeviceUsbId = SyntheticTimyA.ToLowerInvariant();
                Assert.Equal(SyntheticTimyA, vm.TimingReport.ReportDeviceUsbId);
                vm.TimingReport.ReportDeviceUsbId = "";
                // Windows COM names are case-insensitive: a port saved as "com3" is the listed COM3.
                vm.TimingSettings.BackupTimingRoles[1].Port = "com3";
                Assert.Equal("COM3", vm.TimingSettings.BackupTimingRoles[1].Port);
                Assert.DoesNotContain(vm.TimingSettings.TimingPortChoices, x => x.Label.Contains("not present", StringComparison.Ordinal) && x.Value == "COM3");

                // Replacing an unplugged Timy with one further down the list keeps picker and model in step.
                const string timyC = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&14";
                catalog.Timys.Add(new(timyC, "Timy3 USB Device", "Port_#0014.Hub_#0002"));
                catalog.Timys.RemoveAt(0); // Timy A, chosen for Start, is unplugged
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var start = PickerOf(window, "PrimaryTimingRolesList", "TimyUsbDevicePicker");
                Assert.Equal("Not connected · Timy SYNTHETIC&0&11", ((TimingDeviceChoice)start.SelectedItem!).Label);
                ChooseInOpenList(window, start, vm.TimingSettings.TimyUsbChoices.Single(x => x.Value == timyC));
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(timyC, vm.TimingSettings.TimingStartRole.UsbId);
                Assert.Equal(timyC, ((TimingDeviceChoice)start.SelectedItem!).Value);
                start.SelectedIndex = 0; // and back to automatic: no stale index
                Assert.Equal("", vm.TimingSettings.TimingStartRole.UsbId);
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null); // the unused unplugged Timy leaves the list on refresh
                Assert.DoesNotContain(vm.TimingSettings.TimyUsbChoices, x => x.Value == SyntheticTimyA);

                // A Finish row's own Timy, kept while it shares the Start connection, is still listed when it stops sharing.
                vm.TimingSettings.TimingFinishRole.UsesLeaderConnection = false;
                vm.TimingSettings.TimingFinishRole.Source = vm.TimingSettings.TimingStartRole.Source;
                vm.TimingSettings.TimingFinishRole.UsbId = timyC;
                vm.TimingSettings.TimingFinishRole.UsesLeaderConnection = true;
                catalog.Timys.RemoveAll(x => x.InstanceId == timyC);
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                vm.TimingSettings.TimingFinishRole.UsesLeaderConnection = false;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal(timyC, vm.TimingSettings.TimingFinishRole.UsbId);
                Assert.Contains(vm.TimingSettings.TimyUsbChoices, x => x.Value == timyC);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task TimysAreChosenBySerialNumberAndStayChosenInAnotherUsbPort()
    {
        const string timy = @"SN\TIMY\123321", timy3 = @"SN\TIMY3\567890";
        var root = Path.Combine(Path.GetTempPath(), "openskitime-device-serials", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            // Settings of an earlier version: Timys chosen by USB port.
            static TimingSourceAssignment Role(TimingRole role, string id, int channel) => new(role, new(TimingSourceType.TimyUsb) { UsbId = id }, channel);
            preferences.Save(new([Role(TimingRole.Start, SyntheticTimyA, 0), Role(TimingRole.Finish, SyntheticTimyA, 1),
                Role(TimingRole.BackupStart, SyntheticTimyB, 0), Role(TimingRole.BackupFinish, SyntheticTimyB, 1)]));
            var answer = new TaskCompletionSource();
            var catalog = new FakeDeviceCatalog { Answered = answer.Task, Serials = { [SyntheticTimyA] = "123321", [SyntheticTimyB] = "567890" } };
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root),
                timingPreferencesStore: preferences, deviceCatalog: catalog);
            vm.TimingSettings.LoadTimingPreferences();
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1240, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                string Shown(string list) => ((TimingDeviceChoice)PickerOf(window, list, "TimyUsbDevicePicker").SelectedItem!).Label;
                async Task Identified() { await vm.TimingSettings.TimyIdentificationTask; window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
                Assert.Equal("Timy · port 11, hub 2", Shown("PrimaryTimingRolesList")); // until the Timys have answered
                answer.SetResult();
                await Identified();
                // The Timys in the chosen ports are now chosen by their own numbers, in every role, and saved so.
                Assert.Equal([TimingSettingsViewModel.AutomaticTimyLabel, "Timy - HW_SN 123321", "Timy3 - HW_SN 567890"], vm.TimingSettings.TimyUsbChoices.Select(x => x.Label));
                Assert.Equal(("Timy - HW_SN 123321", "Timy3 - HW_SN 567890"), (Shown("PrimaryTimingRolesList"), Shown("BackupTimingRolesList")));
                Assert.True(vm.TimingSettings.TimingFinishRole.UsesLeaderConnection);
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Equal([timy, timy, timy3, timy3], preferences.Load()!.Assignments.Select(x => x.Connection.UsbId));

                // Both cables move to other ports: nothing changes for the operator.
                const string otherA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&13", otherB = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&21";
                catalog.Timys.Clear(); catalog.Serials.Clear();
                catalog.Timys.Add(new(otherA, "Timy USB Device", "Port_#0013.Hub_#0002")); catalog.Timys.Add(new(otherB, "Timy3 USB Device", "Port_#0021.Hub_#0002"));
                catalog.Serials[otherA] = "123321"; catalog.Serials[otherB] = "567890";
                answer = new(); catalog.Answered = answer.Task;
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                Assert.Equal("Timy - HW_SN 123321", Shown("PrimaryTimingRolesList")); // not called missing before the Timys were asked
                answer.SetResult();
                await Identified();
                Assert.Equal(("Timy - HW_SN 123321", "Timy3 - HW_SN 567890"), (Shown("PrimaryTimingRolesList"), Shown("BackupTimingRolesList")));
                Assert.Equal(3, vm.TimingSettings.TimyUsbChoices.Count);

                // A loose cable: the choice stays and says so.
                catalog.Timys.RemoveAt(1);
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                await Identified();
                Assert.Equal("Not connected · Timy3 - HW_SN 567890", Shown("BackupTimingRolesList"));
                Assert.Equal(timy3, vm.TimingSettings.BackupTimingRoles[0].UsbId);

                // One of two like Timys reports no number: its port choice stays, and so does the other's, because a number
                // and a port cannot be told apart. The settings keep working.
                const string likeA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&14";
                catalog.Timys.Add(new(likeA, "Timy USB Device", "Port_#0014.Hub_#0002"));
                vm.TimingSettings.TimingStartRole.UsbId = otherA; vm.TimingSettings.BackupTimingRoles[0].UsbId = likeA;
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                await Identified();
                Assert.Equal((otherA, likeA), (vm.TimingSettings.TimingStartRole.UsbId, vm.TimingSettings.BackupTimingRoles[0].UsbId));
                Assert.Equal(("Timy · port 13, hub 2", "Timy · port 14, hub 2"), (Shown("PrimaryTimingRolesList"), Shown("BackupTimingRolesList")));
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task ThePrintedNumberNamesATimyInEveryRoleAndFillsTheTimingReportEquipment()
    {
        const string timy = @"SN\TIMY\123321", timy3 = @"SN\TIMY3\567890";
        var root = Path.Combine(Path.GetTempPath(), "openskitime-timy-numbers", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            var reports = new TimingReportDefaultsStore(root);
            static TimingSourceAssignment Role(TimingRole role, string id, int channel) => new(role, new(TimingSourceType.TimyUsb) { UsbId = id }, channel);
            preferences.Save(new([Role(TimingRole.Start, timy3, 0), Role(TimingRole.Finish, timy3, 1), Role(TimingRole.BackupStart, timy, 0), Role(TimingRole.BackupFinish, timy, 1)]));
            reports.Save(new() { TimerA = new("Maker", "Model 3", "", "HOM.3"), TimerB = new("Maker", "Model 1", "old", "HOM.1") });
            var catalog = new FakeDeviceCatalog { Serials = { [SyntheticTimyA] = "123321", [SyntheticTimyB] = "567890" } };
            DesktopViewModels Open() => new(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences,
                reportDefaultsStore: reports, timingDeviceCache: new(root), deviceCatalog: catalog);
            using var vm = Open();
            vm.TimingSettings.LoadTimingPreferences();
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1240, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                await vm.TimingSettings.TimyIdentificationTask;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                TextBox Field(string list) => window.GetVisualDescendants().OfType<ItemsControl>().Single(x => x.Name == list)
                    .GetVisualDescendants().OfType<TextBox>().First(x => x.Name == "TimyNumberField" && x.IsEffectivelyVisible);
                string[] Labels() => vm.TimingSettings.TimyUsbChoices.Select(x => x.Label).Order(StringComparer.Ordinal).ToArray();
                Field("PrimaryTimingRolesList").Text = "180000321";
                Field("BackupTimingRolesList").Text = " 0567890";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal([TimingSettingsViewModel.AutomaticTimyLabel, "Timy - 0567890", "Timy3 - 180000321"], Labels());
                Assert.Equal((timy3, timy), (vm.TimingSettings.TimingStartRole.UsbId, vm.TimingSettings.BackupTimingRoles[0].UsbId)); // only the name changed
                foreach (var width in new[] { 1303, 1500, 980 })
                {
                    window.Width = width; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                    CaptureSettingsWindow(window, width, 900, "timy-numbers");
                }
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Contains("Timer A serial 180000321, Timer B serial 0567890", vm.Timing.TimingSettingsStatus, StringComparison.Ordinal);
                // The report equipment has the numbers beside the operator's own values; no start timer is declared.
                Assert.Equal(new("Maker", "Model 3", "180000321", "HOM.3"), reports.Load().TimerA);
                Assert.Equal(new("Maker", "Model 1", "0567890", "HOM.1"), reports.Load().TimerB);
                Assert.Null(reports.Load().TimerStartA);
                Assert.Equal("180000321", vm.Settings.ReportDefaultDevices[0].Serial);

                // A serial number the operator changes in the report equipment stays until another Timy or number is chosen.
                vm.Settings.ReportDefaultDevices[1].Serial = "typed";
                vm.Settings.SaveTimingReportDefaultsCommand.Execute(null);
                vm.TimingSettings.TimingStartRole.Channel = 3;
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Equal("typed", reports.Load().TimerB.Serial);
                vm.Settings.ReportDefaultDevices[1].Serial = ""; // equipment without a serial number gets it when saved
                vm.Settings.SaveTimingReportDefaultsCommand.Execute(null);
                Assert.Equal("0567890", reports.Load().TimerB.Serial);

                // The Timys change places: each takes its model and homologation along.
                vm.TimingSettings.TimingStartRole.UsbId = timy; vm.TimingSettings.BackupTimingRoles[0].UsbId = timy3;
                Assert.Equal(("0567890", "180000321"), (vm.TimingSettings.TimingStartRole.TimyNumber, vm.TimingSettings.BackupTimingRoles[0].TimyNumber));
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Equal(new("Maker", "Model 1", "0567890", "HOM.1"), reports.Load().TimerA);
                Assert.Equal(new("Maker", "Model 3", "180000321", "HOM.3"), reports.Load().TimerB);

                // The same printed number twice (a typing mistake) must not make two Timys look alike.
                const string twin = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&15";
                catalog.Timys.Add(new(twin, "Timy USB Device", "Port_#0015.Hub_#0002")); catalog.Serials[twin] = "ABCDEF";
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                await vm.TimingSettings.TimyIdentificationTask;
                vm.TimingSettings.TimingStartRole.UsbId = @"SN\TIMY\ABCDEF";
                Assert.Equal("", vm.TimingSettings.TimingStartRole.TimyNumber);
                vm.TimingSettings.TimingStartRole.TimyNumber = "0567890";
                Assert.Contains("Timy - 0567890 (HW_SN 123321)", Labels());
                Assert.Contains("Timy - 0567890 (HW_SN ABCDEF)", Labels());
                vm.TimingSettings.TimingStartRole.TimyNumber = "";
                Assert.Contains("Timy - HW_SN ABCDEF", Labels());
                vm.TimingSettings.TimingStartRole.UsbId = timy;
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            }
            finally { window.Close(); }

            Assert.Equal((3, 1), (vm.TimingSettings.TimingStartRole.Channel, vm.TimingSettings.TimingFinishRole.Channel)); // a closing channel list clears nothing
            // The next start of the application knows the numbers, also for a Timy that is not connected.
            catalog.Timys.Clear();
            using var again = Open();
            again.TimingSettings.LoadTimingPreferences();
            again.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
            await again.TimingSettings.TimyIdentificationTask;
            Assert.Equal([TimingSettingsViewModel.AutomaticTimyLabel, "Not connected · Timy - 0567890", "Not connected · Timy3 - 180000321"], again.TimingSettings.TimyUsbChoices.Select(x => x.Label).Order(StringComparer.Ordinal));
            Assert.Equal("0567890", again.TimingSettings.TimingStartRole.TimyNumber);
            File.WriteAllText(Path.Combine(root, "known-timys.json"), "{ not json");
            Assert.Empty(preferences.LoadKnownTimys());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task ANumberAndProgramVersionTheTimyReportsAreFilledAndNotTyped()
    {
        const string timy = @"SN\TIMY\123321", timy3 = @"SN\TIMY3\567890";
        var root = Path.Combine(Path.GetTempPath(), "openskitime-timy-details", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            var reports = new TimingReportDefaultsStore(root);
            static TimingSourceAssignment Role(TimingRole role, string id, int channel) => new(role, new(TimingSourceType.TimyUsb) { UsbId = id, Firmware = "mistyped" }, channel);
            preferences.Save(new([Role(TimingRole.Start, SyntheticTimyB, 0), Role(TimingRole.Finish, SyntheticTimyB, 1), Role(TimingRole.BackupStart, timy, 0), Role(TimingRole.BackupFinish, timy, 1)]));
            preferences.SaveKnownTimys(new Dictionary<string, KnownTimy> { [timy3] = new("typed before") });
            // The Timy3 reports both, the original Timy only its program version.
            var catalog = new FakeDeviceCatalog
            {
                Serials = { [SyntheticTimyA] = "123321", [SyntheticTimyB] = "567890" },
                Details = { [SyntheticTimyA] = ("", "V14.41"), [SyntheticTimyB] = ("180000321", "V24.C1") }
            };
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences,
                reportDefaultsStore: reports, timingDeviceCache: new(root), deviceCatalog: catalog);
            vm.TimingSettings.LoadTimingPreferences();
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1303, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                await vm.TimingSettings.TimyIdentificationTask;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                (string? Text, bool CanType) Field(string list, string name)
                {
                    var box = window.GetVisualDescendants().OfType<ItemsControl>().Single(x => x.Name == list).GetVisualDescendants().OfType<TextBox>().First(x => x.Name == name && x.IsEffectivelyVisible);
                    return (box.Text, box.IsEffectivelyEnabled);
                }
                Assert.Equal(("180000321", false), Field("PrimaryTimingRolesList", "TimyNumberField"));
                Assert.Equal(("V24.C1", false), Field("PrimaryTimingRolesList", "TimyFirmwareField"));
                Assert.Equal(("", true), Field("BackupTimingRolesList", "TimyNumberField"));
                Assert.Equal(("V14.41", false), Field("BackupTimingRolesList", "TimyFirmwareField"));
                Assert.Equal([TimingSettingsViewModel.AutomaticTimyLabel, "Timy - HW_SN 123321", "Timy3 - 180000321"], vm.TimingSettings.TimyUsbChoices.Select(x => x.Label).Order(StringComparer.Ordinal));
                CaptureSettingsWindow(window, 1303, 900, "timy-details");
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Equal([(timy3, "V24.C1"), (timy3, "V24.C1"), (timy, "V14.41"), (timy, "V14.41")], preferences.Load()!.Assignments.Select(x => (x.Connection.UsbId, x.Connection.Firmware)));
                Assert.Equal("180000321", reports.Load().TimerA.Serial);
                Assert.Equal(new KnownTimy("180000321", true, "V24.C1"), preferences.LoadKnownTimys()[timy3]);

                // Unplugged, it keeps its number, which still is not typed; the version follows the chosen Timy.
                catalog.Timys.RemoveAt(1);
                vm.TimingSettings.RefreshTimingDevicesCommand.Execute(null);
                await vm.TimingSettings.TimyIdentificationTask;
                Assert.Contains(vm.TimingSettings.TimyUsbChoices, x => x.Label == "Not connected · Timy3 - 180000321");
                vm.TimingSettings.TimingStartRole.TimyNumber = "other";
                Assert.Equal(("180000321", true), (vm.TimingSettings.TimingStartRole.TimyNumber, vm.TimingSettings.TimingStartRole.IsTimyNumberRead));
                vm.TimingSettings.TimingStartRole.UsbId = timy;
                Assert.Equal(("", false, "V14.41"), (vm.TimingSettings.TimingStartRole.TimyNumber, vm.TimingSettings.TimingStartRole.IsTimyNumberRead, vm.TimingSettings.TimingStartRole.Firmware));
                vm.TimingSettings.TimingStartRole.UsbId = @"SN\TIMY\ABCDEF"; // never seen: nothing of another Timy is shown for it
                Assert.Equal(("", false), (vm.TimingSettings.TimingStartRole.Firmware, vm.TimingSettings.TimingStartRole.IsFirmwareRead));
                vm.TimingSettings.TimingStartRole.UsbId = ""; // automatic, and one Timy is connected
                Assert.Equal("V14.41", vm.TimingSettings.TimingStartRole.Firmware);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ComboBox PickerOf(Window window, string list, string name) => window.GetVisualDescendants().OfType<ItemsControl>()
        .Single(x => x.Name == list).GetVisualDescendants().OfType<ComboBox>().First(x => x.Name == name && x.IsEffectivelyVisible);
}
