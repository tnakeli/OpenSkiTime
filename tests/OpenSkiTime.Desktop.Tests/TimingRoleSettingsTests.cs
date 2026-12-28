using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // Primary timing on the simulator with one intermediate role per channel, all on the Start connection.
    private static void UseSimulatorTiming(DesktopViewModels vm, params int[] intermediateChannels)
    {
        vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.SimulatorLabel;
        while (vm.TimingSettings.HasTimingIntermediateRoles) { vm.TimingSettings.RemoveTimingIntermediateCommand.Execute(null); }
        foreach (var channel in intermediateChannels)
        {
            vm.TimingSettings.AddTimingIntermediateCommand.Execute(null);
            vm.TimingSettings.TimingIntermediateRoles[^1].Channel = channel;
        }
        Assert.Equal(intermediateChannels.Length, vm.TimingSettings.TimingIntermediateRoles.Count);
    }

    [Fact]
    public void TimingRoleSourceListsOfferEverySourceIncludingTheSimulatorForBClock()
    {
        string[] primary = ["Timy 2/3 · USB", "MT1 · USB / serial", "MT1 · ALGE Results", "Simulator", "Replay file"];
        Assert.Equal(primary, new TimingRoleEditor(TimingRole.Start).Sources);
        var start = new TimingRoleEditor(TimingRole.Start);
        Assert.Equal(primary, new TimingRoleEditor(TimingRole.Intermediate(1), start).Sources);
        Assert.Equal(primary, new TimingRoleEditor(TimingRole.BackupStart).Sources);
        Assert.Equal(primary, new TimingRoleEditor(TimingRole.BackupFinish).Sources);
    }

    [AvaloniaFact]
    public async Task TimingSettingsSaveAndReloadRolesIntermediatesAndBClockThroughTheUi()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-timing-roles", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences);
            vm.TimingSettings.LoadTimingPreferences();
            Assert.False(vm.TimingSettings.HasTimingMigrationNotes);
            Assert.Equal(TimingSourceTypes.TimyUsbLabel, vm.TimingSettings.TimingStartRole.Source);
            Assert.True(vm.TimingSettings.TimingFinishRole.UsesLeaderConnection);
            Assert.False(vm.TimingSettings.HasBackupClockRoles);
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.Mt1SerialLabel;
                vm.TimingSettings.TimingStartRole.Port = "COM7"; vm.TimingSettings.TimingStartRole.BaudRate = 19200;
                PressSettingsControl(window, VisibleButton(window, "Add intermediate"));
                PressSettingsControl(window, VisibleButton(window, "Add intermediate"));
                Assert.Equal([2, 3], vm.TimingSettings.TimingIntermediateRoles.Select(x => x.Channel));
                vm.TimingSettings.TimingIntermediateRoles[1].Channel = 4;
                PressSettingsControl(window, VisibleButton(window, "Add B Clock"));
                Assert.Equal(2, vm.TimingSettings.BackupTimingRoles.Count);
                Assert.Contains(TimingSourceTypes.SimulatorLabel, vm.TimingSettings.BackupTimingRoles[0].Sources); // training B; rejected beside real A on save
                vm.TimingSettings.BackupTimingRoles[0].UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&SYNTHETIC-B";
                vm.Timing.BackupStartWarningMilliseconds = 2; vm.Timing.BackupFinishWarningMilliseconds = 20; vm.Timing.BackupMissingGraceSeconds = 7;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var rows = window.GetVisualDescendants().OfType<ItemsControl>().Single(x => x.Name == "PrimaryTimingRolesList");
                Assert.Equal(4, rows.GetVisualDescendants().OfType<ComboBox>().Count(x => x.IsEffectivelyVisible && x.Name == "RoleChannelPicker"));
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => x.Content is "Save timing settings" or "Connect" or "Set up USB library");
                CaptureSettingsWindow(window, 1100, 900, "timing-roles-b-clock");

                var saved = preferences.Load()!;
                Assert.Equal(TimingSourceType.Mt1Serial, saved.Start!.Connection.Source);
                Assert.Equal("COM7", saved.Start.Connection.Port);
                Assert.Equal(19200, saved.Start.Connection.BaudRate);
                Assert.Equal((0, 1), (saved.Start.Channel, saved.Finish!.Channel));
                Assert.Equal([2, 4], saved.Intermediates.Select(x => x.Channel));
                Assert.All(saved.Assignments.Where(x => x.Role.IsPrimary), x => Assert.Equal(saved.Start.Connection, x.Connection));
                Assert.Equal(@"USB\VID_0C4A&PID_088B\SYNTHETIC&0&SYNTHETIC-B", saved.BackupStart!.Connection.UsbId);
                Assert.Equal(saved.BackupStart.Connection, saved.BackupFinish!.Connection);
                Assert.Equal(new BackupClockWarnings(2, 20, 7), saved.BackupWarnings);
                var compiled = Assert.Single(saved.PrimaryCapture(new DateOnly(2026, 10, 4))).Options;
                Assert.Equal(("MT1 · USB / serial", "COM7", 0, 1), (compiled.Device, compiled.Endpoint, compiled.StartChannel, compiled.FinishChannel));
                Assert.Equal([2, 4], compiled.IntermediateChannels);

                // Two roles on the same device cannot share one channel; the saved file stays unchanged.
                vm.TimingSettings.TimingIntermediateRoles[1].Channel = 2;
                Assert.False(vm.Timing.SaveTimingSettings());
                Assert.StartsWith("Not saved · ", vm.Timing.TimingSettingsStatus, StringComparison.Ordinal);
                Assert.Equal([2, 4], preferences.Load()!.Intermediates.Select(x => x.Channel));
                vm.TimingSettings.TimingIntermediateRoles[1].Channel = 4;
                // Any device can serve any role: Intermediate 1 on its own Timy alongside the serial MT1.
                vm.TimingSettings.TimingIntermediateRoles[0].UsesLeaderConnection = false;
                vm.TimingSettings.TimingIntermediateRoles[0].Source = TimingSourceTypes.TimyUsbLabel;
                Assert.False(vm.Timing.SaveTimingSettings());
                Assert.StartsWith("Not saved · ", vm.Timing.TimingSettingsStatus, StringComparison.Ordinal); // A Timy without an explicit ID is ambiguous next to the B Clock Timy.
                vm.TimingSettings.TimingIntermediateRoles[0].UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&SPLIT-1";
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => x.Content is "Save timing settings" or "Connect" or "Set up USB library");
                var split = preferences.Load()!;
                Assert.Equal(@"USB\VID_0C4A&PID_088B\SYNTHETIC&0&SPLIT-1", split.Intermediates[0].Connection.UsbId);
                Assert.Equal(2, split.PrimaryCapture(new DateOnly(2026, 10, 4)).Count);
                vm.TimingSettings.TimingIntermediateRoles[0].UsesLeaderConnection = true;
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => x.Content is "Save timing settings" or "Connect" or "Set up USB library");
            }
            finally { window.Close(); }

            using var reloaded = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences);
            reloaded.TimingSettings.LoadTimingPreferences();
            Assert.Equal(TimingSourceTypes.Mt1SerialLabel, reloaded.TimingSettings.TimingStartRole.Source);
            Assert.Equal("COM7", reloaded.TimingSettings.TimingStartRole.Port);
            Assert.True(reloaded.TimingSettings.TimingFinishRole.UsesLeaderConnection);
            Assert.All(reloaded.TimingSettings.TimingIntermediateRoles, x => Assert.True(x.UsesLeaderConnection));
            Assert.Equal([2, 4], reloaded.TimingSettings.TimingIntermediateRoles.Select(x => x.Channel));
            Assert.Equal(@"USB\VID_0C4A&PID_088B\SYNTHETIC&0&SYNTHETIC-B", reloaded.TimingSettings.BackupTimingRoles[0].UsbId);
            Assert.True(reloaded.TimingSettings.BackupTimingRoles[1].UsesLeaderConnection);
            Assert.Equal((2, 20, 7), (reloaded.Timing.BackupStartWarningMilliseconds, reloaded.Timing.BackupFinishWarningMilliseconds,
                reloaded.Timing.BackupMissingGraceSeconds));

            // B Clock is optional and can be cleared.
            await reloaded.TimingSettings.ClearBackupClockCommand.ExecuteAsync(null);
            await reloaded.TimingSettings.RemoveTimingIntermediateCommand.ExecuteAsync(null);
            Assert.True(reloaded.Timing.SaveTimingSettings(), reloaded.Timing.TimingSettingsStatus);
            Assert.False(reloaded.Window.IsError, reloaded.Window.StatusMessage);
            var cleared = preferences.Load()!;
            Assert.False(cleared.HasBackupClock);
            Assert.Single(cleared.Intermediates);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task MigratedFormerTimingSettingsShowNotesUntilSaved()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-timing-migration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "timing-settings.json"),
                """{"Source":"MT1 · USB / serial","Port":"COM3","UsbId":"","Baud":38400,"StartChannel":0,"FinishChannel":1,"IntermediateChannels":"2","Firmware":"Not queried"}""");
            await File.WriteAllTextAsync(Path.Combine(root, "auxiliary-settings.json"),
                """{"Source":"MT1 · USB / serial","Port":"COM4","UsbId":"","Baud":38400,"StartChannel":0,"FinishChannel":1,"Firmware":"Not queried","StartDevice":"","FinishDevice":"","Username":"","BackupStartWarningMilliseconds":3}""");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var preferences = new TimingPreferencesStore(root);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root), timingPreferencesStore: preferences);
            vm.TimingSettings.LoadTimingPreferences();
            Assert.True(vm.TimingSettings.HasTimingMigrationNotes);
            Assert.Contains("B Clock", vm.TimingSettings.TimingMigrationNotes, StringComparison.Ordinal);
            Assert.Equal("COM3", vm.TimingSettings.TimingStartRole.Port);
            Assert.Equal(2, Assert.Single(vm.TimingSettings.TimingIntermediateRoles).Channel);
            Assert.Equal("COM4", vm.TimingSettings.BackupTimingRoles[0].Port);
            Assert.Equal(3, vm.Timing.BackupStartWarningMilliseconds);
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                SelectTimingSettingsTab(window);
                var notes = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "TimingMigrationNotesText");
                Assert.True(notes.IsEffectivelyVisible);
                // Reviewing the tab is enough: leaving it stores the migrated settings.
                vm.Navigation.ShowSeriesCommand.Execute(null);
                await vm.Timing.TimingListeningTask;
                Assert.False(vm.TimingSettings.HasTimingMigrationNotes);
                window.UpdateLayout();
                Assert.False(notes.IsEffectivelyVisible);
                Assert.True(File.Exists(Path.Combine(root, "timing-roles.json")));
                Assert.True(File.Exists(Path.Combine(root, "timing-settings.json"))); // former files are left unchanged
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task BClockIsOptionalAndItsFailureNeverPreventsPrimaryCapture()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-bclock-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (workspace, vm) = await CreateTimingRunAsync(root);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                // No B Clock: neutral status, no warnings, A connects and captures.
                UseSimulatorTiming(vm);
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await vm.Timing.BackupClockTask;
                Assert.Equal(BackupClockHealth.NotConfigured, vm.Timing.BackupClockHealth);
                Assert.Equal("B Clock · not configured", vm.Timing.BackupClockStatusText);
                Assert.False(vm.Timing.HasBackupClockProblem);
                Assert.Equal("", vm.Timing.BackupWarning);
                window.UpdateLayout();
                var badge = view.FindControl<Border>("BackupClockStatusBadge")!;
                Assert.Equal("B Clock · not configured", view.FindControl<TextBlock>("BackupClockStatusText")!.Text);
                Assert.DoesNotContain("backupClockProblem", badge.Classes);
                await PulseStartAsync(vm, workspace, vm.Timing.TimingRows[0].Bib, "12:00:00.0000");
                await vm.Timing.StopTimingAsync();

                // B configured as a replay file that does not exist: A still connects and captures; B reports the failure only.
                await vm.TimingSettings.AddBackupClockCommand.ExecuteAsync(null);
                vm.TimingSettings.BackupTimingRoles[0].Source = TimingSourceTypes.ReplayFileLabel;
                vm.TimingSettings.BackupTimingRoles[0].ReplayPath = Path.Combine(root, "missing-b.txt");
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await vm.Timing.BackupClockTask;
                vm.Timing.RefreshTiming();
                Assert.Equal(BackupClockHealth.DeviceUnavailable, vm.Timing.BackupClockHealth);
                Assert.Contains("connect failed", vm.Timing.BackupClockStatusText, StringComparison.Ordinal);
                Assert.True(vm.Timing.HasBackupClockProblem);
                Assert.False(workspace.Auxiliary!.State(AuxiliaryTimingRole.B).IsActive);
                window.UpdateLayout();
                Assert.Contains("backupClockProblem", badge.Classes);
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-b-clock-problem.png");
                await PulseStartAsync(vm, workspace, vm.Timing.TimingRows[1].Bib, "12:00:30.0000");
                await vm.Timing.StopTimingAsync();
                await vm.Timing.BackupClockTask;

                // An invalid B configuration (same channel twice) is also isolated from A.
                vm.TimingSettings.BackupTimingRoles[0].ReplayPath = Path.Combine(root, "b.txt");
                await File.WriteAllTextAsync(vm.TimingSettings.BackupTimingRoles[0].ReplayPath, " 0001 C0 12:00:00.0002\r");
                vm.TimingSettings.BackupTimingRoles[1].Channel = 0;
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await vm.Timing.BackupClockTask;
                Assert.Equal(BackupClockHealth.DeviceUnavailable, vm.Timing.BackupClockHealth);
                await vm.Timing.StopTimingAsync();
                await vm.Timing.BackupClockTask;

                // A working B replay connects live alongside A, follows the active run and stops with A.
                vm.TimingSettings.BackupTimingRoles[1].Channel = 1;
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                var aObservations = workspace.Timing!.Snapshot!.Observations.Count;
                await vm.Timing.BackupClockTask;
                await WaitTimingAsync(vm, () => workspace.Auxiliary.State(AuxiliaryTimingRole.B).SavedPackets >= 1);
                var state = workspace.Auxiliary.State(AuxiliaryTimingRole.B);
                Assert.True(state.IsActive);
                Assert.True(state.Live);
                Assert.Equal(workspace.Timing.ListId, state.ListId);
                Assert.True(vm.Timing.IsBackupClockActive);
                Assert.True(vm.Timing.CanShowBackup);
                Assert.NotEqual(BackupClockHealth.DeviceUnavailable, vm.Timing.BackupClockHealth);
                Assert.False(vm.Timing.HasBackupClockProblem, vm.Timing.BackupClockStatusText);
                Assert.Equal(aObservations, workspace.Timing.Snapshot!.Observations.Count); // B input never enters A timing
                await vm.Timing.StopTimingAsync();
                await vm.Timing.BackupClockTask;
                Assert.False(workspace.Auxiliary.State(AuxiliaryTimingRole.B).IsActive);
                Assert.Equal("B Clock · starts with timing", vm.Timing.BackupClockStatusText);
                Assert.False(vm.Timing.HasBackupClockProblem);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task PrimaryReplaySourceStillCapturesThroughRoleSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-replay-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (workspace, vm) = await CreateTimingRunAsync(root);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            var replay = Path.Combine(root, "a.txt");
            await File.WriteAllTextAsync(replay, " 0001 C0 12:00:00.0000\r 0002 C1 12:01:00.5000\r");
            vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.ReplayFileLabel;
            vm.TimingSettings.TimingStartRole.ReplayPath = replay;
            await vm.Timing.StartTimingAsync();
            Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
            Assert.Equal(TimingSourceTypes.ReplayFileLabel, workspace.Timing!.LastCaptureOptions!.Device);
            Assert.True(workspace.Timing.IsSimulation);
            await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 2);
            Assert.Equal([0, 1], workspace.Timing.Snapshot!.Observations.Select(x => x.Observation.Channel ?? -1));
            // Live capture follows the file: a line appended by another process while connected is captured too.
            await using (var writer = new FileStream(replay, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            { await writer.WriteAsync(System.Text.Encoding.ASCII.GetBytes(" 0003 C0 12:02:00.0000\r")); }
            await WaitTimingAsync(vm, () => workspace.Timing.Snapshot!.Observations.Count == 3);
            Assert.Equal([0, 1, 0], workspace.Timing.Snapshot!.Observations.Select(x => x.Observation.Channel ?? -1));
            await vm.Timing.StopTimingAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Button VisibleButton(Window window, string label) => window.GetVisualDescendants().OfType<Button>()
        .Single(x => Equals(x.Content, label) && x.IsEffectivelyVisible);

    private static async Task PulseStartAsync(DesktopViewModels vm, SeriesWorkspace workspace, int bib, string time)
    {
        await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
        if (workspace.Timing!.IsHeld(0)) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start"); }
        await workspace.Timing.ArmAsync(bib, workspace.Timing.ArmedFinish);
        vm.Timing.SimulationTime = time;
        await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
        await WaitTimingAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "On course");
    }

    private static async Task<(SeriesWorkspace Workspace, DesktopViewModels Vm)> CreateTimingRunAsync(string root, TimeProvider? timeProvider = null, UpdateClient? updateClient = null,
        AutomaticBackupPreferencesStore? backupPreferencesStore = null, IAlgeDriverSetup? algeDriverSetup = null,
        UiPreferencesStore? uiPreferencesStore = null, TimingPreferencesStore? timingPreferencesStore = null)
    {
        var file = Path.Combine(root, "Synthetic-BClock.ost");
        var cache = new FisLocalStore(root);
        await cache.SaveListAsync(SyntheticFisArchive());
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
        var date = new DateOnly(2026, 9, 27);
        var series = await workspace.CreateAsync(file, new("Synthetic B race", "Test slope", "Test club", date, date, "FIN", "2026/27"));
        series = await workspace.SaveCompetitionAsync(null, new("Slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
        var competition = series.Competitions[0];
        var revision = series.Revision;
        for (var i = 0; i < 6; i++)
        {
            revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Test club", Gender.Female),
                competition.Id, true, null, revision)).Revision;
        }
        await SaveCachedFisPointsAsync(workspace, cache);
        var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
            fisStore: cache, recentSeriesStore: new RecentSeriesStore(root), timeProvider: timeProvider, updateClient: updateClient,
            backupPreferencesStore: backupPreferencesStore, algeDriverSetup: algeDriverSetup, uiPreferencesStore: uiPreferencesStore, timingPreferencesStore: timingPreferencesStore);
        await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
        await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
        await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        vm.Timing.FollowTimingOrder = false;
        return (workspace, vm);
    }
}
