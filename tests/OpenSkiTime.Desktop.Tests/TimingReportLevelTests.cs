using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task TimingLevelFollowsTheCategoryUntilTheOperatorChoosesOne()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-level", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "Synthetic.ost"); var date = new DateOnly(2027, 1, 10);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            CompetitionValues Race(string category) => new("Synthetic GS", "GS", date, Discipline.GiantSlalom, RaceType.Fis, 2, 0, "9992",
                Calendar: new(2027, "Test slope", "FIN", category, "M"));
            var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [Race("NJR")]);
            var id = series.Competitions[0].Id;
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder),
                reportDefaultsStore: new TimingReportDefaultsStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            async Task<int?> LevelAfterCategory(string category)
            {
                Assert.True(await vm.TimingReport.FlushTimingReportAsync());
                var current = await workspace.ReadAsync();
                await workspace.SaveCompetitionAsync(id, Race(category), current.Revision);
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                await vm.TimingReport.SelectReportCompetitionAsync(vm.Series.Competitions.Single());
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                return vm.TimingReport.ReportLevel;
            }

            await vm.TimingReport.SelectReportCompetitionAsync(vm.Series.Competitions.Single());
            Assert.Equal(3, vm.TimingReport.ReportLevel);
            // Another edit saves the report with the level from the category; it still follows a category change.
            vm.TimingReport.ReportSync = "09:00:00.0000";
            Assert.Equal(2, await LevelAfterCategory("NC"));
            // A level the operator chooses stays when the category changes.
            vm.TimingReport.ReportLevel = 1;
            Assert.Equal(1, await LevelAfterCategory("FIS"));
        }
        finally { Directory.Delete(folder, true); }
    }
}
