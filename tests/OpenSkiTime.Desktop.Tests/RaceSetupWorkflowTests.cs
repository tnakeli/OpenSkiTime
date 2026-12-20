using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 200 && !condition(); i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Assert.True(condition(), because);
    }

    private static RacePersonEditor Jury(MainViewModel vm, string function) => vm.ResultsJury.Single(x => x.Function == function);

    [AvaloniaFact]
    public async Task OrganizationTabEditsTheJuryOfAClubRaceAndCanSaveItToAllRaces()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-organization-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 12, 20);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Club cup", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Club GS", "GS1", date, Discipline.GiantSlalom, RaceType.Club, 2, 0, null), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Club SL", "SL1", date, Discipline.Slalom, RaceType.Club, 1, 0, null), series.Revision);
            var first = series.Competitions.Single(x => x.Values.ShortLabel == "GS1").Id;
            var second = series.Competitions.Single(x => x.Values.ShortLabel == "SL1").Id;
            using var vm = new MainViewModel(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            vm.SelectedCompetitionsTab = 1;
            await WaitUntilAsync(() => vm.HasSetupCompetition, "Organization loads the race information of a Club race");
            Assert.Equal(first, vm.SetupCompetition!.Id);
            Assert.Equal(2, vm.ResultsRuns.Count);
            // Six jury functions, then a course setter and forerunners for each of the two runs: nothing given yet.
            Assert.Equal((0, 10), (vm.SetupOrganizationProgress.Given, vm.SetupOrganizationProgress.Total));
            Assert.True(vm.SetupOrganizationProgress.IsIncomplete);

            Jury(vm, "ChiefRace").LastName = "RACECHIEF"; Jury(vm, "ChiefRace").FirstName = "Riku";
            vm.ResultsRuns[0].Setter.LastName = "SETTER";
            vm.ResultsRuns[0].AddForerunnerCommand.Execute(null);
            Assert.Equal(3, vm.SetupOrganizationProgress.Given);
            Assert.True(await vm.FlushRaceInformationAsync());
            var saved = (await workspace.ReadRaceInformationAsync(first))!.Values;
            Assert.Equal("RACECHIEF", saved.Jury.Single(x => x.Function == "ChiefRace").Person.LastName);
            Assert.Equal("SETTER", saved.Runs[0].CourseSetter.LastName);
            Assert.Null(await workspace.ReadRaceInformationAsync(second));

            // Save jury to all races: every other race gets the jury, its other information is kept.
            Jury(vm, "Referee").LastName = "REFEREE";
            vm.SaveJuryToAllRaces = true;
            Assert.True(await vm.FlushRaceInformationAsync());
            Assert.Contains("Jury saved to all races", vm.RaceInformationStatus);
            var other = (await workspace.ReadRaceInformationAsync(second))!.Values;
            Assert.Equal("RACECHIEF", other.Jury.Single(x => x.Function == "ChiefRace").Person.LastName);
            Assert.Equal("REFEREE", other.Jury.Single(x => x.Function == "Referee").Person.LastName);
            Assert.Equal("", other.Runs[0].CourseSetter.LastName);

            // The other race shows the shared jury, and the checkbox starts unchecked there.
            vm.SetupCompetition = vm.Competitions.Single(x => x.Id == second);
            await WaitUntilAsync(() => vm.HasSetupCompetition && vm.ResultsRuns.Count == 1, "Choosing another race loads its organization");
            Assert.False(vm.SaveJuryToAllRaces);
            Assert.Equal("REFEREE", Jury(vm, "Referee").LastName);
            Assert.Equal(2, vm.SetupOrganizationProgress.Given);

            // The race chosen in Organization stays chosen when the operator comes back to it.
            await vm.ShowCompetitorsCommand.ExecuteAsync(null);
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            Assert.True(vm.IsOrganizationTab);
            Assert.Equal(second, vm.SetupCompetition!.Id);

            // The tab strip only switches content: the competition list is hidden, the organization shown.
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.False(window.FindControl<StackPanel>("CompetitionsWorkspace")!.IsEffectivelyVisible);
                Assert.True(window.GetVisualDescendants().OfType<RaceOrganizationView>().Single(x => x.IsEffectivelyVisible).IsEffectivelyVisible);
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "competitions-organization.png");
                vm.SelectedCompetitionsTab = 0; window.UpdateLayout();
                Assert.True(window.FindControl<StackPanel>("CompetitionsWorkspace")!.IsEffectivelyVisible);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<RaceOrganizationView>(), x => x.IsEffectivelyVisible);
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "competitions-list.png");
                // Organization follows the competition selected in the list.
                vm.SelectedCompetition = vm.Competitions.Single(x => x.Id == first);
                vm.SelectedCompetitionsTab = 1;
                await WaitUntilAsync(() => vm.HasSetupCompetition && vm.SetupCompetition!.Id == first, "Organization shows the selected competition");
                Assert.Equal("SETTER", vm.ResultsRuns[0].Setter.LastName);
                // Fields that cannot be saved stay reachable for correcting: coming back from another view, or opening
                // Organization for another competition, shows them as they were left.
                Jury(vm, "Referee").LastName = "REFEREE"; Jury(vm, "Referee").Nation = "FI";
                Assert.False(await vm.FlushRaceInformationAsync());
                void AssertDraftShown()
                {
                    Assert.Equal((WorkspaceSection.Competitions, true, true, first), (vm.ActiveSection, vm.IsOrganizationTab, vm.HasSetupCompetition, vm.SetupCompetition!.Id));
                    Assert.Equal("FI", Jury(vm, "Referee").Nation);
                }
                await vm.ShowCompetitorsCommand.ExecuteAsync(null);
                await vm.ShowCompetitionsCommand.ExecuteAsync(null);
                AssertDraftShown();
                vm.SelectedCompetitionsTab = 0;
                vm.SelectedCompetition = vm.Competitions.Single(x => x.Id == second);
                vm.SelectedCompetitionsTab = 1;
                await WaitUntilAsync(() => vm.HasSetupCompetition, "Organization shows the race that could not be saved");
                AssertDraftShown();
                Jury(vm, "Referee").Nation = "FIN";
                Assert.True(await vm.FlushRaceInformationAsync());
                // Competitors shows its registration grid without tabs.
                await vm.ShowCompetitorsCommand.ExecuteAsync(null); window.UpdateLayout();
                Assert.True(window.FindControl<Grid>("CompetitorsWorkspace")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<TabControl>("CompetitionsTabs")!.IsEffectivelyVisible);
                // A new competition is entered on the list tab.
                await vm.ShowCompetitionsCommand.ExecuteAsync(null);
                vm.NewCompetitionCommand.Execute(null);
                Assert.True(vm.IsCompetitionListTab);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task RaceSetupKeepsUnsavedEditsAndRemovedRacesDoNotBlockSaving()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-setup-guards-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 12, 20);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Club cup", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Club GS", "GS1", date, Discipline.GiantSlalom, RaceType.Club, 1, 0, null), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Club SL", "SL1", date, Discipline.Slalom, RaceType.Club, 1, 0, null), series.Revision);
            var first = series.Competitions.Single(x => x.Values.ShortLabel == "GS1");
            var second = series.Competitions.Single(x => x.Values.ShortLabel == "SL1");
            using var vm = new MainViewModel(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.OpenSeriesCommand.ExecuteAsync(null);

            // An unsaved edit of another competition in Competitions is kept; Race setup does not take over the editor.
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            vm.SelectedCompetition = vm.Competitions.Single(x => x.Id == second.Id);
            vm.CompetitionName = "Club SL renamed";
            await vm.ShowRaceSetupCommand.ExecuteAsync(null);
            Assert.Equal(first.Id, vm.SetupCompetition!.Id);
            Assert.True(vm.HasSetupCompetition);
            Assert.False(vm.IsSetupCompetitionEditor);
            Assert.Equal("Club SL renamed", vm.CompetitionName);
            Assert.Equal(second.Id, vm.SelectedCompetition!.Id);
            Assert.True(vm.IsError);

            // Unchecking Save jury to all races before the pending save runs keeps the jury in this race only.
            Jury(vm, "Referee").LastName = "REFEREE";
            vm.SaveJuryToAllRaces = true;
            vm.SaveJuryToAllRaces = false;
            Assert.True(await vm.FlushRaceInformationAsync());
            Assert.Equal("REFEREE", (await workspace.ReadRaceInformationAsync(first.Id))!.Values.Jury.Single(x => x.Function == "Referee").Person.LastName);
            Assert.Null(await workspace.ReadRaceInformationAsync(second.Id));

            // Invalid race information of a race that is then removed does not block saving the others.
            vm.SetupCompetition = vm.Competitions.Single(x => x.Id == second.Id);
            await WaitUntilAsync(() => vm.HasSetupCompetition && vm.SetupCompetition?.Id == second.Id, "The second race loads");
            Jury(vm, "ChiefRace").Nation = "FINLAND";
            Assert.False(await vm.FlushRaceInformationAsync());
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            vm.SelectedCompetition = vm.Competitions.Single(x => x.Id == second.Id);
            await vm.RemoveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.True(await vm.FlushRaceInformationAsync());
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task RaceSetupCountsGivenParametersPerTabAndSavesTheCompetition()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-race-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 12, 20);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("FIS cup", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("FIS SL", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "0034",
                CourseName: "Hill", StartAltitudeMeters: 400, FinishAltitudeMeters: 260, VerticalDropMeters: 140), series.Revision);
            var id = series.Competitions[0].Id;
            using var vm = new MainViewModel(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            var window = new MainWindow { DataContext = vm, Width = 1366, Height = 900 };
            window.Show();
            try
            {
                await vm.ShowRaceSetupCommand.ExecuteAsync(null);
                Assert.True(vm.IsRaceSetupSection);
                Assert.True(vm.HasSetupCompetition);
                Assert.Equal(id, vm.SelectedCompetition!.Id);
                // Course and TD of a FIS race: course, three of four measures given; homologation and the TD missing.
                Assert.Equal((4, 10), (vm.SetupCourseProgress.Given, vm.SetupCourseProgress.Total));
                Assert.Contains("TD surname", vm.SetupCourseProgress.MissingText);
                vm.CompetitionTdLastName = "DELEGATE";
                Assert.Equal(5, vm.SetupCourseProgress.Given);
                Assert.Equal(18, vm.SetupRunsProgress.Total); // nine per run, homologation included in a FIS race
                vm.ResultsRuns[1].Gates = "52";
                Assert.Contains(vm.SetupRunsProgress.Missing, x => x == "Run 2 directions");
                Assert.DoesNotContain(vm.SetupRunsProgress.Missing, x => x == "Run 2 gates");

                await vm.SaveCompetitionCommand.ExecuteAsync(null);
                Assert.False(vm.IsError, vm.StatusMessage);
                series = await workspace.ReadAsync();
                Assert.Equal("DELEGATE", series.Competitions.Single().Values.Calendar!.TechnicalDelegate!.LastName);
                await WaitUntilAsync(() => vm.HasSetupCompetition && vm.SetupCourseProgress.Given == 5,
                    $"Race setup reloads the saved race: {vm.HasSetupCompetition} {vm.SetupCourseProgress.Given} {vm.SetupCourseProgress.MissingText} {vm.StatusMessage}");
                Assert.True(await vm.FlushRaceInformationAsync());
                Assert.Equal(52, (await workspace.ReadRaceInformationAsync(id))!.Values.Runs[1].Gates);

                // The tab headers show the counts: a warning chip while something is missing.
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                var tabs = window.GetVisualDescendants().OfType<TabControl>().Single(x => x.Name == "RaceSetupTabs");
                Assert.True(tabs.IsEffectivelyVisible);
                Assert.Equal(5, tabs.Items.Count);
                var chips = tabs.GetVisualDescendants().OfType<Border>().Where(x => x.Classes.Contains("chip") && x.IsEffectivelyVisible).ToArray();
                Assert.Contains(chips, x => x.Classes.Contains("warning"));
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-setup.png");
                vm.SelectedRaceSetupTab = 2;
                CaptureDraw(window, Environment.GetEnvironmentVariable("OPENSKITIME_RACE_VISUAL_DIR"), "race-setup-organization.png");
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task CopyFromAnotherEventFilePreviewsAndAppliesWithoutChangingTheSource()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-copy-from-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var date = new DateOnly(2026, 12, 20);
            var sourcePath = Path.Combine(folder, "source.ost");
            await using (var source = new SeriesWorkspace(new SqliteSeriesFileStore()))
            {
                var s = await source.CreateAsync(sourcePath, new("Last week", "Test place", "Club", date, date, "FIN", "2026/27"));
                s = await source.SaveCompetitionAsync(null, new("Source GS", "GS1", date, Discipline.GiantSlalom, RaceType.Fis, 2, 0, "0040",
                    CourseName: "Source hill", HomologationNumber: "12345/01/26",
                    Calendar: new CompetitionCalendarData(2027, "Test place", "FIN", "FIS", "M", new CompetitionTechnicalDelegateInfo("TD", "Tuomas", "FIN", "123"))), s.Revision);
                var info = RaceInformation.Empty(s.Competitions[0].Values);
                info = info with
                {
                    Jury = info.Jury.Select(x => x.Function == "ChiefRace" ? x with { Person = new("Riku", "RACECHIEF", "FIN") } : x).ToArray(),
                    Runs = info.Runs.Select(x => x with { Gates = 40 + x.Number, StartTime = $"1{x.Number}:00",
                        Forerunners = [new RaceForerunner("A", new("Ella", "FORERUN", "FIN"))] }).ToArray()
                };
                await source.SaveRaceInformationAsync(s.Competitions[0].Id, info, s.Revision, DateTimeOffset.UnixEpoch);
                s = await source.ReadAsync();
                await source.ReplaceCategoryRulesAsync([new CategoryRuleValues("U16", 2011, 2012, null, 1)], s.Revision);
            }
            var sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(sourcePath));

            var path = Path.Combine(folder, "target.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("This week", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Target GS", "GS2", date, Discipline.GiantSlalom, RaceType.Fis, 1, 0, "0041"), series.Revision);
            var id = series.Competitions[0].Id;
            var dialogs = new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" };
            using var vm = new MainViewModel(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.ShowRaceSetupCommand.ExecuteAsync(null);
            Assert.True(vm.HasSetupCompetition);
            dialogs.OpenPath = sourcePath;

            // Organization: the preview lists exactly what changes; the source run 2 has no target run and is ignored.
            var model = vm.CreateCopyFromModel(CopyTarget.Organization);
            await model.ChooseOtherFileCommand.ExecuteAsync(null);
            Assert.Equal("GS1", model.SelectedRace!.Competition.Values.ShortLabel);
            Assert.Equal(["Chief of race", "Run 1 forerunners"], model.Changes.Select(x => x.Field));
            Assert.Equal("", Jury(vm, "ChiefRace").LastName); // nothing changes before Apply
            await vm.ApplyCopyAsync(CopyTarget.Organization, model);
            Assert.Equal("RACECHIEF", Jury(vm, "ChiefRace").LastName);
            Assert.Equal("FORERUN", Assert.Single(vm.ResultsRuns[0].Forerunners).LastName);

            model = vm.CreateCopyFromModel(CopyTarget.Runs);
            await model.ChooseOtherFileCommand.ExecuteAsync(null);
            Assert.Contains(model.Changes, x => x.Field == "Run 1 gates" && x.New == "41");
            await vm.ApplyCopyAsync(CopyTarget.Runs, model);
            Assert.True(await vm.FlushRaceInformationAsync());
            var saved = (await workspace.ReadRaceInformationAsync(id))!.Values;
            Assert.Equal("RACECHIEF", saved.Jury.Single(x => x.Function == "ChiefRace").Person.LastName);
            Assert.Equal(41, saved.Runs[0].Gates); Assert.Equal("11:00", saved.Runs[0].StartTime);
            Assert.Equal("Source hill", saved.Runs[0].Course);

            // Course and TD fill the competition editor; the operator saves the competition.
            model = vm.CreateCopyFromModel(CopyTarget.CourseAndDelegate);
            await model.ChooseOtherFileCommand.ExecuteAsync(null);
            await vm.ApplyCopyAsync(CopyTarget.CourseAndDelegate, model);
            Assert.Equal(("Source hill", "12345/01/26", "TD"), (vm.CompetitionCourseName, vm.CompetitionHomologation, vm.CompetitionTdLastName));
            await vm.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.IsError, vm.StatusMessage);
            Assert.Equal("TD", (await workspace.ReadAsync()).Competitions.Single().Values.Calendar!.TechnicalDelegate!.LastName);

            model = vm.CreateCopyFromModel(CopyTarget.CategoryRules);
            await model.ChooseOtherFileCommand.ExecuteAsync(null);
            Assert.Equal("U16", Assert.Single(model.Changes).Field);
            await vm.ApplyCopyAsync(CopyTarget.CategoryRules, model);
            Assert.Equal("U16", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);

            // The source file was only read.
            Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(sourcePath)));
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task CopyFromThisEventFileOffersTheOtherRacesOnly()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-copy-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 12, 20);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Cup", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Day 1", "GS1", date, Discipline.GiantSlalom, RaceType.Club, 1, 0, null), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Day 2", "GS2", date.AddDays(1), Discipline.GiantSlalom, RaceType.Club, 1, 0, null), series.Revision);
            using var vm = new MainViewModel(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.ShowCompetitionsCommand.ExecuteAsync(null);
            vm.SelectedCompetitionsTab = 1;
            await WaitUntilAsync(() => vm.HasSetupCompetition, "Organization loads");
            Jury(vm, "ChiefCourse").LastName = "COURSECHIEF";
            Assert.True(await vm.FlushRaceInformationAsync());
            vm.SetupCompetition = vm.Competitions.Single(x => x.Values.ShortLabel == "GS2");
            await WaitUntilAsync(() => vm.HasSetupCompetition && vm.SetupCompetition!.Values.ShortLabel == "GS2", "The second race loads");
            var model = vm.CreateCopyFromModel(CopyTarget.Organization);
            await model.UseOpenSeriesCommand.ExecuteAsync(null);
            Assert.Equal("GS1", Assert.Single(model.Races).Competition.Values.ShortLabel);
            Assert.Equal("COURSECHIEF", Assert.Single(model.Changes).New);
            await vm.ApplyCopyAsync(CopyTarget.Organization, model);
            Assert.True(await vm.FlushRaceInformationAsync());
            var second = vm.Competitions.Single(x => x.Values.ShortLabel == "GS2").Id;
            Assert.Equal("COURSECHIEF", (await workspace.ReadRaceInformationAsync(second))!.Values.Jury.Single(x => x.Function == "ChiefCourse").Person.LastName);
        }
        finally { Directory.Delete(folder, true); }
    }
}
