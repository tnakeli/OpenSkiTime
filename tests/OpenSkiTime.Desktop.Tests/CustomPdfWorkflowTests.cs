using System.Security.Cryptography;
using System.Text;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private static byte[] SyntheticPdf(string marker, int padding = 0) =>
        [.. Encoding.ASCII.GetBytes("%PDF-1.4\n% synthetic " + marker + "\n"), .. new byte[padding], .. "\n%%EOF\n"u8.ToArray()];

    private sealed record CustomPdfSetup(string Root, string Path, SeriesWorkspace Workspace, MainViewModel Vm, RecordingPdfOpener Opener, SeriesDetails Series)
    {
        public Guid First => Series.Competitions.Single(x => x.Values.ShortLabel == "First").Id;
        public Guid Second => Series.Competitions.Single(x => x.Values.ShortLabel == "Second").Id;
        public string Write(string name, byte[] bytes)
        {
            var path = System.IO.Path.Combine(Root, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        public CustomPdfScopeChoice Scope(string label) => Vm.CustomPdfScopes.Single(x => x.Label == label);
    }

    private static async Task<CustomPdfSetup> OpenCustomPdfSeriesAsync()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OpenSkiTime-CustomPdfUI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = System.IO.Path.Combine(root, "race.ost");
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var date = new DateOnly(2026, 12, 12);
        var series = await workspace.CreateAsync(path, new("Synthetic series", "Test location", "Test club", date, date, "FIN", "2026/27"),
            [new("First race", "First", date, Discipline.Slalom, RaceType.Club, 1, 0),
             new("Second race", "Second", date, Discipline.Slalom, RaceType.Club, 1, 0)]);
        var opener = new RecordingPdfOpener();
        var vm = new MainViewModel(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
            recentSeriesStore: new RecentSeriesStore(root), pdfOpener: opener);
        await vm.OpenSeriesCommand.ExecuteAsync(null);
        await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
        return new(root, path, workspace, vm, opener, series);
    }

    private static async Task CleanUpAsync(CustomPdfSetup setup)
    {
        setup.Vm.Dispose();
        await setup.Workspace.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(setup.Root, recursive: true);
    }

    [AvaloniaFact]
    public async Task CustomPdfIsEmbeddedUncheckedForLiveAndOpensFromTheSeriesAfterTheSourceIsDeleted()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            var bytes = SyntheticPdf("rules", 2048);
            var source = setup.Write("Rules 2026.pdf", bytes);
            Assert.Equal(["Whole series", "First", "Second"], vm.CustomPdfScopes.Select(x => x.Label));
            vm.CustomPdfTitle = " Event rules ";
            Assert.True(vm.CanChooseCustomPdf());
            await vm.AddCustomPdfAsync(source);
            File.Delete(source);

            var row = Assert.Single(vm.CustomPdfs);
            Assert.Equal(("Event rules", "Whole series", "Rules 2026.pdf"), (row.Title, row.ScopeLabel, row.FileLabel));
            Assert.False(row.Live);
            Assert.Equal("", vm.CustomPdfTitle);
            Assert.False(vm.IsError);
            var settings = await setup.Workspace.ReadPdfFactoryAsync();
            Assert.False(settings.CustomPdfs.Single().Live);
            Assert.Empty(settings.LiveReports);

            row.OpenCommand.Execute(null);
            for (var i = 0; i < 200 && setup.Opener.Paths.Count == 0; i++) { await Task.Delay(10); }
            var opened = Assert.Single(setup.Opener.Paths);
            Assert.Equal("Rules 2026.pdf", Path.GetFileName(opened));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(opened));
            Assert.False(Path.GetFullPath(opened).StartsWith(setup.Root, StringComparison.OrdinalIgnoreCase));
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task CustomPdfRenameReplaceAndRemoveAreDurableAndRemovalNeedsConfirmation()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            vm.CustomPdfTitle = "Bulletin";
            vm.SelectedCustomPdfScope = setup.Scope("Second");
            await vm.AddCustomPdfAsync(setup.Write("b1.pdf", SyntheticPdf("one")));
            var row = Assert.Single(vm.CustomPdfs);
            Assert.Equal("Second", row.ScopeLabel);
            await row.ToggleLiveCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(vm.CustomPdfs).Live);

            row.PendingTitle = "Bulletin 2";
            await row.RenameCommand.ExecuteAsync(null);
            row = Assert.Single(vm.CustomPdfs);
            Assert.Equal("Bulletin 2", row.Title);
            Assert.True(row.Live);

            var replacement = SyntheticPdf("two", 512);
            await vm.ReplaceCustomPdfAsync(row, setup.Write("b2.pdf", replacement));
            row = Assert.Single(vm.CustomPdfs);
            // Replacing never carries the Live choice over to the new bytes.
            Assert.Equal(("b2.pdf", false, "Second"), (row.FileLabel, row.Live, row.ScopeLabel));
            Assert.Empty((await setup.Workspace.ReadPdfFactoryAsync()).LiveReports);
            Assert.Equal(replacement, (await setup.Workspace.ReadCustomPdfForFileAsync(setup.Path, row.Info.Id)).Bytes);

            // The first Remove only asks; nothing is deleted until the confirmation.
            await row.RemoveCommand.ExecuteAsync(null);
            Assert.Single(vm.CustomPdfs);
            Assert.True(row.ConfirmingRemove);
            Assert.Equal("Confirm remove", row.RemoveLabel);
            Assert.Single((await setup.Workspace.ReadPdfFactoryAsync()).CustomPdfs);
            await row.RemoveCommand.ExecuteAsync(null);
            Assert.Empty(vm.CustomPdfs);
            var settings = await setup.Workspace.ReadPdfFactoryAsync();
            Assert.Empty(settings.CustomPdfs);
            Assert.Empty(settings.LiveReports);
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task InvalidCustomPdfInputsShowActionableErrorsAndStoreNothing()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            // A missing title is reported before any file is chosen.
            vm.CustomPdfTitle = "  ";
            Assert.False(vm.CanChooseCustomPdf());
            Assert.True(vm.IsError);
            Assert.Contains("title", vm.CustomPdfNotice, StringComparison.OrdinalIgnoreCase);

            vm.CustomPdfTitle = "Document";
            await vm.AddCustomPdfAsync(setup.Write("notes.pdf", "not a pdf at all"u8.ToArray()));
            Assert.True(vm.IsError);
            Assert.Contains("%PDF-", vm.CustomPdfNotice);

            await vm.AddCustomPdfAsync(setup.Write("big.pdf", SyntheticPdf("big", CustomPdfRules.MaxDocumentBytes)));
            Assert.True(vm.IsError);
            Assert.Contains("10 MiB", vm.CustomPdfNotice);

            await vm.AddCustomPdfAsync(System.IO.Path.Combine(setup.Root, "missing.pdf"));
            Assert.True(vm.IsError);
            Assert.Contains("not found", vm.CustomPdfNotice);

            Assert.Empty(vm.CustomPdfs);
            Assert.Empty((await setup.Workspace.ReadPdfFactoryAsync()).CustomPdfs);
            Assert.False(vm.IsPdfBusy);
            // The title the operator typed stays for the next try.
            Assert.Equal("Document", vm.CustomPdfTitle);
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task LiveSelectionOffersSeriesPdfsToEveryCompetitionAndCompetitionPdfsOnlyToTheirOwner()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            var seriesBytes = SyntheticPdf("series");
            var firstBytes = SyntheticPdf("first");
            vm.CustomPdfTitle = "For everyone";
            await vm.AddCustomPdfAsync(setup.Write("everyone.pdf", seriesBytes));
            vm.CustomPdfTitle = "First only";
            vm.SelectedCustomPdfScope = setup.Scope("First");
            await vm.AddCustomPdfAsync(setup.Write("first.pdf", firstBytes));
            vm.CustomPdfTitle = "Unchecked";
            await vm.AddCustomPdfAsync(setup.Write("unchecked.pdf", SyntheticPdf("unchecked")));
            foreach (var row in vm.CustomPdfs.Where(x => x.Title != "Unchecked").ToArray())
            { await vm.CustomPdfs.Single(x => x.Title == row.Title).ToggleLiveCommand.ExecuteAsync(null); }

            var settings = await setup.Workspace.ReadPdfFactoryAsync();
            var staged = new Dictionary<Guid, string>();
            string? Stage(CustomPdfInfo info) => staged[info.Id] = "staged-" + info.Id.ToString("N") + ".pdf";
            var empty = (Guid competition) => new LivePdfSelection(competition, []);

            var forFirst = MainViewModel.AddCustomPdfs(empty(setup.First), settings, Stage);
            string Name(string title, string stem) => stem + "-" + settings.CustomPdfs.Single(x => x.Title == title).Id.ToString("N")[..8] + ".pdf";
            Assert.Equal([Name("For everyone", "everyone"), Name("First only", "first")], forFirst.Reports.Select(x => x.FileName));
            Assert.Equal(["For everyone", "First only"], forFirst.Reports.Select(x => x.Title));
            var forSecond = MainViewModel.AddCustomPdfs(empty(setup.Second), settings, Stage);
            var everyone = Assert.Single(forSecond.Reports);
            Assert.Equal((Name("For everyone", "everyone"), "For everyone"), (everyone.FileName, everyone.Title));
            Assert.All(forFirst.Reports.Concat(forSecond.Reports), x => Assert.True(x.Embedded));
            // The selection carries the SHA-256 and a staged file path, never the bytes.
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(seriesBytes)), everyone.ReceiptHash);
            Assert.StartsWith("staged-", everyone.Path);
            // A PDF that could not be staged is still listed, with no path, so the worker reports it instead of dropping it.
            var failed = MainViewModel.AddCustomPdfs(empty(setup.Second), settings, _ => null);
            Assert.Null(Assert.Single(failed.Reports).Path);
            Assert.Null(failed.Reports[0].ReceiptHash);
            // Nothing is offered to a competition when no custom PDF is checked.
            var none = await setup.Workspace.ReadPdfFactoryAsync();
            foreach (var row in vm.CustomPdfs.Where(x => x.Live).ToArray())
            { await vm.CustomPdfs.Single(x => x.Title == row.Title).ToggleLiveCommand.ExecuteAsync(null); }
            Assert.Empty(MainViewModel.AddCustomPdfs(empty(setup.First), await setup.Workspace.ReadPdfFactoryAsync(), Stage).Reports);
            Assert.NotEmpty(none.LiveReports);
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task RemovingARenamedOrReplacedPdfChangesTheOfferedSelection()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            vm.CustomPdfTitle = "Rules";
            await vm.AddCustomPdfAsync(setup.Write("rules.pdf", SyntheticPdf("v1")));
            await vm.CustomPdfs.Single().ToggleLiveCommand.ExecuteAsync(null);
            LivePdfSource Offer(PdfFactorySettings s) => Assert.Single(MainViewModel.AddCustomPdfs(new(setup.First, []), s, i => "p-" + i.Sha256).Reports);
            var before = Offer(await setup.Workspace.ReadPdfFactoryAsync());

            var row = vm.CustomPdfs.Single();
            row.PendingTitle = "Rules 2";
            await row.RenameCommand.ExecuteAsync(null);
            var renamed = Offer(await setup.Workspace.ReadPdfFactoryAsync());
            Assert.Equal(("Rules 2", before.ReceiptHash), (renamed.Title, renamed.ReceiptHash));
            Assert.NotEqual(before, renamed);

            await vm.ReplaceCustomPdfAsync(vm.CustomPdfs.Single(), setup.Write("rules-v2.pdf", SyntheticPdf("v2")));
            // The replacement is not offered until the operator ticks Live for it again.
            Assert.Empty(MainViewModel.AddCustomPdfs(new(setup.First, []), await setup.Workspace.ReadPdfFactoryAsync(), i => "p-" + i.Sha256).Reports);
            await vm.CustomPdfs.Single().ToggleLiveCommand.ExecuteAsync(null);
            var replaced = Offer(await setup.Workspace.ReadPdfFactoryAsync());
            Assert.Equal("rules-v2-" + vm.CustomPdfs.Single().Info.Id.ToString("N")[..8] + ".pdf", replaced.FileName);
            Assert.NotEqual(before.ReceiptHash, replaced.ReceiptHash);

            await vm.CustomPdfs.Single().RemoveCommand.ExecuteAsync(null);
            await vm.CustomPdfs.Single().RemoveCommand.ExecuteAsync(null);
            Assert.Empty(MainViewModel.AddCustomPdfs(new(setup.First, []), await setup.Workspace.ReadPdfFactoryAsync(), i => "p-" + i.Sha256).Reports);
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task RemovingOneOfTwoSameNamedPdfsKeepsTheSurvivorsPublishedNameAndNeverReusesTheRemovedName()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            // Both files are called rules.pdf (in different folders), so both sanitize to the same live name.
            Directory.CreateDirectory(Path.Combine(setup.Root, "other"));
            vm.CustomPdfTitle = "Rules A";
            await vm.AddCustomPdfAsync(setup.Write("rules.pdf", SyntheticPdf("a")));
            vm.CustomPdfTitle = "Rules B";
            await vm.AddCustomPdfAsync(setup.Write(Path.Combine("other", "rules.pdf"), SyntheticPdf("b")));
            foreach (var row in vm.CustomPdfs.ToArray()) { await vm.CustomPdfs.Single(x => x.Title == row.Title).ToggleLiveCommand.ExecuteAsync(null); }

            var both = await setup.Workspace.ReadPdfFactoryAsync();
            LivePdfSource[] Offer(PdfFactorySettings s) => [.. MainViewModel.AddCustomPdfs(new(setup.First, []), s, i => "p-" + i.Sha256).Reports];
            var before = Offer(both);
            Assert.Equal(2, before.Select(x => x.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            var a = before.Single(x => x.Title == "Rules A");
            var b = before.Single(x => x.Title == "Rules B");

            await vm.CustomPdfs.Single(x => x.Title == "Rules A").RemoveCommand.ExecuteAsync(null);
            await vm.CustomPdfs.Single(x => x.Title == "Rules A").RemoveCommand.ExecuteAsync(null);
            var after = Offer(await setup.Workspace.ReadPdfFactoryAsync());
            var survivor = Assert.Single(after);
            Assert.Equal(b.FileName, survivor.FileName);
            Assert.NotEqual(a.FileName, survivor.FileName);
        }
        finally { await CleanUpAsync(setup); }
    }

    [AvaloniaFact]
    public async Task ClosingTheSeriesClearsCustomPdfRowsAndNotices()
    {
        var setup = await OpenCustomPdfSeriesAsync();
        try
        {
            var vm = setup.Vm;
            vm.CustomPdfTitle = "Kept";
            await vm.AddCustomPdfAsync(setup.Write("kept.pdf", SyntheticPdf("kept")));
            Assert.Single(vm.CustomPdfs);
            Assert.NotEqual("", vm.CustomPdfNotice);
            vm.CustomPdfTitle = "Typed";
            await vm.CloseSeriesCommand.ExecuteAsync(null);
            await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
            Assert.Empty(vm.CustomPdfs);
            Assert.Empty(vm.CustomPdfScopes);
            Assert.Null(vm.SelectedCustomPdfScope);
            Assert.Equal(("", ""), (vm.CustomPdfTitle, vm.CustomPdfNotice));
        }
        finally { await CleanUpAsync(setup); }
    }

    [Fact]
    public async Task StagingWritesTheExactBytesOnceAndRejectsBytesThatDifferFromTheNamedHash()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenSkiTime-Staging-" + Guid.NewGuid().ToString("N"));
        using var staging = new CustomPdfStaging(root);
        try
        {
            var bytes = SyntheticPdf("stage", 100);
            var info = new CustomPdfInfo(Guid.NewGuid(), "Stage", CustomPdfScope.Series, null, "stage.pdf", bytes.Length,
                CustomPdfRules.Sha256(bytes), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
            var reads = 0;
            Task<byte[]> Read() { reads++; return Task.FromResult(bytes); }
            var path = await staging.StageForLiveAsync(info, Read);
            Assert.Equal(info.Sha256 + ".pdf", Path.GetFileName(path));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            Assert.Equal(path, await staging.StageForLiveAsync(info, Read));
            Assert.Equal(1, reads);
            // A staged file that disappeared is written again.
            File.Delete(path);
            Assert.Equal(path, await staging.StageForLiveAsync(info, Read));
            Assert.Equal(2, reads);
            var other = info with { Sha256 = new string('a', 64) };
            await Assert.ThrowsAsync<IOException>(() => staging.StageForLiveAsync(other, Read));
            Assert.False(File.Exists(Path.Combine(root, "live", other.Sha256 + ".pdf")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "live"), "*.tmp"));
        }
        finally { staging.Dispose(); }
        Assert.False(Directory.Exists(root));
    }
}
