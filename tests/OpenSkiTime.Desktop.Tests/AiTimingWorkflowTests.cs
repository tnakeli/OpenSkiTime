using System.Text.Json;
using Avalonia.Headless.XUnit;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaTheory]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task AiTimingIdentifiesChosenTimysAndFillsReportNumbersWithoutOpeningSettings(string channel)
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var devices = new TimingPreferencesStore(local);
            var reports = new TimingReportDefaultsStore(local);
            const string other = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&14";
            var catalog = new FakeDeviceCatalog
            {
                Serials = { [SyntheticTimyB] = "123456", [other] = "654321" },
                Details = { [SyntheticTimyB] = ("00123456", "V24.C1"), [other] = ("00654321", "V24.C2") }
            };
            catalog.Timys.Add(new(other, "Timy3 USB Device", ""));
            var file = Path.Combine(root, "race.ost");
            var date = new DateOnly(2026, 12, 1);
            await using (var seed = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var series = await seed.CreateAsync(file, new("Example", "Test", "Test", date, date, "FIN", "2026/27"));
                await seed.SaveCompetitionAsync(null, new("Club", "SL", date, Discipline.Slalom, RaceType.Club, 2, 0), series.Revision);
            }
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = file }, uiPreferencesStore: preferences,
                timingPreferencesStore: devices, deviceCatalog: catalog, reportDefaultsStore: reports, timingDeviceCache: new(local),
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            vm.TimingSettings.LoadTimingPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            var race = Assert.Single(vm.Series.Competitions);
            await vm.TimingReport.SelectReportCompetitionAsync(race);
            Assert.Equal(race.Id, vm.TimingReport.DraftCompetitionId);
            Assert.Null(await workspace.ReadTimingReportAsync(race.Id));
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();

            static string Assignments(string primary, string backup)
            {
                var roles = new[] { "Start", "Finish", "BackupStart", "BackupFinish" };
                var rows = roles.Select((role, i) => new { role, source = "TimyUsb", channel = i % 2, usbId = i < 2 ? primary : backup });
                return JsonSerializer.Serialize(rows);
            }
            async Task Configure(string primary, string backup, string? error = null)
            {
                var read = await client.CallAsync("devices.list", new { });
                await client.CallAsync("devices.configure", new { request_id = Guid.NewGuid(), basis = read.Basis,
                    assignments = Assignments(primary, backup) }, expectedError: error);
            }

            // One same-model Timy has not answered yet. Mixing a hardware ID and a port could route A and B to one clock.
            catalog.Serials.Remove(other);
            await Configure(SyntheticTimyB, other);
            Assert.Equal((SyntheticTimyB, other), (devices.Load()!.Finish!.Connection.UsbId, devices.Load()!.BackupFinish!.Connection.UsbId));
            Assert.Empty(reports.Load().TimerB.Serial);
            catalog.Serials[other] = "654321";
            await Configure(SyntheticTimyB, other);
            Assert.False(vm.Timing.IsTimingDevicesOpen);
            Assert.Equal("00123456", vm.TimingSettings.TimingStartRole.TimyNumber);
            Assert.Equal("00654321", vm.TimingSettings.BackupTimingRoles[0].TimyNumber);
            Assert.Equal(("00123456", "00654321"), (reports.Load().TimerA.Serial, reports.Load().TimerB.Serial));
            // The equipment is a local preference. An open report must not autosave it as a desktop edit.
            Assert.False(vm.TimingReport.HasTimingReportEdits);
            Assert.True(await vm.TimingReport.FlushTimingReportAsync());
            Assert.Null(await workspace.ReadTimingReportAsync(race.Id));
            var settings = (await client.CallAsync("report.settings", new { })).Result!.Value;
            Assert.Equal("00123456", settings.GetProperty("timerA").GetProperty("serial").GetString());
            var saved = devices.Load()!;
            Assert.Equal((@"SN\TIMY3\123456", "V24.C1"), (saved.Finish!.Connection.UsbId, saved.Finish.Connection.Firmware));
            Assert.Equal((@"SN\TIMY3\654321", "V24.C2"), (saved.BackupFinish!.Connection.UsbId, saved.BackupFinish.Connection.Firmware));

            // The reported identities still work offline. Changing A and B updates both report rows together.
            catalog.Timys.Clear();
            await Configure(saved.BackupFinish.Connection.UsbId, saved.Finish.Connection.UsbId);
            Assert.Equal(("00654321", "00123456"), (reports.Load().TimerA.Serial, reports.Load().TimerB.Serial));
            Assert.Equal("00654321", vm.Settings.ReportDefaultDevices[0].Serial);
            // A stalled USB helper cannot hold up an unrelated change or keep the window from pausing changes.
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.Answered = stalled.Task;
            var request = new { request_id = Guid.NewGuid(), basis = (await client.CallAsync("devices.list", new { })).Basis,
                assignments = Assignments(saved.Finish.Connection.UsbId, saved.BackupFinish.Connection.UsbId) };
            var cancelled = client.CallAsync("devices.configure", request, expectedError: ControlErrors.Blocked);
            try
            {
                await WaitTimingAsync(vm, () => !vm.TimingSettings.TimyIdentificationTask.IsCompleted);
                var duplicate = await ControlCall(local, "devices.configure", request, request.request_id);
                Assert.Equal(ControlErrors.Blocked, duplicate.Error?.Code);
                var app = await ControlCall(local, "app.status");
                var close = new { request_id = Guid.NewGuid(), basis = app.Basis, series = workspace.Session.Series!.Id };
                Assert.Equal(ControlErrors.Blocked, (await ControlCall(local, "series.close", close, close.request_id)).Error?.Code);
                var id = Guid.NewGuid();
                var navigate = await ControlCall(local, "app.navigate", new { request_id = id, basis = app.Basis, view = "Competitors" }, id);
                Assert.Null(navigate.Error);
                await vm.Control.Requests!.PauseAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await cancelled.WaitAsync(TimeSpan.FromSeconds(5));
                vm.Control.Requests.Resume();
            }
            finally { stalled.TrySetResult(); }
            await vm.TimingSettings.TimyIdentificationTask;
            Assert.Equal(saved.BackupFinish.Connection.UsbId, devices.Load()!.Finish!.Connection.UsbId);

            // The operator starts editing a report row while the client is waiting for the USB reply.
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.Answered = answer.Task;
            var pending = Configure(saved.Finish.Connection.UsbId, saved.BackupFinish.Connection.UsbId, ControlErrors.Blocked);
            try
            {
                await WaitTimingAsync(vm, () => !vm.TimingSettings.TimyIdentificationTask.IsCompleted);
                vm.Settings.ReportDefaultDevices[0].Serial = "draft";
            }
            finally { answer.SetResult(); }
            await pending;
            Assert.Equal("draft", vm.Settings.ReportDefaultDevices[0].Serial);
            Assert.Equal("00654321", reports.Load().TimerA.Serial);
            Assert.Equal(saved.BackupFinish.Connection.UsbId, devices.Load()!.Finish!.Connection.UsbId);
            Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaTheory]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task AiTimingCanConfigureATimyFromCompetitorsWithoutOverwritingHiddenReportEdits(string channel)
    {
        var root = Directory.CreateTempSubdirectory("ost-timy-report-");
        try
        {
            var local = root.FullName;
            var file = Path.Combine(local, "race.ost");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var devices = new TimingPreferencesStore(local);
            var reports = new TimingReportDefaultsStore(local);
            reports.Save(new() { TimerA = new("Synthetic", "Timer", "11111111"), TimerB = new(Serial: "22222222") });
            var catalog = new FakeDeviceCatalog
            {
                Serials = { [SyntheticTimyB] = "123456" },
                Details = { [SyntheticTimyB] = ("00123456", "V24.C1") }
            };
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = file, OpenPath = file, BackupPath = file + ".backup" },
                uiPreferencesStore: preferences, timingPreferencesStore: devices, deviceCatalog: catalog,
                reportDefaultsStore: reports, timingDeviceCache: new(local), recentSeriesStore: new(local),
                backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            vm.TimingSettings.LoadTimingPreferences();
            vm.Series.Name = "Example";
            vm.Series.Organizer = "Test";
            vm.Series.Location = "Place";
            await vm.Series.CreateSeriesCommand.ExecuteAsync(null);
            await vm.Settings.ShowTimingReportSettingsCommand.ExecuteAsync(null);
            vm.Settings.ReportDefaultDevices[1].Serial = "unsaved B";
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            await vm.Timing.TimingListeningTask;
            Assert.True(vm.Navigation.IsCompetitorsSection);
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            async Task Configure(string id)
            {
                var read = await client.CallAsync("devices.list", new { });
                var rows = new[] { new { role = "Start", channel = 0, source = "TimyUsb", usbId = id },
                    new { role = "Finish", channel = 1, source = "TimyUsb", usbId = id } };
                await client.CallAsync("devices.configure", new { request_id = Guid.NewGuid(), basis = read.Basis,
                    assignments = JsonSerializer.Serialize(rows) });
            }
            await Configure(SyntheticTimyB);
            Assert.Equal("00123456", vm.TimingSettings.TimingStartRole.TimyNumber);
            Assert.Equal("00123456", reports.Load().TimerA.Serial);
            Assert.Equal("22222222", reports.Load().TimerB.Serial);
            Assert.Equal("unsaved B", vm.Settings.ReportDefaultDevices[1].Serial);

            // A hidden draft on the timer being assigned must survive as well.
            vm.Settings.ReportDefaultDevices[0].Serial = "unsaved A";
            catalog.Details[SyntheticTimyB] = ("00987654", "V24.C2");
            await Configure(SyntheticTimyB);
            Assert.Equal("00987654", vm.TimingSettings.TimingStartRole.TimyNumber);
            Assert.Equal("unsaved A", vm.Settings.ReportDefaultDevices[0].Serial);
            Assert.Equal("unsaved B", vm.Settings.ReportDefaultDevices[1].Serial);
            Assert.Equal("00123456", reports.Load().TimerA.Serial);
            Assert.Contains("Timer A", vm.Settings.ReportDefaultsStatus, StringComparison.Ordinal);
            Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task AiTimingKeepsUnsavedReportEquipmentOnTheFirstSettingsVisit()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var preferences = new UiPreferencesStore(root);
            preferences.SaveAiControl(true, true);
            var devices = new TimingPreferencesStore(root);
            var reports = new TimingReportDefaultsStore(root);
            const string timy = @"SN\TIMY3\123456";
            devices.SaveKnownTimys(new Dictionary<string, KnownTimy> { [timy] = new("00987654", true) });
            var connection = new TimingConnection(TimingSourceType.TimyUsb) { UsbId = timy };
            devices.Save(new([new(TimingRole.Start, connection, 0), new(TimingRole.Finish, connection, 1)]));
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                timingPreferencesStore: devices, reportDefaultsStore: reports, timingDeviceCache: new(root),
                recentSeriesStore: new(root), backupPreferencesStore: new(root), fisStore: new(root));
            vm.AuditTrail.LoadUiPreferences();
            vm.TimingSettings.LoadTimingPreferences();
            await vm.Settings.ShowTimingReportSettingsCommand.ExecuteAsync(null);
            await vm.Timing.TimingListeningTask;
            Assert.NotNull(vm.Settings.LoadedReportDefaults);
            vm.Settings.ReportDefaultDevices[0].Serial = "draft";
            vm.Settings.ReportDefaultChief.LastName = "EXAMPLE";

            async Task<ControlReply> Configure(string source)
            {
                var read = await ControlCall(root, "devices.list");
                var id = Guid.NewGuid();
                var rows = new[] { new { role = "Start", source, channel = 0 }, new { role = "Finish", source, channel = 1 } };
                return await ControlCall(root, "devices.configure", new { request_id = id, basis = read.Basis,
                    assignments = JsonSerializer.Serialize(rows) }, id);
            }

            Assert.Null((await Configure("Simulator")).Error);
            var prior = vm.TimingSettings.TimyIdentificationTask;
            Assert.Equal(ControlErrors.Blocked, (await Configure("TimyUsb")).Error?.Code);
            Assert.Same(prior, vm.TimingSettings.TimyIdentificationTask);
            Assert.Equal("draft", vm.Settings.ReportDefaultDevices[0].Serial);
            Assert.Equal("EXAMPLE", vm.Settings.ReportDefaultChief.LastName);
            Assert.Empty(reports.Load().TimerA.Serial);
            Assert.Equal(TimingSourceType.Simulator, devices.Load()!.Start!.Connection.Source);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiTimingUsesSavedDevicesGuardsPositionsAndDoesNotRepeatAnImpulseOrStop()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var devices = new TimingPreferencesStore(local);
            var roles = new[] { "Start", "Finish", "BackupStart", "BackupFinish", "HandStart", "HandFinish" };
            var (workspace, vm) = await CreateTimingRunAsync(root, uiPreferencesStore: preferences, timingPreferencesStore: devices);
            await using var lifetime = workspace;
            using var window = vm;
            vm.AuditTrail.LoadUiPreferences();
            var timing = workspace.Timing!;
            var list = timing.ListId!.Value;
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            await vm.Timing.TimingListeningTask;
            Assert.False(timing.IsActive);

            async Task<ControlReply> Configure(int threshold)
            {
                var request = Guid.NewGuid();
                var settings = await ControlCall(local, "devices.list", new { });
                var rows = roles.Select((role, i) => new { role, source = "Simulator", channel = i % 2 });
                return await ControlCall(local, "devices.configure", new { request_id = request, basis = settings.Basis,
                    assignments = JsonSerializer.Serialize(rows), start_ms = threshold }, request);
            }
            Assert.Null((await Configure(60)).Error);
            Assert.Equal(60, vm.Timing.BackupStartWarningMilliseconds);
            Assert.Equal(6, devices.Load()!.Assignments.Count);

            async Task<Dictionary<string, object>> Args(object? more = null)
            {
                var state = await ControlCall(local, "timing.state", new { competition = "SL", run = 1, list });
                Assert.Null(state.Error);
                var args = new Dictionary<string, object> { ["request_id"] = Guid.NewGuid(), ["basis"] = state.Basis!,
                    ["competition"] = "SL", ["run"] = 1, ["list"] = list };
                if (more is not null)
                {
                    foreach (var item in JsonSerializer.SerializeToElement(more).EnumerateObject()) { args[item.Name] = item.Value; }
                }
                return args;
            }
            Task<ControlReply> Send(string command, Dictionary<string, object> args)
                => ControlCall(local, "timing." + command, args, (Guid)args["request_id"]);
            async Task Change(string command, object? more = null)
                => Assert.Null((await Send(command, await Args(more))).Error);

            await Change("open");
            Assert.True(vm.Navigation.IsTimingSection);
            Assert.True(timing.IsReceiving);
            await WaitTimingAsync(vm, () => Enum.GetValues<AuxiliaryTimingRole>().All(x => workspace.Auxiliary!.State(x).IsReceiving));
            Assert.Equal(ControlErrors.Blocked, (await Configure(70)).Error?.Code);
            Assert.Equal(60, devices.Load()!.BackupWarnings.StartWarningMilliseconds);
            var hand = workspace.Auxiliary!.State(AuxiliaryTimingRole.HandFinish).SessionId;
            var partner = workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).SessionId;
            Assert.Equal(ControlErrors.Blocked, (await Send("reconnect", await Args(new { role = "HandFinish" }))).Error?.Code);
            await Change("restart", new { role = "HandFinish" });
            Assert.NotEqual(hand, workspace.Auxiliary.State(AuxiliaryTimingRole.HandFinish).SessionId);
            Assert.Equal(partner, workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).SessionId);
            var app = await ControlCall(local, "app.status");
            var retry = Guid.NewGuid();
            Assert.Null((await ControlCall(local, "timing.retry-storage",
                new { request_id = retry, basis = app.Basis, role = "B" }, retry)).Error);
            var bib = timing.Snapshot!.StartOrder[0];
            var held = await Args(new { position = "start", bib });
            Assert.Equal(ControlErrors.Blocked, (await Send("expect", held)).Error?.Code);
            Assert.True(timing.IsHeld(0));
            var stale = await Args(new { position = "start" });
            await Change("resume", new { position = "start" });
            Assert.Equal(ControlErrors.Conflict, (await Send("hold", stale)).Error?.Code);
            await Change("expect", new { position = "start", bib });
            await Change("follow", new { enabled = true });
            await Change("simulation-clock", new { enabled = false });
            Assert.False(vm.Timing.IsSimulationClockRunning);
            var start = await Args(new { position = "start", role = "A", time = "11:12:13.1234567" });
            Assert.Null((await Send("pulse", start)).Error);
            Assert.Null((await Send("pulse", start)).Error);
            Assert.Equal(1, timing.SavedPackets);
            Assert.Equal(bib, Assert.Single(RaceFlow.OnCourse(timing.Snapshot!)).Bib);
            Assert.Equal(ControlErrors.Blocked, (await Send("stop", await Args())).Error?.Code);
            Assert.Equal(ControlErrors.Blocked, (await Send("restart", await Args(new { role = "B" }))).Error?.Code);
            Assert.True(timing.IsReceiving);
            await Change("pulse", new { position = "start", role = "B", time = "11:12:13.2250000" });
            await WaitTimingAsync(vm, () => vm.Timing.CanIgnoreBackupWarning);
            var clocks = await ControlCall(local, "timing.clocks", new { competition = "SL", run = 1, list });
            var key = clocks.Result!.Value.GetProperty("context").GetProperty("warnings").GetProperty("key").GetString();
            var ignore = await Args(new { warnings = "stale", basis = clocks.Basis });
            Assert.Equal(ControlErrors.Conflict, (await Send("ignore-warning", ignore)).Error?.Code);
            Assert.True(vm.Timing.CanIgnoreBackupWarning);
            Assert.Null((await Send("ignore-warning", await Args(new { warnings = key, basis = clocks.Basis }))).Error);
            Assert.False(vm.Timing.CanIgnoreBackupWarning);
            await Change("pulse", new { position = "start", role = "HandStart", time = "11:12:13.1610000" });
            await Change("pulse", new { position = "finish", role = "HandFinish", time = "11:13:13.1900000" });
            await Change("resume", new { position = "finish" });
            await Change("pulse", new { position = "finish", role = "A", time = "11:13:13.1334567" });
            Assert.Equal(6001L, timing.Snapshot!.Results.Single(x => x.Bib == bib).Hundredths);
            await Change("clear");
            var stop = await Args();
            Assert.Null((await Send("stop", stop)).Error);
            Assert.False(timing.IsActive);
            Assert.False(workspace.Auxiliary!.IsActive);
            Assert.Equal(3, (await workspace.ReadAuxiliaryTimingAsync(list)).Packets.Count);
            await Change("start");
            Assert.Null((await Send("stop", stop)).Error);
            Assert.True(timing.IsReceiving);
            Assert.True(timing.IsHeld(0));
            Assert.True(timing.IsHeld(1));
            await Change("stop");
            var pulses = await workspace.ReadTimingAsync(list);
            Assert.Equal(2, pulses.Packets.Count);
            Assert.Contains("11:12:13.1234567", System.Text.Encoding.ASCII.GetString(pulses.Packets[0].Bytes), StringComparison.Ordinal);

            // A second window changed the saved settings while this window still has the old editors.
            var changed = devices.Load()! with { BackupWarnings = new(70, 120, 6) };
            new TimingPreferencesStore(local).Save(changed);
            Assert.Equal(ControlErrors.Conflict, (await Send("open", await Args())).Error?.Code);
            Assert.False(timing.IsActive);
            vm.Timing.BackupStartWarningMilliseconds = 80;
            Assert.False(vm.Timing.SaveTimingSettings());
            Assert.Equal(80, vm.Timing.BackupStartWarningMilliseconds);
            Assert.Equal(70, devices.Load()!.BackupWarnings.StartWarningMilliseconds);
            Assert.Equal(ControlErrors.Blocked, (await Configure(90)).Error?.Code);
            Assert.Equal(ControlErrors.Blocked, (await Send("open", await Args())).Error?.Code);
            Assert.Equal(ControlErrors.Blocked, (await Send("start", await Args())).Error?.Code);
            Assert.False(timing.IsActive);
        }
        finally { Directory.Delete(root, true); }
    }
}
