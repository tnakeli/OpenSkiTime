using Avalonia.Headless.XUnit;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task TimingReportAlwaysNeedsAnOperatorAndSendsExactlyTheDesktopBytes(string channel)
    {
        var f = await BuildExtraImpulseFixtureAsync();
        var local = Path.Combine(f.Folder, "local");
        var preferences = new UiPreferencesStore(local);
        preferences.SaveAiControl(true, true, skipApprovals: true);
        using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "OK", test: true, codex: "9991")));
        using var http = new HttpClient(handler);
        var vm = NewExtraImpulseViewModel(f, http, preferences: preferences);
        try
        {
            async Task CaptureFinish(DateOnly date)
            {
                var clock = new SimulatorTimingSource();
                await f.Workspace.Auxiliary!.StartAsync(f.List.Id, AuxiliaryTimingRole.B, clock, new("B fixture", "Synthetic", date), "Operator");
                await clock.PulseAndSaveAsync(1, new TimeOnly(12, 1).Ticks + 1_234_567, TestContext.Current.CancellationToken);
                await f.Workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
            }

            // Replace the fixture's manual finish with an automatic reading of the same value.
            var date = f.List.Plan.Competition.Date;
            await CaptureFinish(date);
            var original = (await f.Workspace.ReadTimingReportAsync(f.CompetitionId))!.Values;
            var withoutFinish = ReportTimes.WithAssociations(original, original.Associations
                .Where(x => x.Role != TimingReportImageRole.B || x.Channel != 1).ToArray());
            await f.Workspace.SaveTimingReportAsync(withoutFinish, (await f.Workspace.ReadAsync()).Revision,
                "Operator", "Use captured finish", new DateTimeOffset(2026, 10, 3, 12, 2, 0, TimeSpan.Zero));

            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            vm.TimingReport.ReportReviewed = true; vm.TimingReport.ReportCertified = true;
            Assert.True(await vm.TimingReport.FlushTimingReportAsync());
            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            var expected = Assert.Single(await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId)).Xml;
            var race = new { competition = f.CompetitionId };
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            var basis = (await client.CallAsync("report.missing", race)).Basis!;
            // A real local replay goes through the desktop connector, decoder, preview and acceptance.
            var replayFile = Path.Combine(f.Folder, "timy.txt");
            await File.WriteAllTextAsync(replayFile, "0001 C0 12:00:00.1234567\r\n");
            var read = new { request_id = Guid.NewGuid(), basis, race.competition, run = 1, role = "B", source = "ReplayFile", path = replayFile };
            await client.CallAsync("report.device", read);
            await client.CallAsync("requests.wait", new { read.request_id, seconds = 10 });
            var preview = await client.CallAsync("lookups.show", new { operation = read.request_id });
            var source = preview.Result!.Value.GetProperty("rows")[0].GetProperty("proposed").GetProperty("source");
            Assert.Equal("DeviceRead", source.GetProperty("method").GetString());
            Assert.Contains("replay-sha256-", source.GetProperty("evidence").GetString(), StringComparison.Ordinal);
            await client.CallAsync("report.apply", new { request_id = Guid.NewGuid(), basis, race.competition, operation = read.request_id, items = "1" });
            basis = (await client.CallAsync("report.missing", race)).Basis!;
            await client.CallAsync("report.time", new { request_id = Guid.NewGuid(), basis, race.competition,
                field = "Sync", time = "11:00:00.0000" });
            var draft = (await f.Workspace.ReadTimingReportAsync(f.CompetitionId))!.Values;
            Assert.Equal(ReportTimeMethod.Agent, draft.Sync!.Source!.Method);
            Assert.False(draft.Sync.Verified);
            Assert.False(draft.CertifyFis);
            // These readings have the original values and different sources. The operator certifies this draft on
            // the desktop. Its approval must point to it, including when a client later exports the identical XML.
            await vm.TimingReport.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            vm.TimingReport.ReportReviewed = true; vm.TimingReport.ReportCertified = true;
            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage + " / " + vm.TimingReport.ReportValidation);
            var latest = (await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId))[^1];
            Assert.Equal(expected, latest.Xml);
            Assert.Equal((await f.Workspace.ReadTimingReportAsync(f.CompetitionId))!.Revision, latest.DraftRevision);
            var export = new { request_id = Guid.NewGuid(), basis = (await client.CallAsync("report.missing", race)).Basis!,
                race.competition, revision = latest.Revision, path = Path.Combine(f.Folder, "certified.xml") };
            await client.CallAsync("report.export", export, expectApproval: true);
            vm.Control.RefreshApproval();
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { export.request_id, seconds = 10 });
            Assert.Equal(expected, await File.ReadAllBytesAsync(export.path));
            var request = new { request_id = Guid.NewGuid(), basis = (await client.CallAsync("report.missing", race)).Basis!,
                race.competition, scenario = "ValidateOnly" };
            await client.CallAsync("report.test", request, expectApproval: true);
            Assert.Empty(handler.Calls);
            vm.Control.RefreshApproval();
            Assert.True(vm.Control.SkipApprovals);
            Assert.Contains("Agent · Sync · 11:00:00.0000", vm.Control.Approval!.Preview, StringComparison.Ordinal);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            var sent = await client.CallAsync("requests.wait", new { request.request_id, seconds = 10 });
            Assert.Equal("received", sent.Result!.Value.GetProperty("state").GetString());
            Assert.Equal(expected, Assert.Single(handler.Calls).File);
            var replay = await client.CallAsync("report.test", request);
            Assert.Equal(sent.Result.Value.GetRawText(), replay.Result!.Value.GetRawText());
            Assert.Single(handler.Calls);

            // The A fingerprint and the approved XML are unchanged. Only the second B source is new.
            await CaptureFinish(date.AddDays(-1));
            var missing = await client.CallAsync("report.missing", race);
            Assert.True(missing.Result!.Value.GetProperty("refresh").GetBoolean());
            var blocked = export with { request_id = Guid.NewGuid(), basis = missing.Basis!, path = Path.Combine(f.Folder, "new.xml") };
            await client.CallAsync("report.export", blocked, expectedError: ControlErrors.Blocked);
            Assert.False(File.Exists(blocked.path));
            await File.WriteAllTextAsync(export.path, "keep");
            await client.CallAsync("report.replace", blocked with { request_id = Guid.NewGuid(), path = export.path },
                expectedError: ControlErrors.Blocked);
            Assert.Equal("keep", await File.ReadAllTextAsync(export.path));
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
