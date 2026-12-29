using System.IO.Compression;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
    private sealed record DemoAthlete(string Surname, string FirstName, int Year, string Club, Gender Gender);

    [AvaloniaFact]
    public async Task GenerateReadmeScreenshotsFromSyntheticEvent()
    {
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_README_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(output)) { return; }

        var athletes = new[]
        {
            new DemoAthlete("AURORA", "Mira", 2003, "North Ridge", Gender.Female),
            new DemoAthlete("LUMI", "Elina", 2005, "Snowline", Gender.Female),
            new DemoAthlete("KIDE", "Aava", 2004, "Fell Alpine", Gender.Female),
            new DemoAthlete("TUNTURI", "Helmi", 2002, "North Ridge", Gender.Female),
            new DemoAthlete("KAARNA", "Iida", 2006, "Peak Club", Gender.Female),
            new DemoAthlete("HALLA", "Saana", 2003, "Snowline", Gender.Female),
            new DemoAthlete("RINNE", "Veera", 2001, "Fell Alpine", Gender.Female),
            new DemoAthlete("TUULI", "Emilia", 2005, "Peak Club", Gender.Female),
            new DemoAthlete("KORPI", "Sofia", 2004, "North Ridge", Gender.Female),
            new DemoAthlete("PAKKA", "Linnea", 2002, "Snowline", Gender.Female),
            new DemoAthlete("JÄNNE", "Olivia", 2006, "Fell Alpine", Gender.Female),
            new DemoAthlete("SUMU", "Aino", 2003, "Peak Club", Gender.Female),
            new DemoAthlete("KALLIO", "Eero", 2002, "North Ridge", Gender.Male),
            new DemoAthlete("HUIPPU", "Leo", 2005, "Snowline", Gender.Male),
            new DemoAthlete("KAAMOS", "Mikael", 2003, "Fell Alpine", Gender.Male),
            new DemoAthlete("HARJU", "Oliver", 2004, "Peak Club", Gender.Male),
            new DemoAthlete("VIRTA", "Noel", 2001, "North Ridge", Gender.Male),
            new DemoAthlete("LUMIKKO", "Oskari", 2006, "Snowline", Gender.Male),
            new DemoAthlete("ROUTA", "Julius", 2002, "Fell Alpine", Gender.Male),
            new DemoAthlete("VANNE", "Elias", 2004, "Peak Club", Gender.Male),
            new DemoAthlete("KURU", "Aarni", 2005, "North Ridge", Gender.Male),
            new DemoAthlete("PILVI", "Vilho", 2003, "Snowline", Gender.Male),
        };
        var root = Path.Combine(Path.GetTempPath(), "openskitime-readme-demo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Northern Alpine Demo.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(DemoFisList(athletes));
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Northern Alpine Weekend", "Summit Arena", "Demo Race Office",
                date, date.AddDays(1), "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Northern Slalom Women", "SL Women", date,
                Discipline.Slalom, RaceType.Fis, 2, 1, "9991", CourseName: "North Face", StartAltitudeMeters: 500,
                FinishAltitudeMeters: 300, VerticalDropMeters: 200, HomologationNumber: "DEMO/10/26",
                Calendar: new(2027, "Summit Arena", "FIN", "FIS", "W", new("DELEGATE", "Demo", "FIN", "9999")),
                CourseLengthMeters: 640), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Northern Slalom Men", "SL Men", date.AddDays(1),
                Discipline.Slalom, RaceType.Fis, 2, 1, "9992", CourseName: "North Face", StartAltitudeMeters: 500,
                FinishAltitudeMeters: 300, VerticalDropMeters: 200, HomologationNumber: "DEMO/10/26",
                Calendar: new(2027, "Summit Arena", "FIN", "FIS", "M", new("DELEGATE", "Demo", "FIN", "9999")),
                CourseLengthMeters: 640), series.Revision);
            var women = series.Competitions[0];
            var men = series.Competitions[1];
            var revision = series.Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Women U23", 2004, 2008, Gender.Female, 0), revision)).Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Women Senior", 1980, 2003, Gender.Female, 1), revision)).Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Men U23", 2004, 2008, Gender.Male, 2), revision)).Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("Men Senior", 1980, 2003, Gender.Male, 3), revision)).Revision;
            for (var i = 0; i < athletes.Length; i++)
            {
                var athlete = athletes[i];
                var competition = athlete.Gender == Gender.Female ? women : men;
                var saved = await workspace.SaveDeskRowAsync(null, new(athlete.Surname, athlete.FirstName, athlete.Year,
                    (990001 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", athlete.Club, athlete.Gender),
                    competition.Id, true, null, revision);
                revision = saved.Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);

            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root),
                categoryRulePresetStore: new CategoryRulePresetStore(root), timingPreferencesStore: new TimingPreferencesStore(root),
                reportDefaultsStore: new TimingReportDefaultsStore(root), timingDeviceCache: new FisTimingDeviceCache(root),
                uiPreferencesStore: new(root), deviceCatalog: new FakeDeviceCatalog());
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Window.FileLabel = @"C:\Demo\Northern Alpine Weekend.ost";
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1440, Height = 520 };
            window.Show();
            try
            {
                vm.Navigation.ShowSeriesCommand.Execute(null);
                CaptureDraw(window, output, "01-event-series.png");
                window.Height = 1150;
                vm.Navigation.ShowCompetitionsCommand.Execute(null);
                vm.Competitions.SelectedCompetition = vm.Series.Competitions[0];
                CaptureDraw(window, output, "02-competitions.png");
                window.Height = 850;
                vm.Navigation.ShowCompetitorsCommand.Execute(null);
                CaptureDraw(window, output, "03-competitors.png");

                await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(women, 1));
                await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                window.Height = 900;
                CaptureDraw(window, output, "04-start-lists.png");

                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(women, 1));
                window.Height = 1120;
                window.UpdateLayout();
                var ranking = window.FindControl<TimingView>("TimingWorkspace")!.FindControl<DataGrid>("RankingGrid")!;
                // Leave room for the operator's sort/filter controls in compact numeric headers.
                ranking.Columns[1].Width = new DataGridLength(80);
                ranking.Columns[2].Width = new DataGridLength(80);
                ranking.Columns[4].Width = new DataGridLength(85);
                UseSimulatorTiming(vm, 2);
                await vm.Timing.StartTimingAsync();
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
                var expected = workspace.Timing!.Snapshot!.Observations.Count;
                async Task Pulse(string channel, string time)
                {
                    vm.Timing.SimulationTime = time;
                    await vm.Timing.SimulatePulseCommand.ExecuteAsync(channel);
                    await WaitTimingAsync(vm, () => workspace.Timing!.Snapshot!.Observations.Count > expected
                        && workspace.Timing.Snapshot.Unresolved == 0);
                    expected++;
                }
                await Pulse("start", "12:00:00.0000");
                await Pulse("intermediate:1", "12:00:22.1400");
                await Pulse("start", "12:00:30.0000");
                await Pulse("finish", "12:00:54.8700");
                await Pulse("intermediate:1", "12:00:55.2300");
                await Pulse("start", "12:01:00.0000");
                await Pulse("finish", "12:01:24.5800");
                await Pulse("intermediate:1", "12:01:25.3400");
                await Pulse("start", "12:01:30.0000");
                CaptureDraw(window, output, "05-timing.png");
                await Pulse("finish", "12:01:53.6700");
                await Pulse("intermediate:1", "12:01:55.2700");
                // The view refreshes after the snapshot: wait until it shows the last impulse assigned.
                await WaitTimingAsync(vm, () => vm.Timing.TimestampRows.Count > 0 && vm.Timing.TimestampRows.All(x => x.Bib is not null));
                CaptureDraw(window, output, "overview.png");
                await vm.Timing.StopTimingAsync();

                window.Height = 1240;
                vm.Timing.SelectTimingBibs([1], 1);
                vm.Timing.ShowTimingClassificationEditor = true;
                vm.Timing.TimingClassification = "DSQ";
                vm.Timing.TimingDsqGate = "18";
                vm.Timing.TimingDsqReason = "Missed gate (synthetic example)";
                vm.Timing.TimingDsqJudge = "Demo judge";
                vm.Timing.TimingOperator = "Demo race office";
                vm.Timing.TimingReason = "Classification review for README demonstration";
                await vm.Timing.SaveTimingClassificationCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                CaptureDraw(window, output, "06-classification.png");

                await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
                await vm.Results.LoadResultsCommand.ExecuteAsync(null);
                for (var i = 0; i < vm.RaceSetup.ResultsJury.Count; i++)
                {
                    vm.RaceSetup.ResultsJury[i].FirstName = "Demo";
                    vm.RaceSetup.ResultsJury[i].LastName = "OFFICIAL " + (i + 1).ToString(CultureInfo.InvariantCulture);
                    vm.RaceSetup.ResultsJury[i].Nation = "FIN";
                }
                foreach (var run in vm.RaceSetup.ResultsRuns)
                {
                    run.Setter.FirstName = "Demo"; run.Setter.LastName = "SETTER"; run.Setter.Nation = "FIN";
                    run.Gates = "52"; run.TurningGates = "50";
                    run.StartTime = run.Number == 1 ? "12:00" : "14:00";
                    run.Length = "640";
                    run.Conditions = "Clear"; run.Snow = "Hard";
                    run.StartTemperature = "-3.0"; run.FinishTemperature = "-1.5";
                    run.AddForerunnerCommand.Execute(null);
                    run.Forerunners[0].FirstName = "Demo";
                    run.Forerunners[0].LastName = "FORERUNNER";
                    run.Forerunners[0].Nation = "FIN";
                }
                Assert.True(await vm.RaceSetup.FlushRaceInformationAsync(), vm.RaceSetup.RaceInformationStatus);
                window.Height = 1120;
                // Race information has its own Results tab.
                window.GetVisualDescendants().OfType<ResultsView>().Single().FindControl<TabControl>("ResultsTabs")!.SelectedIndex = 2;
                window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                CaptureDraw(window, output, "07-race-information.png");
                await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
                await vm.PdfFactory.GenerateAllPdfsCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                window.Height = 980;
                CaptureDraw(window, output, "11-pdf-factory.png");

                await vm.Navigation.ShowSettingsTabAsync(Array.IndexOf(MainWindow.SettingsTabs, "AI control"));
                await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
                Assert.True(vm.Control.AiControlEnabled, vm.Control.AiControlStatus);
                Assert.False(vm.Control.AiChangesEnabled);
                window.Width = 1220;
                CaptureDraw(window, output, "14-ai-control.png", captureHeight: 510);
                await vm.Control.ToggleAiControlCommand.ExecuteAsync(null);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task GenerateClubStartOrderScreenshotFromSyntheticEvent()
    {
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_README_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(output)) { return; }
        var root = Path.Combine(Path.GetTempPath(), "openskitime-club-demo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Club Cup Demo.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 11, 14);
            var series = await workspace.CreateAsync(file, new("Club Cup", "Summit Arena", "Demo Ski Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Club Cup Giant Slalom", "GS Cup", date, Discipline.GiantSlalom, RaceType.Club, 2, 0), series.Revision);
            var race = series.Competitions[0];
            var revision = await workspace.ReplaceCategoryRulesAsync(DefaultCategories.ForSeason(FisSeason.FromSeries("2026/27", date)), series.Revision);
            string[] girls = ["Aino", "Eevi", "Helmi", "Iida", "Julia", "Kaisa", "Lilja", "Milla", "Nelli", "Oona"];
            string[] boys = ["Aatu", "Eino", "Elias", "Ilmari", "Joel", "Kasper", "Leevi", "Miko", "Niilo", "Oskari"];
            string[] names = ["Harju", "Kuura", "Latu", "Lumi", "Mäki", "Pyry", "Rinne", "Suksi", "Tuuli", "Vaara"];
            string[] clubs = ["North Ridge", "Snowline", "Fell Alpine", "Peak Club"];
            var rows = new List<DeskBatchRow>();
            var n = 0;
            // Born in the years of the 2026/27 classes: N10/M10 2017-2019, N12/M12 2015-2016, N14/M14 2013-2014, N16/M16 2011-2012.
            foreach (var (year, count) in new[] { (2018, 5), (2015, 5), (2013, 5), (2011, 5) })
            {
                for (var i = 0; i < count * 2; i++)
                {
                    var female = i % 2 == 0;
                    n++;
                    var points = year == 2011 ? new CompetitorFisPoints(CompetitorFisPoints.GeneralListCode, null, null, null, null, null, 10m * ((n * 7) % 23 + 1)) : null;
                    rows.Add(new(null, new(names[(n * 3) % names.Length].ToUpperInvariant(), (female ? girls : boys)[(n * 3 + n / 4) % 10], year, null, "FIN", clubs[n % clubs.Length],
                        female ? Gender.Female : Gender.Male), [new ImportEntryPatch(race.Id, true, false, null)], points, points is not null));
                }
            }
            await workspace.ApplyDeskBatchAsync(new DeskBatch(series.Id, revision, rows, [], [FisPointsListInfo.General]));
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(root), recentSeriesStore: new RecentSeriesStore(root),
                categoryRulePresetStore: new CategoryRulePresetStore(root), timingPreferencesStore: new TimingPreferencesStore(root),
                reportDefaultsStore: new TimingReportDefaultsStore(root), timingDeviceCache: new FisTimingDeviceCache(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Window.FileLabel = @"C:\Demo\Club Cup Demo.ost";
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1440, Height = 1060 };
            window.Show();
            try
            {
                await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(race, 1));
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                // The youngest classes are drawn, the oldest are ordered by points (higher is better).
                foreach (var block in vm.Draw.DrawBlocks.Where(x => x.ClassesText.Contains("16", StringComparison.Ordinal)))
                {
                    block.FirstRun = DrawBlockRow.FirstRunChoices[1];
                    block.BetterPoints = DrawBlockRow.BetterPointsChoices[1];
                    block.ZeroIsNoPoints = true;
                }
                vm.Draw.DrawBlocks.Single(x => x.ClassesText == "N14").FirstBib = "101";
                await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                vm.Draw.IsDrawSetupOpen = true;
                CaptureDraw(window, output, "13-club-start-order.png");
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task GenerateTimingReportScreenshotsFromSyntheticEvent()
    {
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_README_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(output)) { return; }
        var root = Path.Combine(Path.GetTempPath(), "openskitime-report-demo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Northern Downhill Demo.ost");
            var date = new DateOnly(2026, 10, 3);
            var now = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.FromHours(3));
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var values = new CompetitionValues("Northern Downhill Demo", "DH Men", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9993");
            var series = await workspace.CreateAsync(file, new("Northern Alpine Weekend", "Summit Arena", "Demo Race Office",
                date, date, "FIN", "2026/27"), [values]);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            var entrants = new List<DrawEntrant>();
            var surnames = new[] { "KALLIO", "HUIPPU" };
            var firstNames = new[] { "Eero", "Leo" };
            for (var i = 0; i < surnames.Length; i++)
            {
                var athlete = new CompetitorValues(surnames[i], firstNames[i], 2002 + i, (990101 + i).ToString(CultureInfo.InvariantCulture),
                    "FIN", "North Ridge", Gender.Male);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision;
                entrants.Add(new(saved.Value.Id, athlete, 20 + i * 10));
            }
            var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Male, entrants, new("1327", date, date), new(), "readme-report");
            var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, revision, "Demo operator", "Synthetic draw", now))).Revisions);
            var timing = workspace.Timing!;
            await timing.SelectRunAsync(list.Id);
            var simulator = new SimulatorTimingSource();
            await timing.StartAsync(simulator, new("Simulator", "Demo timing", date, Simulation: true), "Demo operator");
            foreach (var entry in plan.Entries)
            {
                var start = TimeSpan.FromHours(12).Ticks + (entry.Position - 1) * 2 * TimeSpan.TicksPerMinute;
                await timing.ArmAsync(entry.Bib, null); await simulator.PulseAsync(0, start);
                await ReportUntilStatus(timing, entry.Bib, TimingStatus.OnCourse);
                await timing.ArmAsync(null, entry.Bib); await simulator.PulseAsync(1, start + TimeSpan.TicksPerMinute);
                await ReportUntilStatus(timing, entry.Bib, TimingStatus.Finished);
            }
            await timing.StopAsync();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(root), recentSeriesStore: new RecentSeriesStore(root),
                categoryRulePresetStore: new CategoryRulePresetStore(root), timingPreferencesStore: new TimingPreferencesStore(root),
                reportDefaultsStore: new TimingReportDefaultsStore(root), timingDeviceCache: new FisTimingDeviceCache(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Window.FileLabel = @"C:\Demo\Northern Alpine Weekend.ost";
            await vm.TimingReport.ShowTimingReportCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            vm.TimingReport.ReportLevel = 3;
            Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1440, Height = 900 };
            window.Show();
            try
            {
                window.GetVisualDescendants().OfType<TimingReportView>().Single().FindControl<TabControl>("TimingReportTabs")!.SelectedIndex = 1;
                CaptureDraw(window, output, "08-timing-report.png");
                vm.TimingReport.ReportImageRole = TimingReportImageRole.B;
                vm.TimingReport.ReportImportRun = 1;
                await vm.TimingReport.ImportReportImagesAsync([Path.Combine(AppContext.BaseDirectory, "Fixtures", "timing-receipt.png")]);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal(4, vm.TimingReport.ReportImportPreview.Count(x => x.CanAccept));
                foreach (var row in vm.TimingReport.ReportImportPreview) { row.Accept = row.CanAccept; }
                var dialog = new TimingReceiptDialog { DataContext = vm.TimingReport, Width = 1440, Height = 850 };
                dialog.Show(window);
                try { CaptureDraw(dialog, output, "09-receipt-ocr.png"); }
                finally { dialog.Close(); }
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] DemoFisList(IReadOnlyList<DemoAthlete> athletes)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "AL1327hdr.csv", "Listid\tSeasoncode\tListnumber\tListname\tCalculationdate\tStartracedate\tEndracedate\tValidfrom\tValidto\tLastupdate\n"
                + "465\t2027\t13\t13th FIS points list 2026/27\t2026-09-22\t2026-07-01\t2026-09-20\t2026-09-24\t2026-09-30\t2026-09-22 04:19:38\n");
            var competitors = new StringBuilder("Competitorid\tSectorcode\tFiscode\tLastname\tFirstname\tGender\tBirthdate\tNationcode\tNationalcode\tSkiclub\tAssociation\tStatus\n");
            var points = new StringBuilder("Recid\tListid\tCompetitorid\tDisciplinecode\tFispoints\tPosition\tPenalty\tLastupdate\n");
            for (var i = 0; i < athletes.Count; i++)
            {
                var athlete = athletes[i];
                competitors.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}\tAL\t{990001 + i}\t{athlete.Surname}\t{athlete.FirstName}\t{(athlete.Gender == Gender.Female ? "W" : "M")}\t{athlete.Year}-01-01\tFIN\t\t{athlete.Club}\t\tA");
                points.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}\t465\t{i + 1}\tSL\t{(18 + i * 3.71m):0.00}\t{i + 1}\t\t2026-09-22");
            }
            Write(zip, "AL1327com.csv", competitors.ToString());
            Write(zip, "AL1327pts.csv", points.ToString());
        }
        return output.ToArray();
    }
}
