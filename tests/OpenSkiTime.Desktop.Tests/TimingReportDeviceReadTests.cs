using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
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
    [AvaloniaFact]
    public async Task TimingReportDeviceReadUsesSharedReviewWritesNothingUntilOkAndKeepsSettings()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-device", Guid.NewGuid().ToString("N"));
        var preferences = Path.Combine(folder, "preferences");
        Directory.CreateDirectory(preferences);
        try
        {
            var file = Path.Combine(folder, "report.ost");
            var date = new DateOnly(2026, 10, 3);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var (competition, list) = await CreateTimedReportSeriesAsync(workspace, file, date);
            // Permanent role settings, including a B Clock. Reading a device in the report dialog must leave them unchanged.
            var store = new TimingPreferencesStore(preferences);
            var simulator = new TimingConnection(TimingSourceType.Simulator);
            var backup = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM5" };
            store.Save(new TimingRoleConfiguration([new(TimingRole.Start, simulator, 0), new(TimingRole.Finish, simulator, 1),
                new(TimingRole.BackupStart, backup, 0), new(TimingRole.BackupFinish, backup, 1)]));
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder),
                timingPreferencesStore: store, reportDefaultsStore: new TimingReportDefaultsStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Timing.TimingOperator = "Synthetic operator";
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            vm.TimingReport.ReportLevel = 3;
            Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
            var preferenceFiles = SnapshotFiles(preferences);
            var savedBefore = (await workspace.ReadTimingReportAsync(competition.Id))!;

            var replay = Path.Combine(folder, "b-clock.txt");
            await File.WriteAllTextAsync(replay, "TIMY: synthetic\r\n0001 C0 12:00:00.0123\r\n0002 C1 12:01:00.0456\r\nnot a timing line\r\n"
                + "0003 C0 12:02:00.0010\r\n0004 C1 12:03:00.0020\r\n", Encoding.ASCII);
            vm.TimingReport.ResetReportImport();
            vm.TimingReport.ReportImportRun = 1; vm.TimingReport.ReportImageRole = TimingReportImageRole.B;
            vm.TimingReport.ReportInputMode = TimingReportViewModel.ReportDeviceInputMode;
            Assert.Equal("2026-10-03", vm.TimingReport.ReportDeviceDate);
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.ReplayFileLabel; vm.TimingReport.ReportDeviceReplayPath = replay;
            await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
            await vm.TimingReport.ReportDeviceReadTask;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.False(vm.TimingReport.IsReportDeviceReading);
            Assert.Equal(4, vm.TimingReport.ReportImportPreview.Count(x => x.CanAccept));
            Assert.All(vm.TimingReport.ReportImportPreview, x => Assert.Equal(TimingReportImageRole.B, x.Role));
            var proposed = vm.TimingReport.ReportImportPreview.Single(x => x.Channel == 0 && x.Proposed.StartsWith("12:00", StringComparison.Ordinal));
            Assert.Equal("12:00:00.0123", proposed.Proposed); Assert.Equal("0001 C0 12:00:00.0123", proposed.SourceText);
            Assert.StartsWith("device:Replay file:Replay:", proposed.Stamp!.SourceReference, StringComparison.Ordinal);
            Assert.Contains(vm.TimingReport.ReportDeviceObservations, x => x.RawText.Contains("not a timing line", StringComparison.Ordinal));
            Assert.All(vm.TimingReport.ReportDeviceObservations, x => Assert.StartsWith("device:Replay file:Replay:", x.Provenance, StringComparison.Ordinal));
            await AssertReportUnchangedAsync();

            // Cancel / close discards everything read in the dialog.
            var dialog = new TimingReceiptDialog { DataContext = vm.TimingReport };
            dialog.Show(); dialog.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.True(dialog.FindControl<Grid>("ReportDevicePanel")!.IsVisible);
            dialog.Close(); Dispatcher.UIThread.RunJobs();
            Assert.Empty(vm.TimingReport.ReportImportPreview); Assert.Empty(vm.TimingReport.ReportDeviceObservations);
            Assert.Equal(TimingReportViewModel.ReportImageInputMode, vm.TimingReport.ReportInputMode);
            await AssertReportUnchangedAsync();

            // Hand start uses the same workflow with one channel; the role fixes the timing position.
            var hand = Path.Combine(folder, "hand-start.txt");
            await File.WriteAllTextAsync(hand, "0001 C2 12:00:00.12\r\n0002 C2 12:02:00.15\r\n", Encoding.ASCII);
            vm.TimingReport.ResetReportImport();
            vm.TimingReport.ReportImportRun = 1; vm.TimingReport.ReportImageRole = TimingReportImageRole.HandStart;
            vm.TimingReport.ReportInputMode = TimingReportViewModel.ReportDeviceInputMode;
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.ReplayFileLabel; vm.TimingReport.ReportDeviceReplayPath = hand; vm.TimingReport.ReportDeviceHandChannel = 2;
            await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
            await vm.TimingReport.ReportDeviceReadTask;
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, vm.TimingReport.ReportImportPreview.Count(x => x.CanAccept));
            Assert.All(vm.TimingReport.ReportImportPreview, x => { Assert.Equal(0, x.Channel); Assert.Equal(TimingReportImageRole.HandStart, x.Role); });
            vm.TimingReport.ResetReportImport();
            await AssertReportUnchangedAsync();

            // A Timy saved by an earlier version as a connection number is never read: it names no USB port.
            vm.TimingReport.ReportImportRun = 1; vm.TimingReport.ReportImageRole = TimingReportImageRole.B;
            vm.TimingReport.ReportInputMode = TimingReportViewModel.ReportDeviceInputMode;
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.TimyUsbLabel; vm.TimingReport.ReportDeviceUsbId = "1";
            await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.Contains("Choose the Timy again", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.False(vm.TimingReport.IsReportDeviceReading);
            vm.TimingReport.ReportDeviceUsbId = "";
            vm.TimingReport.ResetReportImport();

            // Only OK applies the reviewed selection, with device provenance in the audit reason.
            vm.TimingReport.ReportImportRun = 1; vm.TimingReport.ReportImageRole = TimingReportImageRole.B;
            vm.TimingReport.ReportInputMode = TimingReportViewModel.ReportDeviceInputMode;
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.ReplayFileLabel; vm.TimingReport.ReportDeviceReplayPath = replay;
            await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
            await vm.TimingReport.ReportDeviceReadTask;
            vm.TimingReport.ReportImportPreview.Last(x => x.Channel == 1).Accept = false;
            vm.TimingReport.ReportImportVerified = true;
            await vm.TimingReport.AcceptReportImageMatchesCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var accepted = (await workspace.ReadTimingReportAsync(competition.Id))!;
            Assert.Equal(3, accepted.Values.Associations.Count(x => x.Role == TimingReportImageRole.B));
            var startStamp = accepted.Values.Associations.Single(x => x.Role == TimingReportImageRole.B && x.Channel == 0
                && x.Stamp.Ticks == date.ToDateTime(new TimeOnly(12, 0)).Ticks + 123_000).Stamp;
            Assert.Equal(4, startStamp.Precision); Assert.True(startStamp.Verified);
            Assert.Equal(ReportTimeMethod.DeviceRead, ReportTimes.SourceOf(startStamp).Method);
            Assert.StartsWith("device:", ReportTimes.SourceOf(startStamp).Evidence, StringComparison.Ordinal);
            Assert.NotNull(ReportTimes.SourceOf(startStamp).ConfirmedAt);
            Assert.Equal("Operator verified device import (Replay file, b-clock.txt): " + vm.TimingReport.ReportChangeReason, accepted.Reason);
            Assert.Empty((await workspace.Auxiliary!.ReadAsync(list.Id)).Packets);
            Assert.Equal(preferenceFiles, SnapshotFiles(preferences));
            vm.TimingReport.ResetReportImport();

            // A device used by live capture is refused before the endpoint is opened.
            var reportRevision = accepted.Revision;
            await workspace.Timing!.SelectRunAsync(list.Id);
            await workspace.Timing.StartAsync(new SimulatorTimingSource(), new(TimingSourceTypes.Mt1SerialLabel, "COM9", date, Simulation: true), "Operator");
            vm.TimingReport.ReportImportRun = 1; vm.TimingReport.ReportImageRole = TimingReportImageRole.B;
            vm.TimingReport.ReportInputMode = TimingReportViewModel.ReportDeviceInputMode;
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.Mt1SerialLabel; vm.TimingReport.ReportDevicePort = "COM9";
            await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError); Assert.Contains("live timing (A)", vm.TimingReport.ReportImportStatus, StringComparison.Ordinal);
            Assert.False(vm.TimingReport.IsReportDeviceReading); Assert.Empty(vm.TimingReport.ReportDeviceObservations);
            await workspace.Timing.StopAsync();
            await workspace.Auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.B, new SimulatorTimingSource(),
                new(TimingSourceTypes.Mt1SerialLabel, "COM8", date), "Operator", live: true);
            try
            {
                vm.TimingReport.ReportDevicePort = "COM8";
                await vm.TimingReport.ReadReportDeviceCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError); Assert.Contains("live B Clock", vm.TimingReport.ReportImportStatus, StringComparison.Ordinal);
                Assert.False(vm.TimingReport.IsReportDeviceReading);
            }
            finally { await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B); }
            vm.TimingReport.ResetReportImport();
            Assert.Equal(reportRevision, (await workspace.ReadTimingReportAsync(competition.Id))!.Revision);
            Assert.Equal(preferenceFiles, SnapshotFiles(preferences));

            async Task AssertReportUnchangedAsync()
            {
                var saved = (await workspace.ReadTimingReportAsync(competition.Id))!;
                Assert.Equal(savedBefore.Revision, saved.Revision);
                Assert.Equal(JsonSerializer.Serialize(savedBefore.Values.Associations), JsonSerializer.Serialize(saved.Values.Associations));
                var auxiliary = await workspace.Auxiliary!.ReadAsync(list.Id);
                Assert.Empty(auxiliary.Sessions); Assert.Empty(auxiliary.Packets);
                Assert.Empty(await workspace.ReadTimingReportImagesAsync(competition.Id));
                Assert.All(vm.TimingReport.ReportEvidence, x => { Assert.Empty(x.BStart); Assert.Empty(x.BFinish); Assert.Empty(x.HandStart); });
                Assert.Equal(preferenceFiles, SnapshotFiles(preferences));
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [AvaloniaFact]
    public void TimingObservationDialogRendersImageAndDeviceInputs()
    {
        using var vm = new DesktopViewModels(new SeriesWorkspace(new SqliteSeriesFileStore()),
            new FileDialogsStub { NewPath = "unused", OpenPath = "unused", BackupPath = "unused" },
            timingPreferencesStore: new TimingPreferencesStore(Path.Combine(Path.GetTempPath(), "openskitime-unused-" + Guid.NewGuid().ToString("N"))));
        var window = new TimingReceiptDialog { DataContext = vm.TimingReport };
        window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal("Read timing observations", window.Title);
            Assert.Equal(TimingReportViewModel.ReportImageInputMode, vm.TimingReport.ReportInputMode);
            var imagePanel = window.FindControl<Grid>("ReportImagePanel")!;
            var devicePanel = window.FindControl<Grid>("ReportDevicePanel")!;
            Assert.True(imagePanel.IsVisible); Assert.False(devicePanel.IsVisible);
            Assert.True(window.FindControl<Button>("OpenReceiptImagesButton")!.IsVisible);

            window.FindControl<ComboBox>("ReportInputModePicker")!.SelectedItem = TimingReportViewModel.ReportDeviceInputMode;
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal(TimingReportViewModel.ReportDeviceInputMode, vm.TimingReport.ReportInputMode);
            Assert.False(imagePanel.IsVisible); Assert.True(devicePanel.IsVisible); Assert.True(devicePanel.Bounds.Width >= 240);
            Assert.False(window.FindControl<Button>("OpenReceiptImagesButton")!.IsVisible);
            Assert.Equal(TimingSourceTypes.DeviceRead.Select(TimingSourceTypes.Label), vm.TimingReport.ReportDeviceSources);
            Assert.True(window.FindControl<StackPanel>("ReportDeviceUsbFields")!.IsVisible);
            Assert.False(window.FindControl<StackPanel>("ReportDeviceSerialFields")!.IsVisible);
            Assert.True(window.FindControl<ComboBox>("ReportDeviceStartChannelPicker")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<ComboBox>("ReportDeviceHandChannelPicker")!.IsEffectivelyVisible);
            vm.TimingReport.ReportDeviceSource = TimingSourceTypes.ReplayFileLabel;
            vm.TimingReport.ReportImageRole = TimingReportImageRole.HandFinish;
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<StackPanel>("ReportDeviceReplayFields")!.IsVisible);
            Assert.False(window.FindControl<StackPanel>("ReportDeviceUsbFields")!.IsVisible);
            Assert.False(window.FindControl<StackPanel>("ReportDeviceAlgeFields")!.IsVisible);
            Assert.True(window.FindControl<ComboBox>("ReportDeviceHandChannelPicker")!.IsEffectivelyVisible);
            Assert.Equal(1, vm.TimingReport.ReportDeviceHandChannel);
            Assert.True(window.FindControl<Button>("ReadReportDeviceButton")!.IsEffectivelyEnabled);
            Assert.False(window.FindControl<Button>("StopReportDeviceButton")!.IsEffectivelyEnabled);
            Assert.Equal(["TIME", "POSITION", "KIND", "RAW", "PROVENANCE"],
                window.FindControl<DataGrid>("ReportDeviceGrid")!.Columns.Select(x => (string)x.Header));
            var output = Environment.GetEnvironmentVariable("OPENSKITIME_REPORT_VISUAL_DIR");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)window.Width, (int)window.Height), new Avalonia.Vector(96, 96));
                bitmap.Render(window); bitmap.Save(Path.Combine(output, "timing-observation-device-dialog.png"), PngBitmapEncoderOptions.Default);
            }
        }
        finally { window.Close(); }
    }

    private static Dictionary<string, string> SnapshotFiles(string directory) => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(x => x, x => Convert.ToHexString(File.ReadAllBytes(x)), StringComparer.Ordinal)
        : [];

    private static async Task<(CompetitionDetails Competition, StartListRevision List)> CreateTimedReportSeriesAsync(
        SeriesWorkspace workspace, string file, DateOnly date)
    {
        var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991");
        var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [values]);
        var competition = series.Competitions[0];
        var revision = series.Revision;
        var entrants = new List<DrawEntrant>();
        for (var i = 1; i <= 2; i++)
        {
            var athlete = new CompetitorValues("SYNTHETIC" + i, "Racer", 2000, "90000" + i, "FIN", "Test", Gender.Male);
            var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
            revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, i * 10));
        }
        var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Male, entrants, new("1327", date, date), new(), "report-device");
        var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Synthetic draw", DateTimeOffset.UtcNow))).Revisions);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var simulator = new SimulatorTimingSource();
        await timing.StartAsync(simulator, new("Synthetic", "Test", date, Simulation: true), "Operator");
        foreach (var entry in plan.Entries)
        {
            var start = TimeSpan.FromHours(12).Ticks + (entry.Position - 1) * 2 * TimeSpan.TicksPerMinute;
            await timing.ArmAsync(entry.Bib, null); await simulator.PulseAsync(0, start);
            await ReportUntilStatus(timing, entry.Bib, TimingStatus.OnCourse);
            await timing.ArmAsync(null, entry.Bib); await simulator.PulseAsync(1, start + TimeSpan.TicksPerMinute);
            await ReportUntilStatus(timing, entry.Bib, TimingStatus.Finished);
        }
        await timing.StopAsync();
        return (competition, list);
    }
}
