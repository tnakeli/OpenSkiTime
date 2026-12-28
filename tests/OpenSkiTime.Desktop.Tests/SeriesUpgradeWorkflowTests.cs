using System.IO.Compression;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

// A file of an earlier version is upgraded only when the operator says so.
public sealed class SeriesUpgradeWorkflowTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOfAnEarlierVersionIsUpgradedOnlyWhenTheOperatorSaysSo(bool upgrade)
    {
        var folder = Directory.CreateTempSubdirectory("openskitime-upgrade-").FullName;
        try
        {
            var path = Path.Combine(folder, "older.ost");
            using (var packed = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "race-baseline", "training.ost.gz")), CompressionMode.Decompress))
            using (var file = File.Create(path)) { await packed.CopyToAsync(file); }
            var original = await File.ReadAllBytesAsync(path);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var dialogs = new Dialogs(path, upgrade);
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));

            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);

            Assert.Equal(["older.ost"], dialogs.Asked);
            Assert.Equal(upgrade, workspace.IsOpen);
            Assert.Equal(upgrade ? 1 : 0, Directory.GetFiles(folder, "older.v5-backup-*.ost").Length);
            if (upgrade)
            {
                Assert.Equal("Synthetic Club Evening", vm.Series.Name);
                await workspace.CloseAsync();
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                Assert.True(workspace.IsOpen);
                Assert.Single(dialogs.Asked); // Once is enough.
            }
            else
            {
                Assert.Equal("The event series was not opened. The file was not changed.", vm.Window.StatusMessage);
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class Dialogs(string path, bool upgrade) : IFileDialogs
    {
        public List<string> Asked { get; } = [];
        public Task<bool> ConfirmUpgradeAsync(string fileName) { Asked.Add(fileName); return Task.FromResult(upgrade); }
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(path);
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
    }
}
