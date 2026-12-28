using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // A FIS race (no start blocks) asks for Draw again only once a Run 1 list exists; cancel keeps the saved list.
    [AvaloniaFact]
    public async Task FisDrawAgainAsksOnlyForAnExistingListAndCancelChangesNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-redraw", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 11, 19);
            var series = await workspace.CreateAsync(file, new("Synthetic race weekend", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic Slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 3; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Synthetic club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            var dialogs = new RedrawCountingDialogs { NewPath = file, OpenPath = file, BackupPath = file + ".backup" };
            using var vm = new DesktopViewModels(workspace, dialogs, new EntryExchangeStub(), cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions[0], 1));

            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(0, dialogs.Asked);
            var saved = Assert.Single((await workspace.ReadStartListsAsync(competition.Id)).Revisions);

            dialogs.Answer = false;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.Equal(1, dialogs.Asked);
            Assert.Equal(saved.Revision, Assert.Single((await workspace.ReadStartListsAsync(competition.Id)).Revisions).Revision);

            dialogs.Answer = true;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, dialogs.Asked);
            Assert.Equal(saved.Revision + 1, (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Max(x => x.Revision));
            await workspace.CloseAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class RedrawCountingDialogs : IFileDialogs
    {
        public required string NewPath { get; init; }
        public required string OpenPath { get; init; }
        public required string BackupPath { get; init; }
        public bool Answer { get; set; } = true;
        public int Asked { get; private set; }
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(NewPath);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(OpenPath);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(BackupPath);
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmRedrawAsync() { Asked++; return Task.FromResult(Answer); }
    }
}
