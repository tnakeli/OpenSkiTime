using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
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
    [AvaloniaFact]
    public async Task TimingReportPlacesAReconnectedBFinishOnTheSameDayAsTheMidnightFinish()
    {
        var root = Directory.CreateTempSubdirectory("openskitime-midnight-").FullName;
        try
        {
            var date = new DateOnly(2026, 10, 3);
            var file = Path.Combine(root, "midnight.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"),
                [new("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991")]);
            var competition = series.Competitions[0];
            var athlete = new CompetitorValues("SYNTHETIC", "Racer", 2000, "900001", "FIN", "Test", Gender.Male);
            var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, series.Revision);
            var plan = FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Male, [new(saved.Value.Id, athlete, 10)],
                new("1327", date, date), new(), "midnight");
            var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, saved.Revision, "Operator", "Synthetic draw",
                new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.Zero)))).Revisions);
            var timing = workspace.Timing!;
            var bib = Assert.Single(plan.Entries).Bib;
            await timing.SelectRunAsync(list.Id);
            var a = new SimulatorTimingSource();
            await timing.StartAsync(a, new("Synthetic", "Test", date), "Operator");
            await timing.ArmAsync(bib, null);
            await a.PulseAndSaveAsync(0, new TimeOnly(23, 59, 50).Ticks, TestContext.Current.CancellationToken);
            await timing.ArmAsync(null, bib);
            await a.PulseAndSaveAsync(1, new TimeOnly(0, 0, 20).Ticks, TestContext.Current.CancellationToken);
            await timing.StopAsync();
            var b = new SimulatorTimingSource();
            await workspace.Auxiliary!.StartAsync(list.Id, AuxiliaryTimingRole.B, b, new("Synthetic B", "Test B", date), "Operator");
            await b.PulseAndSaveAsync(1, new TimeOnly(0, 0, 20).Ticks, TestContext.Current.CancellationToken);
            await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);

            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(root), recentSeriesStore: new RecentSeriesStore(root), reportDefaultsStore: new TimingReportDefaultsStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var row = Assert.Single(vm.TimingReport.ReportEvidence);
            var expected = date.AddDays(1).ToDateTime(new TimeOnly(0, 0, 20)).Ticks;
            Assert.Equal(expected, row.AFinishStamp!.Ticks);
            Assert.NotNull(row.OriginalBFinish);
            Assert.Equal(expected, row.OriginalBFinish.Ticks);
            Assert.StartsWith("00:00:20.", row.BFinish, StringComparison.Ordinal);
            Assert.Null(row.BFinishIssue);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task TimingReportImportsActualReceiptImagesRequiresReviewAndReopensExactAcceptedValues()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "report.ost");
            var date = new DateOnly(2026, 10, 3);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991",
                Calendar: new(2027, "Test slope", "FIN", "NJR", "M"));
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
            var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Male, entrants, new("1327", date, date), new(), "report-ui");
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
            var originalResults = timing.Snapshot!.Results.Select(x => x.Hundredths).ToArray();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder),
                reportDefaultsStore: new TimingReportDefaultsStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Timing.TimingOperator = "Synthetic operator";
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage); Assert.Equal(2, vm.TimingReport.ReportEvidence.Count);
            // The FIS category NJR gives timing level 3 without choosing it.
            Assert.Equal(3, vm.TimingReport.ReportLevel);
            Assert.Equal(3, vm.TimingReport.ReportLevelChoice!.Level);
            vm.TimingReport.ReportEvidence[0].HandStart = "12:00:00.12";
            Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var oldReport = (await workspace.ReadTimingReportAsync(competition.Id))!.Values;
            await workspace.SaveTimingReportAsync(oldReport with
            {
                Runs = oldReport.Runs.Select(r => r with { AllResultsA = true,
                    MissedA = [new TimingReportMissed(999, "Synthetic historical row", "Manual")] }).ToArray()
            }, (await workspace.ReadAsync()).Revision, "Synthetic operator", "Synthetic historical draft", DateTimeOffset.UtcNow);
            await vm.TimingReport.LoadTimingReportCommand.ExecuteAsync(null);
            Assert.Empty(vm.TimingReport.ReportMissed);
            Assert.False(vm.TimingReport.CanAddReportReplacement);
            vm.TimingReport.AddReportReplacementCommand.Execute(null);
            Assert.Empty(vm.TimingReport.ReportMissed);
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "timing-receipt.png");
            var middle = new TimingReportEvidenceRow { Run = 1, Bib = 999,
                AStartStamp = vm.TimingReport.ReportEvidence[0].AStartStamp, AFinishStamp = vm.TimingReport.ReportEvidence[0].AFinishStamp };
            // An unrelated racer with identical A timestamps must not make report
            // first/last receipt matches ambiguous or appear in the dialog.
            vm.TimingReport.ReportEvidence.Add(middle);
            vm.TimingReport.ReportImageRole = TimingReportImageRole.B; vm.TimingReport.ReportImportRun = 1;
            await vm.TimingReport.ImportReportImagesAsync([fixture, fixture]);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, vm.TimingReport.ReportImages.Count); Assert.Equal(4, vm.TimingReport.ReportImportPreview.Count(x => x.CanAccept));
            Assert.DoesNotContain(vm.TimingReport.ReportImportPreview, x => x.Bib == 999);
            vm.TimingReport.ReportEvidence.Remove(middle);
            Assert.All(vm.TimingReport.ReportEvidence, x => { Assert.Empty(x.BStart); Assert.Empty(x.BFinish); });
            Assert.Empty(await workspace.ReadTimingReportImagesAsync(competition.Id));
            await vm.TimingReport.AcceptReportImageMatchesCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError); Assert.Contains("confirm", vm.Window.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Single((await workspace.ReadTimingReportAsync(competition.Id))!.Values.Associations);
            vm.TimingReport.ReportImportPreview.Last(x => x.Channel == 1).Accept = false;
            vm.TimingReport.ReportImportVerified = true;

            var window = new Window { Width = 1280, Height = 850, Content = new TimingReportView { DataContext = vm.TimingReport } };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            try
            {
                var view = (TimingReportView)window.Content;
                Assert.Null(view.FindControl<Button>("AcceptReportImagesButton"));
                await CaptureReportTabs(window, view);
                view.FindControl<TabControl>("TimingReportTabs")!.SelectedIndex = 1;
                vm.TimingReport.ReportImageOriginalSize = true;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var dialog = new TimingReceiptDialog { DataContext = vm.TimingReport };
                dialog.Show(window); dialog.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var imageScroll = dialog.FindControl<ScrollViewer>("ReportImageScroll")!;
                Assert.True(imageScroll.Extent.Width > imageScroll.Viewport.Width);
                vm.TimingReport.ReportImageOriginalSize = false;
                vm.TimingReport.ReportImportVerified = false;
                dialog.FindControl<Button>("AcceptReportImagesButton")!
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await ReportUntil(() => !vm.TimingReport.IsReportBusy && vm.TimingReport.ReportImportPreview.Count == 0);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Empty(vm.TimingReport.ReportImages); Assert.Null(vm.TimingReport.ReportImagePreview);
                var accepted = (await workspace.ReadTimingReportAsync(competition.Id))!.Values;
                Assert.Equal(4, accepted.Associations.Length);
                Assert.Equal(3, accepted.Associations.Count(x => x.Role == TimingReportImageRole.B));
                var typed = Assert.Single(accepted.Associations, x => x.Role == TimingReportImageRole.HandStart).Stamp;
                Assert.Equal(ReportTimeMethod.Operator, ReportTimes.SourceOf(typed).Method);
                Assert.False(typed.Verified); // Accepting B readings cannot confirm an unrelated hand time.
                Assert.Null(ReportTimes.SourceOf(typed).ConfirmedAt);
                Assert.All(accepted.Associations.Where(x => x.Role == TimingReportImageRole.B), x =>
                {
                    Assert.True(x.Stamp.Verified);
                    var source = ReportTimes.SourceOf(x.Stamp);
                    Assert.Equal(ReportTimeMethod.Receipt, source.Method);
                    Assert.StartsWith("sha256:", source.Evidence, StringComparison.Ordinal);
                    Assert.Equal(workspace.Session.Operator, source.EnteredBy);
                    Assert.Equal(source.EnteredBy, source.ConfirmedBy);
                    Assert.NotNull(source.ConfirmedAt);
                });
                Assert.False(accepted.Reviewed); Assert.False(accepted.CertifyFis);
                Assert.Equal(originalResults, TimingReplay.Restore(await workspace.ReadTimingAsync(list.Id), new AlgeDecoderFactory()).Results.Select(x => x.Hundredths));
                await vm.TimingReport.LoadTimingReportCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal(2, vm.TimingReport.ReportEvidence.Count(x => x.BStart.Length > 0));
                Assert.Single(vm.TimingReport.ReportEvidence, x => x.BFinish.Length > 0);
                Assert.Equal("12:00:00.12", vm.TimingReport.ReportEvidence[0].HandStart);
                vm.TimingReport.ResetReportImport();
                Assert.Empty(vm.TimingReport.ReportImages); Assert.Null(vm.TimingReport.ReportImagePreview);
                Assert.Empty(vm.TimingReport.ReportImportPreview);
                Assert.Empty(await workspace.ReadTimingReportImagesAsync(competition.Id));
                await vm.TimingReport.ImportReportImagesAsync([fixture]);
                await vm.TimingReport.RebuildReportReceiptMatchesAsync();
                vm.TimingReport.ReportImportVerified = true;
                await vm.TimingReport.AcceptReportImageMatchesCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal(5, (await workspace.ReadTimingReportAsync(competition.Id))!.Values.Associations.Length);
                var beforeCancel = (await workspace.ReadTimingReportAsync(competition.Id))!.Revision;
                await vm.TimingReport.ImportReportImagesAsync([fixture]);
                var cancelled = new TimingReceiptDialog { DataContext = vm.TimingReport };
                cancelled.Show(window);
                cancelled.Close();
                Assert.Empty(vm.TimingReport.ReportImages); Assert.Empty(vm.TimingReport.ReportImportPreview);
                Assert.Null(vm.TimingReport.ReportImagePreview);
                Assert.Empty(await workspace.ReadTimingReportImagesAsync(competition.Id));
                Assert.Equal(beforeCancel, (await workspace.ReadTimingReportAsync(competition.Id))!.Revision);

                // Clicking a clock opens an empty dialog without a file picker first.
                var readButton = view.GetVisualDescendants().OfType<Button>().First(x => Equals(x.Tag, "B"));
                readButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var emptyDialog = Assert.IsType<TimingReceiptDialog>(Assert.Single(window.OwnedWindows));
                Assert.Empty(vm.TimingReport.ReportImages); Assert.Empty(vm.TimingReport.ReportImportPreview);
                Assert.NotNull(emptyDialog.FindControl<Button>("OpenReceiptImagesButton"));
                Assert.DoesNotContain(emptyDialog.GetVisualDescendants().OfType<TextBox>(),
                    x => x.PlaceholderText is "Operator" or "Reason for change");

                await vm.TimingReport.ImportReportImageBytesAsync(await File.ReadAllBytesAsync(fixture), "Clipboard.png");
                Assert.Equal(4, vm.TimingReport.ReportImportPreview.Count);
                Assert.All(vm.TimingReport.ReportImportPreview, x => Assert.NotEmpty(x.Sample));
                Assert.DoesNotContain(emptyDialog.FindControl<DataGrid>("ReportImportGrid")!.Columns,
                    x => Equals(x.Header, "BIB"));
                var all = emptyDialog.FindControl<CheckBox>("SelectAllReceiptMatches")!;
                all.IsChecked = true; all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(CheckBox.ClickEvent));
                Assert.All(vm.TimingReport.ReportImportPreview, x => Assert.Equal(x.CanAccept, x.Accept));
                emptyDialog.Close();
                Assert.Empty(vm.TimingReport.ReportImages); Assert.Empty(await workspace.ReadTimingReportImagesAsync(competition.Id));

                vm.TimingReport.ReportRuns[0].AllResultsA = false;
                vm.TimingReport.AddReportReplacementCommand.Execute(null);
                var replacement = Assert.Single(vm.TimingReport.ReportMissed);
                replacement.Bib = plan.Entries[0].Bib; replacement.Reason = "Synthetic photocell alignment";
                replacement.TimeFrom = "System B";
                view.FindControl<TabControl>("TimingReportTabs")!.SelectedIndex = 0;
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var rowControls = view.FindControl<ItemsControl>("ReportReplacementRows")!;
                var reasonPicker = rowControls.GetVisualDescendants().OfType<ComboBox>()
                    .Single(x => x.ItemsSource == replacement.Reasons);
                reasonPicker.IsDropDownOpen = true; Dispatcher.UIThread.RunJobs();
                Assert.True(reasonPicker.IsDropDownOpen);
                reasonPicker.SelectedItem = "Batteries"; reasonPicker.IsDropDownOpen = false;
                Assert.Equal("Batteries", replacement.Reason);
                replacement.Reason = "Synthetic photocell alignment";
                var sourcePicker = rowControls.GetVisualDescendants().OfType<ComboBox>()
                    .Single(x => Equals(x.SelectedItem, "System B"));
                sourcePicker.SelectedItem = "Manual"; Dispatcher.UIThread.RunJobs();
                Assert.Equal("Manual", replacement.TimeFrom);
                var visualOutput = Environment.GetEnvironmentVariable("OPENSKITIME_REPORT_VISUAL_DIR");
                if (!string.IsNullOrWhiteSpace(visualOutput))
                {
                    using var bitmap = new RenderTargetBitmap(new PixelSize(980, 680), new Vector(96, 96));
                    bitmap.Render(window); bitmap.Save(Path.Combine(visualOutput, "timing-report-replacement.png"), PngBitmapEncoderOptions.Default);
                }
                Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
                await vm.TimingReport.LoadTimingReportCommand.ExecuteAsync(null);
                Assert.False(vm.TimingReport.ReportRuns[0].AllResultsA);
                Assert.Equal("Synthetic photocell alignment", Assert.Single(vm.TimingReport.ReportMissed).Reason);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                rowControls.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Remove"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(vm.TimingReport.ReportMissed);
                vm.TimingReport.AddReportReplacementCommand.Execute(null);
                Assert.Single(vm.TimingReport.ReportMissed);
                vm.TimingReport.ReportRuns[0].AllResultsA = true;
                Assert.Empty(vm.TimingReport.ReportMissed); Assert.False(vm.TimingReport.CanAddReportReplacement);
                Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
                await vm.TimingReport.LoadTimingReportCommand.ExecuteAsync(null);
                Assert.Empty(vm.TimingReport.ReportMissed);

                vm.Settings.EnsureReportSettingsLoaded();
                vm.Settings.ReportDefaultChief.LastName = "SYNTHETIC CHIEF";
                vm.Settings.SaveTimingReportDefaultsCommand.Execute(null);
                Assert.Contains("SYNTHETIC CHIEF", vm.TimingReport.ReportEquipmentSummary, StringComparison.Ordinal);
                Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
                Assert.Equal("SYNTHETIC CHIEF", (await workspace.ReadTimingReportAsync(competition.Id))!.Values.Defaults.ChiefOfTiming.LastName);
                // A start timer entered by mistake is cleared from its row and leaves the report again.
                vm.Settings.ReportDefaultDevices[6].Brand = "Synthetic"; vm.Settings.ReportDefaultDevices[6].Serial = "X1";
                vm.Settings.SaveTimingReportDefaultsCommand.Execute(null);
                Assert.True(vm.TimingReport.ReportHasStartTimerA);
                vm.Settings.ReportDefaultDevices[6].ClearCommand.Execute(null);
                vm.Settings.SaveTimingReportDefaultsCommand.Execute(null);
                Assert.Null(vm.Settings.ReportDefaults.TimerStartA); Assert.False(vm.TimingReport.ReportHasStartTimerA);
                vm.Settings.ShowTimingReportSettingsCommand.Execute(null);
                Assert.True(vm.Navigation.IsSettingsSection); Assert.Equal(2, vm.Settings.SelectedSettingsTab);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // Bounded by wall-clock time, not by an iteration count, so a loaded runner gets the same window as a fast one.
    private static readonly TimeSpan ReportWaitLimit = TimeSpan.FromSeconds(60);

    private static async Task ReportUntil(Func<bool> condition, Func<string>? observed = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed >= ReportWaitLimit)
            { Assert.Fail($"Condition not met within {ReportWaitLimit.TotalSeconds:0} s. Observed: {observed?.Invoke() ?? "no state description supplied"}"); }
            await Task.Delay(10);
        }
    }

    private static Task ReportUntilStatus(TimingWorkspace timing, int bib, TimingStatus status)
        => ReportUntil(() => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == status, () => DescribeTiming(timing, bib));

    private static string DescribeTiming(TimingWorkspace timing, int? bib = null)
    {
        var snapshot = timing.Snapshot;
        var racers = snapshot is null ? "no snapshot"
            : string.Join(", ", snapshot.Results.Select(x => $"{x.Bib}={x.Status}"));
        return $"racers [{racers}]; observations {(snapshot is null ? "-" : snapshot.Observations.Count)}; SavedPackets {timing.SavedPackets}; "
            + $"Pending {timing.Pending}; Connection '{timing.Connection}'; Fault '{timing.Fault ?? "none"}'" + (bib is null ? "" : $"; waiting for bib {bib}");
    }

    private static Task CaptureReportTabs(Window window, TimingReportView view)
    {
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_REPORT_VISUAL_DIR");
        if (string.IsNullOrWhiteSpace(output)) { return Task.CompletedTask; }
        Directory.CreateDirectory(output);
        var tabs = view.FindControl<TabControl>("TimingReportTabs")!;
        foreach (var size in new[] { new PixelSize(1280, 850), new PixelSize(980, 680) })
        {
         window.Width = size.Width; window.Height = size.Height;
         for (var i = 0; i < 2; i++)
         {
            tabs.SelectedIndex = i; window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            bitmap.Render(window); bitmap.Save(Path.Combine(output, $"timing-report-{size.Width}-{i}.png"), PngBitmapEncoderOptions.Default);
         }
        }
        tabs.SelectedIndex = 1;
        return Task.CompletedTask;
    }
}
