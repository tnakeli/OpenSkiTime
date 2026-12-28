using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task ResultsTimingReportAndPdfFactoryShareCompetitionOnlySelectorAndPreserveTimingRun()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-active-competition", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "synthetic.ost");
            var date = new DateOnly(2026, 10, 3);
            var at = new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.Zero);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var firstValues = new CompetitionValues("Synthetic slalom one", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "9991");
            var secondValues = firstValues with { Name = "Synthetic slalom two", ShortLabel = "SL2", FisCode = "9992" };
            var series = await workspace.CreateAsync(file, new("Synthetic selection", "Test slope", "Test club", date, date, "FIN", "2026/27"),
                [firstValues, secondValues]);
            var first = series.Competitions[0];
            var athlete = new CompetitorValues("SYNTHETIC", "Racer", 2000, "900001", "FIN", "Test", Gender.Male);
            var saved = await workspace.SaveDeskRowAsync(null, athlete, first.Id, true, null, series.Revision);
            var plan = FisStartOrder.FirstRun(first.Id, firstValues, Gender.Male, [new(saved.Value.Id, athlete, 10)],
                new("1327", date, date), new(), "active-competition");
            var lists = await workspace.SaveStartListAsync(new(plan, saved.Revision, "Operator", "Synthetic draw", at));
            var runOne = Assert.Single(lists.Revisions);
            lists = await workspace.MarkRunStartedAsync(runOne.Id, lists.SeriesRevision, "Operator", at);
            runOne = Assert.Single(lists.Revisions);
            var secondPlan = FisStartOrder.SecondRun(runOne, [new(saved.Value.Id, FinishStatus.Finished, 6000)]);
            await workspace.SaveStartListAsync(new(secondPlan, lists.SeriesRevision, "Operator", "Synthetic second run", at));
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new(folder), reportDefaultsStore: new(folder), timingDeviceCache: new(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(first, 2));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Navigation.IsActiveRaceDestination(first.Id, 2, WorkspaceSection.Timing));
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            try
            {
                var views = window.GetVisualDescendants().ToList();
                Assert.Same(vm.Timing, Assert.Single(views.OfType<TimingView>()).DataContext);
                Assert.Same(vm.Results, Assert.Single(views.OfType<ResultsView>()).DataContext);
                Assert.Same(vm.TimingReport, Assert.Single(views.OfType<TimingReportView>()).DataContext);
                Assert.Same(vm.PdfFactory, Assert.Single(views.OfType<PdfFactoryView>()).DataContext);
                Assert.Same(vm.Draw, Assert.Single(views.OfType<DrawView>()).DataContext);
                Assert.Same(vm.RaceSetup, Assert.Single(views.OfType<RaceSetupView>()).DataContext);
                Assert.Same(vm.AuditTrail, Assert.Single(views.OfType<AuditTrailView>()).DataContext);
                var heading = window.FindControl<TextBlock>("ActiveRaceTitleText")!;
                Assert.Contains("Run 2", vm.Navigation.ActiveRaceLabel, StringComparison.Ordinal);
                (await OpenCompetitionNavigationAsync(window, vm, "ResultsMenuButton", "SL1")).Hide();
                Assert.True(vm.Navigation.IsResultsSection);
                Assert.Equal(first.Id, vm.Results.ResultsCompetition!.Id);
                AssertCompetitionOnlySelection(window, vm, heading, "SL1");
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<ResultsView>().Single()
                    .GetVisualDescendants().OfType<ComboBox>(), box => ReferenceEquals(box.ItemsSource, vm.Series.FisCompetitions));
                (await OpenCompetitionNavigationAsync(window, vm, "TimingReportMenuButton", "SL1")).Hide();
                Assert.True(vm.Navigation.IsTimingReportSection);
                Assert.Equal(first.Id, vm.TimingReport.ReportCompetition!.Id);
                AssertCompetitionOnlySelection(window, vm, heading, "SL1");
                (await OpenCompetitionNavigationAsync(window, vm, "PdfFactoryButton", "SL1")).Hide();
                Assert.True(vm.Navigation.IsPdfFactorySection);
                Assert.Equal(first.Id, vm.PdfFactory.PdfCompetition!.Id);
                AssertCompetitionOnlySelection(window, vm, heading, "SL1");
                Assert.True(vm.Navigation.IsActiveRaceDestination(first.Id, 2, WorkspaceSection.Timing));
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(vm.Navigation.ActiveRaceDestination);
                Assert.Equal(2, vm.Timing.TimingRun);
                Assert.Contains("Run 2", vm.Navigation.ActiveRaceLabel, StringComparison.Ordinal);

                var resultsMenu = await OpenCompetitionNavigationAsync(window, vm, "ResultsMenuButton", "SL1");
                var second = vm.Series.FisCompetitions.Single(x => x.Values.ShortLabel == "SL2");
                var resultsChoice = resultsMenu.Items.OfType<MenuItem>().Single(item => Equals(item.CommandParameter, second));
                resultsChoice.Command!.Execute(resultsChoice.CommandParameter);
                await vm.Results.SelectActiveCompetitionCommand.ExecutionTask!;
                resultsMenu.Hide();
                Assert.True(vm.Navigation.IsResultsSection);
                Assert.Equal(second.Id, vm.Results.ResultsCompetition!.Id);
                AssertCompetitionOnlySelection(window, vm, heading, "SL2");
                var reportMenu = await OpenCompetitionNavigationAsync(window, vm, "TimingReportMenuButton", "SL2");
                Assert.Equal(second.Id, vm.TimingReport.ReportCompetition!.Id);
                var reportChoice = reportMenu.Items.OfType<MenuItem>().Single(item => item.CommandParameter is CompetitionDetails race && race.Id == first.Id);
                reportChoice.Command!.Execute(reportChoice.CommandParameter);
                await vm.Results.SelectActiveCompetitionCommand.ExecutionTask!;
                reportMenu.Hide();
                Assert.True(vm.Navigation.IsTimingReportSection);
                Assert.Equal(first.Id, vm.TimingReport.ReportCompetition!.Id);
                var pdfMenu = await OpenCompetitionNavigationAsync(window, vm, "PdfFactoryButton", "SL1");
                var pdfChoice = pdfMenu.Items.OfType<MenuItem>().Single(item => Equals(item.CommandParameter, second));
                pdfChoice.Command!.Execute(pdfChoice.CommandParameter);
                await vm.Results.SelectActiveCompetitionCommand.ExecutionTask!;
                pdfMenu.Hide();
                Assert.True(vm.Navigation.IsPdfFactorySection);
                Assert.Equal(second.Id, vm.PdfFactory.PdfCompetition!.Id);
                AssertCompetitionOnlySelection(window, vm, heading, "SL2");
                Assert.Contains(vm.PdfFactory.PdfReports, row => row.FileName.StartsWith("SL2_", StringComparison.Ordinal));
                Assert.DoesNotContain(vm.PdfFactory.PdfReports, row => row.FileName.StartsWith("SL1_", StringComparison.Ordinal));
                // The competition is chosen in the section menus; the title bar only shows it.
                var activePdfMenu = await OpenCompetitionNavigationAsync(window, vm, "PdfFactoryButton", "SL2");
                var firstChoice = activePdfMenu.Items.OfType<MenuItem>().Single(item => item.CommandParameter is CompetitionDetails race && race.Id == first.Id);
                firstChoice.Command!.Execute(firstChoice.CommandParameter);
                await vm.Results.SelectActiveCompetitionCommand.ExecutionTask!;
                activePdfMenu.Hide();
                Assert.True(vm.Navigation.IsPdfFactorySection);
                Assert.Equal(first.Id, vm.PdfFactory.PdfCompetition!.Id);
                await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
                Assert.Equal(first.Id, vm.Results.ResultsCompetition!.Id);
            }
            finally { window.Close(); }
        }
        finally
        {
            if (Path.GetFullPath(folder).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-active-competition") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(folder, true); }
        }
    }

    private static void AssertCompetitionOnlySelection(Window window, DesktopViewModels vm, TextBlock heading, string label)
    {
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Assert.Equal(label, vm.Navigation.ActiveRaceLabel);
        Assert.Equal(label, heading.Text);
        Assert.True(heading.IsEffectivelyVisible);
    }

    private static async Task<MenuFlyout> OpenCompetitionNavigationAsync(Window window, DesktopViewModels vm, string buttonName, string label)
    {
        var button = window.FindControl<Button>(buttonName)!;
        PressSettingsControl(window, button);
        var opening = buttonName switch
        {
            "ResultsMenuButton" => vm.Navigation.ShowResultsCommand.ExecutionTask,
            "PdfFactoryButton" => vm.PdfFactory.ShowPdfFactoryCommand.ExecutionTask,
            _ => vm.TimingReport.ShowTimingReportCommand.ExecutionTask,
        };
        Assert.NotNull(opening);
        await opening;
        for (var attempt = 0; attempt < 100 && button.Flyout is not MenuFlyout { IsOpen: true }; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Assert.Contains("active", button.Classes);
        var menu = Assert.IsType<MenuFlyout>(button.Flyout);
        AssertCompetitionMenu(menu, vm, label);
        return menu;
    }

    private static void AssertCompetitionMenu(MenuFlyout menu, DesktopViewModels vm, string label)
    {
        Assert.True(menu.IsOpen);
        var choices = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Collection(choices, item => Assert.StartsWith("SL1", Assert.IsType<string>(item.Header), StringComparison.Ordinal),
            item => Assert.StartsWith("SL2", Assert.IsType<string>(item.Header), StringComparison.Ordinal));
        Assert.Equal(label + "  ·  ACTIVE", Assert.Single(choices, x => x.Icon is not null).Header);
        Assert.All(choices, item =>
        {
            Assert.Empty(item.Items);
            Assert.Same(vm.Results.SelectActiveCompetitionCommand, item.Command);
            Assert.IsType<CompetitionDetails>(item.CommandParameter);
        });
    }
}
