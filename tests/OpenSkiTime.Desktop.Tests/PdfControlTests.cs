using Avalonia.Headless.XUnit;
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
    [AvaloniaTheory]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task PdfClientsGenerateClubRunOneAndOverallResultsIndependently(string channel)
    {
        var root = Directory.CreateTempSubdirectory("ost-club-pdf-");
        try
        {
            var local = Path.Combine(root.FullName, "local");
            var path = Path.Combine(root.FullName, "race.ost");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 12, 1);
            var race = new CompetitionValues("Synthetic SL", "SL", date, Discipline.Slalom, RaceType.Club, 2, 0);
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Club", date, date, "FIN", "2026/27"), [race]);
            var competition = series.Competitions.Single().Id;
            var athlete = new CompetitorValues("TEST", "Racer", 2000, null, "FIN", "Club", Gender.Female);
            var entry = await workspace.SaveDeskRowAsync(null, athlete, competition, true, null, series.Revision);
            var plan = FlexStartOrder.FirstRun(competition, race, null, [new(entry.Value.Id, athlete, null, "All")],
                PointsListSource.None, new(), new([new("All", ["All"], new(), new(), "seed")]));
            var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            var list = (await workspace.SaveStartListAsync(new(plan, entry.Revision, "Test", "Draw", at))).Revisions.Single();
            await workspace.Timing!.SelectRunAsync(list.Id);
            await workspace.Timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Value.Id, Hundredths: 5123), "Test", "Synthetic time");
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            foreach (var name in new[] { "Results - Run 1", "Results" })
            {
                var status = await client.CallAsync("pdf.status", new { competition });
                var row = status.Result!.Value.GetProperty("reports").EnumerateArray().Single(x => x.GetProperty("displayName").GetString() == name);
                await client.CallAsync("pdf.generate", new { request_id = Guid.NewGuid(), basis = status.Basis, competition, report = row.GetProperty("id").GetString() });
            }
            Assert.Equal(2, (await workspace.ReadPdfFactoryAsync()).Reports.Count);
            Assert.True(File.Exists(Path.Combine(root.FullName, "SL", "SL_2026-12-01_Results_Run1.pdf")));
            Assert.True(File.Exists(Path.Combine(root.FullName, "SL", "SL_2026-12-01_Results.pdf")));
            await vm.Window.PrepareWindowCloseAsync();
        }
        finally { root.Delete(true); }
    }

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task PdfClientsShareTheDesktopProfileAndReviewTheExactExistingOutput(string channel)
    {
        var f = await BuildExtraImpulseFixtureAsync();
        var local = Path.Combine(f.Folder, "local");
        var preferences = new UiPreferencesStore(local);
        preferences.SaveAiControl(true, true);
        using var handler = new FisHandler(_ => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var vm = NewExtraImpulseViewModel(f, http, preferences: preferences);
        try
        {
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.PdfFactory.ShowPdfFactoryCommand.ExecuteAsync(null);
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            var initial = await client.CallAsync("pdf.status", new { });
            await client.CallAsync("pdf.profile", new { request_id = Guid.NewGuid(), basis = initial.Basis, top = "19.5" });
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal(19.5m, vm.PdfFactory.PdfTopMargin);
            var race = new { competition = f.CompetitionId };
            var read = await client.CallAsync("pdf.status", race);
            var selected = read.Result!.Value.GetProperty("reports").EnumerateArray().First(x =>
                x.GetProperty("id").GetString()!.Contains("/StartList/", StringComparison.Ordinal));
            var request = new { request_id = Guid.NewGuid(), basis = read.Basis, race.competition, report = selected.GetProperty("id").GetString() };
            await client.CallAsync("pdf.generate", request);
            var file = Path.Combine(f.Folder, selected.GetProperty("relativePath").GetString()!);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file)));
            var second = request with { request_id = Guid.NewGuid(), basis = (await client.CallAsync("pdf.status", race)).Basis };
            await client.CallAsync("pdf.regenerate", second, expectApproval: true);
            vm.Control.RefreshApproval();
            Assert.Contains(hash, vm.Control.Approval!.Preview, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(file), vm.Control.Approval.Preview, StringComparison.Ordinal);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { second.request_id, seconds = 10 });
            var after = await client.CallAsync("pdf.status", race);
            var generated = after.Result!.Value.GetProperty("reports").EnumerateArray().Single(x =>
                x.GetProperty("id").GetString() == request.report);
            Assert.Equal("Generated", generated.GetProperty("status").GetString());
            vm.PdfFactory.CustomPdfTitle = "Course map";
            Assert.Contains(EditorKind.Pdf, f.Workspace.Session.Edits.Kinds);
            await vm.PdfFactory.AddCustomPdfAsync(file);
            var row = Assert.Single(vm.PdfFactory.CustomPdfs);
            Assert.DoesNotContain(EditorKind.Pdf, f.Workspace.Session.Edits.Kinds);
            // A save just before the operator starts typing must not recreate the row during refresh.
            await client.CallAsync("pdf.profile", new { request_id = Guid.NewGuid(),
                basis = (await client.CallAsync("pdf.status", new { })).Basis, top = "18" });
            row.PendingTitle = "Slalom map";
            Assert.Contains(EditorKind.Pdf, f.Workspace.Session.Edits.Kinds);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Same(row, Assert.Single(vm.PdfFactory.CustomPdfs));
            Assert.Equal("Slalom map", row.PendingTitle);
            row.PendingTitle = row.Title;
            Assert.DoesNotContain(EditorKind.Pdf, f.Workspace.Session.Edits.Kinds);
            await vm.Edits.RefreshSavedDataAsync();
            Assert.Equal(18m, vm.PdfFactory.PdfTopMargin);
            row = Assert.Single(vm.PdfFactory.CustomPdfs);
            await row.RemoveCommand.ExecuteAsync(null);
            Assert.True(row.ConfirmingRemove);
            Assert.Contains(EditorKind.Pdf, f.Workspace.Session.Edits.Kinds);
            Assert.Empty(handler.Calls);
        }
        finally
        {
            await vm.Window.PrepareWindowCloseAsync();
            vm.Dispose();
            await f.Workspace.DisposeAsync();
            Directory.Delete(f.Folder, true);
        }
    }
}
