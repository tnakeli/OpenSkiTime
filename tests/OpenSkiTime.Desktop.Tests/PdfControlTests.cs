using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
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
