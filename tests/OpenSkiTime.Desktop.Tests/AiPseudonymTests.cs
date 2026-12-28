using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using UglyToad.PdfPig;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task CopyingAPseudonymDoesNotCopyThePersonalDataFromTheGrid()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "race.ost");
            var date = new DateOnly(2026, 12, 1);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(path, new("Example", "Test", "Test", date, date, "FIN", "2026/27"));
            var saved = await workspace.SaveDeskRowAsync(null, new("Private", "Athlete", 2005, "990301", "FIN", "Club", Gender.Female),
                null, false, null, series.Revision);
            await workspace.CloseAsync();
            var preferences = new UiPreferencesStore(root);
            preferences.SaveAiPseudonyms(true);
            preferences.SaveAiControl(true);
            var window = new MainWindow { Width = 1280, Height = 800, WindowState = WindowState.Normal };
            var exchange = new EntryExchangeStub();
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, entryExchange: exchange,
                uiPreferencesStore: preferences, recentSeriesStore: new(root), backupPreferencesStore: new(root), fisStore: new(root));
            vm.AuditTrail.LoadUiPreferences();
            window.DataContext = vm;
            window.Show();
            try
            {
                await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
                await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
                vm.Competitors.SelectedCompetitorRow = vm.Competitors.VisibleCompetitors.Single(x => x.Id == saved.Value.Id);
                window.UpdateLayout();
                var aliases = window.FindControl<SelectableTextBlock>("CompetitorAliases")!;
                var expected = workspace.Session.Aliases.Competitor(saved.Value.Id);
                Assert.True(aliases.Focus());
                aliases.SelectionStart = 0;
                aliases.SelectionEnd = expected.Length;
                window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(exchange.CopiedText);
                Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
            }
            finally
            {
                Assert.True(await vm.Window.PrepareWindowCloseAsync(), vm.Window.StatusMessage);
                window.Close();
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiPseudonymsFollowOneStarterAcrossCliMcpDesktopAndPdf()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "HiddenFile.ost");
            var local = Path.Combine(root, "local");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiPseudonyms(true);
            preferences.SaveAiControl(true, true);
            await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 1);
            var initial = await other.CreateAsync(path, new("HiddenEvent", "Venue", "HiddenClub", date, date, "FIN", "2026/27"));
            var saved = await other.SaveCompetitionAsync(null, new("HiddenRace", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0), initial.Revision);
            var competition = saved.Competitions[0].Id;
            var starter = await other.SaveDeskRowAsync(null, new("Synthetic", "Athlete", 2005, "990301", "FIN", "FirstClub", Gender.Female),
                competition, true, null, saved.Revision);
            var reserve = await other.SaveDeskRowAsync(null, new("Practice", "Reserve", 2003, "990302", "FIN", "HiddenClub", Gender.Female),
                null, false, null, starter.Revision);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            Assert.True(vm.Control.AiPseudonyms);
            await using var cli = new RaceClient(local, "cli");
            await using var mcp = new RaceClient(local, "mcp");
            await mcp.InitializeAsync();

            JsonElement Safe(ControlReply reply)
            {
                var text = JsonSerializer.Serialize(reply, ControlJson.Default.ControlReply);
                foreach (var secret in new[] { "HiddenFile", "HiddenEvent", "HiddenRace", "FirstClub", "HiddenClub",
                    "Synthetic", "Practice", "990301", "990302", starter.Value.Id.ToString(), reserve.Value.Id.ToString(), "PrivateFirst" })
                { Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase); }
                return reply.Result ?? default;
            }

            var status = Safe(await cli.CallAsync("app.status", new { }));
            Assert.True(status.GetProperty("pseudonymised").GetBoolean());
            Assert.True(Safe(await mcp.CallAsync("app.status", new { })).GetProperty("pseudonymised").GetBoolean());
            Assert.Equal(ControlErrors.Invalid, (await ControlCall(local, "competitors.find", new { category = "U16" })).Error?.Code);
            Assert.Equal(ControlErrors.Invalid, (await ControlCall(local, "timing.ranking", new { competition, run = 1, @class = "U16" })).Error?.Code);
            var draw = new { competition, run = 1, first_bib = 53 };
            var preview = await mcp.CallAsync("startlists.preview", draw);
            var firstPreview = Safe(preview).GetProperty("rows")[0];
            Assert.False(firstPreview.TryGetProperty("bib", out _));
            Assert.False(firstPreview.TryGetProperty("position", out _));
            var person = firstPreview.GetProperty("competitorId").GetString()!;
            Assert.StartsWith("Competitor ", person, StringComparison.Ordinal);
            await cli.CallAsync("startlists.prepare", new { request_id = Guid.NewGuid(), basis = preview.Basis, competition, run = 1, first_bib = 53 });
            var list = Safe(await mcp.CallAsync("startlists.show", new { competition, run = 1 }));
            Assert.Equal(person, list.GetProperty("rows")[0].GetProperty("competitorId").GetString());
            var listId = list.GetProperty("context").GetProperty("id").GetGuid();
            var initialBib = new { competition, run = 1, bib = 53, list = listId };
            var beforeRenumber = await cli.CallAsync("competitors.show", initialBib);
            var currentList = await cli.CallAsync("startlists.show", new { competition, run = 1 });
            await mcp.CallAsync("startlists.bibs", new { request_id = Guid.NewGuid(), basis = currentList.Basis,
                competition, run = 1, list = listId, first_bib = 54 });
            Assert.NotNull((await ControlCall(local, "competitors.show", initialBib)).Error);
            var prior = Guid.NewGuid();
            Assert.Equal(ControlErrors.Conflict, (await ControlCall(local, "competitors.save", new
                { request_id = prior, basis = beforeRenumber.Basis, id = person, first_name = "Stale" }, prior)).Error?.Code);
            var updatedList = Safe(await mcp.CallAsync("startlists.show", new { competition, run = 1 }));
            var bib = new { competition, run = 1, bib = 54, list = updatedList.GetProperty("context").GetProperty("id").GetGuid() };
            var record = await cli.CallAsync("competitors.show", bib);
            Assert.Equal(person, Safe(record).GetProperty("id").GetString());
            var entries = Safe(await mcp.CallAsync("competitors.find", new { })).GetProperty("rows");
            var club = entries.EnumerateArray().Single(x => x.GetProperty("id").GetString() != person).GetProperty("club").GetString()!;
            Assert.StartsWith("Club ", club, StringComparison.Ordinal);
            Assert.Equal(0, Safe(await cli.CallAsync("competitors.find", new { text = "HiddenClub" })).GetProperty("total").GetInt32());

            var invalid = Guid.NewGuid();
            var bad = await ControlCall(local, "competitors.save", new { request_id = invalid, basis = record.Basis,
                id = person, club = "Club C01" }, invalid);
            Safe(bad);
            Assert.Equal(ControlErrors.Invalid, bad.Error?.Code);
            Assert.NotNull((await ControlCall(local, "competitors.show", new { id = starter.Value.Id })).Error);
            Assert.NotNull((await ControlCall(local, "competitors.show", bib with { list = Guid.NewGuid() })).Error);
            Assert.NotNull((await ControlCall(local, "competitors.show", bib with { bib = 55 })).Error);
            var change = new { request_id = Guid.NewGuid(), basis = record.Basis, id = person, club };
            Safe(await mcp.CallAsync("competitors.save", change));
            var changed = await mcp.CallAsync("competitors.show", new { id = person });
            Assert.Equal(club, Safe(changed).GetProperty("club").GetString());
            Safe(await cli.CallAsync("competitors.save", new { request_id = Guid.NewGuid(), basis = changed.Basis,
                id = person, first_name = "PrivateFirst" }));
            var stale = Guid.NewGuid();
            Assert.Equal(ControlErrors.Conflict, (await ControlCall(local, "competitors.save",
                new { request_id = stale, basis = record.Basis, id = person, club }, stale)).Error?.Code);
            await vm.Edits.RefreshSavedDataAsync();
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var row = vm.Competitors.VisibleCompetitors.Single(x => x.Id == starter.Value.Id);
            vm.Competitors.SelectedCompetitorRow = row;
            Assert.Contains(person, vm.Competitors.SelectedAliases, StringComparison.Ordinal);
            Assert.Contains(club, vm.Competitors.SelectedAliases, StringComparison.Ordinal);
            Assert.Equal("HiddenClub", row.Club);
            Assert.Equal("PrivateFirst", row.FirstName);
            Assert.Equal("Reserve", vm.Competitors.VisibleCompetitors.Single(x => x.Id == reserve.Value.Id).FirstName);

            var audit = Safe(await mcp.CallAsync("audit.search", new { limit = 1 }));
            var key = audit.GetProperty("rows")[0].GetProperty("record").GetString();
            Assert.StartsWith("Record ", key, StringComparison.Ordinal);
            Safe(await cli.CallAsync("audit.show", new { record = key }));
            var pdf = await cli.CallAsync("pdf.status", new { competition });
            var report = Safe(pdf).GetProperty("reports").EnumerateArray().Select(x => x.GetProperty("id").GetString()!)
                .Single(x => x.Contains("/CompetitionEntries/", StringComparison.Ordinal));
            Safe(await mcp.CallAsync("pdf.generate", new { request_id = Guid.NewGuid(), basis = pdf.Basis, competition, report }));
            var file = Assert.Single(Directory.GetFiles(root, "*.pdf", SearchOption.AllDirectories));
            using (var document = PdfDocument.Open(file))
            {
                var words = string.Join(" ", document.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
                Assert.Contains("SYNTHETIC", words, StringComparison.Ordinal);
                Assert.Contains("PrivateFirst", words, StringComparison.Ordinal);
                Assert.Contains("HiddenClub", words, StringComparison.Ordinal);
                Assert.DoesNotContain(person, words, StringComparison.Ordinal);
            }

            var fresh = await cli.CallAsync("competitors.show", new { id = person });
            Assert.Equal(person, Safe(fresh).GetProperty("id").GetString());
            Safe(await mcp.CallAsync("competitors.remove", new { request_id = Guid.NewGuid(), basis = fresh.Basis, id = person }, expectApproval: true));
            vm.Control.RefreshApproval();
            Assert.Contains("SYNTHETIC", vm.Control.Approval!.Preview, StringComparison.Ordinal);
            Assert.Contains("PrivateFirst", vm.Control.Approval.Preview, StringComparison.Ordinal);
            Assert.Contains("HiddenClub", vm.Control.Approval.Preview, StringComparison.Ordinal);
            await vm.Control.RejectRequestCommand.ExecuteAsync(vm.Control.Approval);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            Assert.NotNull((await ControlCall(local, "competitors.show", new { id = person })).Error);
            var reopened = await cli.CallAsync("competitors.show", bib);
            var newPerson = Safe(reopened).GetProperty("id").GetString();
            Assert.NotEqual(person, newPerson);
            var oldClub = Guid.NewGuid();
            Assert.NotNull((await ControlCall(local, "competitors.save",
                new { request_id = oldClub, basis = reopened.Basis, id = newPerson, club }, oldClub)).Error);
            var previous = vm.Control.AiControlInstance;
            await vm.Control.ToggleAiPseudonymsCommand.ExecuteAsync(null);
            Assert.NotEqual(previous, vm.Control.AiControlInstance);
            Assert.False(preferences.Load().AiPseudonyms);
            Assert.Null(vm.Competitors.SelectedAliases);
            Assert.False((await mcp.CallAsync("app.status", new { })).Result!.Value.GetProperty("pseudonymised").GetBoolean());
            var plain = (await cli.CallAsync("competitors.show", new { id = starter.Value.Id })).Result!.Value;
            Assert.Equal("PrivateFirst", plain.GetProperty("firstName").GetString());
            Assert.Equal("HiddenClub", plain.GetProperty("club").GetString());
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
        }
        finally { Directory.Delete(root, true); }
    }
}
