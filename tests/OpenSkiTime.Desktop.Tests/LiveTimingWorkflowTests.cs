using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Tests;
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
    [Trait("Shard", "2")]
    public async Task PostDrawFisOnlySessionShowsAnnouncementWarningAndLocalAndCloudReceiveFullText()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-fis-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var cloud = new ServerProcess();
            await cloud.Start();
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic series", "Slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic SL", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "9754"), series.Revision);
            var competition = Assert.Single(series.Competitions);
            var revision = series.Revision;
            for (var i = 0; i < 12; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Synthetic", 2000, $"{123456 + i}", "FIN", "Test Club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            var window = new Window();
            window.Show();
            try
            {
                var longNotice = new string('x', 201);
                await VerifyFisOnlyAnnouncementsAsync(vm, window, competition.Id, longNotice);

                vm.Live.LiveLocalEndpoint = $"http://localhost:{ProcessFixture.Port()}";
                vm.Live.LiveCloudEndpoint = cloud.Endpoint;
                vm.Settings.LivePublisherKeyInput = cloud.PublisherKey;
                vm.Settings.SaveLivePublisherKeyCommand.Execute(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                await vm.Live.LiveChannels[0].StartCommand.ExecuteAsync(null);
                await vm.Live.LiveChannels[1].StartCommand.ExecuteAsync(null);
                await LiveUiUntil(() => vm.Live.LiveChannels[0].Status == "Running" && vm.Live.LiveChannels[1].Status == "Running");
                using var http = new HttpClient();
                await LiveApiUntil(http, vm.Live.LiveLocalEndpoint, new Uri(vm.Live.LiveChannels[0].PublicUrl).Segments[^1],
                    s => s.Announcements is [var notice] && notice.Text == longNotice);
                await LiveApiUntil(http, vm.Live.LiveCloudEndpoint, new Uri(vm.Live.LiveChannels[1].PublicUrl).Segments[^1],
                    s => s.Announcements is [var notice] && notice.Text == longNotice);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task VerifyFisOnlyAnnouncementsAsync(DesktopViewModels vm, Window owner, Guid competitionId, string longNotice)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var stop = new CancellationTokenSource();
        listener.Start();
        var acknowledgements = AcknowledgeFisAsync(listener, stop.Token);
        try
        {
            vm.Live.LiveFisUseTcp = true;
            vm.Live.LiveFisTcpHost = "127.0.0.1";
            vm.Live.LiveFisTcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            vm.Live.LiveFisPassword = "pw-test";
            Assert.False(vm.Live.CanManageAnnouncements);
            var fis = vm.Live.LiveChannels[2];
            await fis.StartCommand.ExecuteAsync(null);
            await LiveUiUntil(() => fis.Status == "Running" && vm.Live.CanManageAnnouncements);
            Assert.Equal("Stopped", vm.Live.LiveChannels[0].Status);
            Assert.Equal("Stopped", vm.Live.LiveChannels[1].Status);
            var dialog = new AnnouncementDialog(vm.Live, competitionId, []);
            dialog.Show(owner);
            try
            {
                var input = dialog.FindControl<TextBox>("AnnouncementText")!;
                var warning = dialog.FindControl<TextBlock>("FisTruncationWarning")!;
                input.Text = " " + longNotice[..200] + " ";
                Dispatcher.UIThread.RunJobs();
                Assert.False(warning.IsVisible);
                input.Text = longNotice;
                Dispatcher.UIThread.RunJobs();
                Assert.True(warning.IsVisible);
                Assert.Contains("200 characters", warning.Text, StringComparison.Ordinal);
                var saved = await vm.Live.ChangeLiveAnnouncementsAsync(competitionId,
                    new(AnnouncementAction.Post, "Race desk", DateTimeOffset.UtcNow, input.Text));
                Assert.Equal(longNotice, Assert.Single(saved).Text);
            }
            finally { dialog.Close(); }
            await fis.StopCommand.ExecuteAsync(null);
            await LiveUiUntil(() => !vm.Live.CanManageAnnouncements);
        }
        finally
        {
            await stop.CancelAsync();
            await acknowledgements;
        }
    }

    private static async Task AcknowledgeFisAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[4096];
            var pending = "";
            const string closing = "</livetiming>";
            int length;
            while ((length = await reader.ReadAsync(buffer, ct)) > 0)
            {
                pending += new string(buffer, 0, length);
                var end = pending.IndexOf(closing, StringComparison.Ordinal);
                if (end < 0) { continue; }
                end += closing.Length;
                var sequence = XDocument.Parse(pending[..end]).Root!.Attribute("sequence")!.Value;
                pending = pending[end..];
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"<livetiming sequence=\"{sequence}\"/>"), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData(RaceType.Club)]
    [InlineData(RaceType.Fis)]
    public async Task CompetitionsPublishesBeforeDrawAndClubTimingTransitionsOnTheSameUrl(RaceType raceType)
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-pre-draw-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 12, 1);
            var series = await workspace.CreateAsync(file, new("Synthetic series", "Slope", "Test club", date, date, "FIN", "2026/27"));
            var calendar = new CompetitionCalendarData(2027, "Test slope", "FIN", "FIS", "W");
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic SL", "SL", date, Discipline.Slalom, raceType, 1, 0,
                raceType == RaceType.Fis ? "1234" : null, Calendar: calendar), series.Revision);
            var competition = Assert.Single(series.Competitions);
            await workspace.SaveDeskRowAsync(null, new("TEST", "Synthetic", 2000, raceType == RaceType.Fis ? "123456" : null, "FIN", "Test Club", Gender.Female),
                competition.Id, true, null, series.Revision);
            series = await workspace.ReadAsync();
            await workspace.SaveCompetitionAsync(null, competition.Values with { Name = "Second race", ShortLabel = "SL2",
                RaceType = RaceType.Club, FisCode = null }, series.Revision);
            // A whole-series PDF selected for Live is shared before the draw too.
            var rules = await workspace.AddCustomPdfForFileAsync(file, Guid.NewGuid(), "Synthetic race rules", CustomPdfScope.Series, null,
                "rules.pdf", [.. "%PDF-1.4\n% synthetic rules\n%%EOF\n"u8.ToArray()], DateTimeOffset.UtcNow);
            await workspace.SetPdfLiveForFileAsync(file, rules.ReportId, true);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" }, recentSeriesStore: new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Navigation.ShowCompetitionsCommand.Execute(null);
            vm.Competitions.SelectedCompetition = vm.Series.Competitions.Single(c => c.Id == competition.Id);
            vm.Live.LiveLocalEndpoint = $"http://localhost:{ProcessFixture.Port()}";
            await vm.Live.OpenCompetitionLiveTimingCommand.ExecuteAsync(null);
            Assert.Equal("", vm.Live.LiveTimingError);
            var local = vm.Live.LiveChannels[0];
            await local.StartCommand.ExecuteAsync(null);
            await LiveUiUntil(() => local.Status == "Running");
            Assert.Null(workspace.Timing?.Snapshot);
            Assert.False(workspace.Timing?.IsActive);
            Assert.Empty((await workspace.ReadStartListsAsync(competition.Id)).Revisions);

            if (raceType == RaceType.Fis)
            {
                // A second desktop cannot route this panel's next snapshot to another codex.
                var localData = Path.Combine(root, "other");
                var prefs = new UiPreferencesStore(localData);
                prefs.SaveAiControl(true, true, true);
                await using var other = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
                using var second = new DesktopViewModels(other, new AuditFileDialogs { OpenPath = file },
                    uiPreferencesStore: prefs, recentSeriesStore: new(localData), backupPreferencesStore: new(localData), fisStore: new(localData));
                second.AuditTrail.LoadUiPreferences();
                await second.Series.OpenSeriesCommand.ExecuteAsync(null);
                var read = await ControlCall(localData, "competitions.show", new { competition = competition.Id });
                Assert.Null(read.Error);
                var request = new { request_id = Guid.NewGuid(), basis = read.Basis, competition = competition.Id, codex = "0099" };
                var refused = await ControlCall(localData, "competitions.save", request, request.request_id);
                Assert.Equal(AiControl.ControlErrors.Blocked, refused.Error?.Code);
                Assert.Contains("Live", refused.Error!.Message);
                Assert.Equal("1234", (await other.ReadRaceIndexAsync()).Competitions.Single(x => x.Id == competition.Id).Values.FisCode);
                Assert.True(await second.Window.PrepareWindowCloseAsync());
            }

            var url = local.PublicUrl;
            var id = new Uri(url).Segments[^1];
            using var http = new HttpClient();
            var path = vm.Live.LiveLocalEndpoint + $"/api/sessions/{id}/state";
            using var v1 = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, v1.StatusCode);
            var preDraw = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options);
            Assert.Equal(LiveSessionStatusV2.PreDraw, preDraw!.Status);
            Assert.Equal(raceType == RaceType.Fis, preDraw.PreDraw!.Competition.IsFis);
            Assert.Equal("L", preDraw.PreDraw.Competition.Gender);
            Assert.False(preDraw.PreDraw.EntriesPublished);
            Assert.Empty(preDraw.PreDraw.Entries);
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                while (true)
                {
                    var listed = await http.GetFromJsonAsync<LiveDocumentList>(vm.Live.LiveLocalEndpoint + $"/api/sessions/{id}/documents", LiveJson.Options, wait.Token);
                    if (listed!.Documents.Length == 1) { Assert.Equal("Synthetic race rules", listed.Documents[0].Title); break; }
                    await Task.Delay(100, wait.Token); Dispatcher.UIThread.RunJobs();
                }
            }
            Assert.True(vm.Live.CanManageSelectedCompetitionAnnouncements);
            vm.Competitions.SelectedCompetition = vm.Series.Competitions.Single(c => c.Id != competition.Id);
            Assert.False(vm.Live.CanManageSelectedCompetitionAnnouncements);
            // The panel still publishes this competition, so its Announcements… acts on it whatever the desktop selection is.
            vm.Live.HandlePanelAnnouncementRequests(1);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            vm.Competitions.SelectedCompetition = vm.Series.Competitions.Single(c => c.Id == competition.Id);
            Assert.True(vm.Live.CanManageSelectedCompetitionAnnouncements);

            vm.Competitions.CompetitionName = "Updated synthetic SL";
            vm.Competitions.CompetitionCourseName = "Updated course";
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            competition = vm.Series.Competitions.Single(c => c.Id == competition.Id);
            await local.RefreshCommand.ExecuteAsync(null);
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (true)
                {
                    var refreshed = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options, wait.Token);
                    if (refreshed!.Revision > preDraw.Revision)
                    {
                        Assert.Equal(preDraw.Generation, refreshed.Generation);
                        Assert.Equal(preDraw.Revision + 1, refreshed.Revision);
                        Assert.Equal("Updated synthetic SL", refreshed.PreDraw!.Competition.Name);
                        Assert.Equal("Updated course", refreshed.PreDraw.Competition.Slope);
                        break;
                    }
                    await Task.Delay(50, wait.Token);
                }
            }
            var active = await vm.Live.ChangeLiveAnnouncementsAsync(competition.Id,
                new(AnnouncementAction.Post, "Race desk", DateTimeOffset.UtcNow, "Synthetic jury notice"));
            Assert.Single(active);
            Assert.Single((await new SqliteAuditTrailReader().ReadAsync(workspace.FilePath!, new(Source: "ChangeLog", Operator: "Race desk"))).Records);
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (true)
                {
                    var updated = await http.GetFromJsonAsync<LiveSyncStateV2>(path + "?api=2", LiveJson.Options, wait.Token);
                    if (updated?.PreDraw?.Announcements is { Length: 1 } posts)
                    {
                        Assert.Equal("Synthetic jury notice", posts[0].Text);
                        break;
                    }
                    await Task.Delay(100, wait.Token);
                }
            }

            if (raceType == RaceType.Fis) { return; }

            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            await LiveApiUntil(http, vm.Live.LiveLocalEndpoint, id, s => s.CurrentRun == 1 && s.Runs[0].StartOrder.Length == 1);
            Assert.Equal(url, local.PublicUrl);
            Assert.False(workspace.Timing!.IsActive);
            Assert.Empty((await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value)).Packets);

            var removedRace = vm.Series.Competitions.Single(c => c.Id != competition.Id);
            vm.Competitions.SelectedCompetition = removedRace;
            await workspace.RemoveCompetitionAsync(removedRace.Id, (await workspace.ReadAsync()).Revision);
            await vm.Live.OpenCompetitionLiveTimingCommand.ExecuteAsync(null);
            Assert.Equal("The selected live competition no longer exists.", vm.Live.LiveTimingError);
            await local.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("", vm.Live.LiveTimingError);
            Assert.Equal(url, local.PublicUrl);
            Assert.Equal(competition.Values.Name, vm.Live.PublishedLiveSnapshot!.Competition.Name);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task LiveTimingUiPublishesLocalAndCloudAndCaptureSurvivesWorkerCrash()
    {
        var root=Path.Combine(Path.GetTempPath(),"openskitime-live-ui-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        Guid competitionId=Guid.Empty; string? cloudEndpoint=null;
        try
        {
            await using var cloudServer=new ServerProcess(); await cloudServer.Start(); cloudEndpoint=cloudServer.Endpoint;
            var file=Path.Combine(root,"Synthetic.ost"); var cache=new FisLocalStore(root); await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace=new SeriesWorkspace(new SqliteSeriesFileStore(),new AlgeDecoderFactory());
            var date=new DateOnly(2026,9,27);
            var series=await workspace.CreateAsync(file,new("Synthetic live race","Test slope","Test club",date,date,"FIN","2026/27"));
            // Drawn without intermediates; the intermediate is added while live timing runs.
            series=await workspace.SaveCompetitionAsync(null,new("Synthetic SL","SL",date,Discipline.Slalom,RaceType.Fis,2,0,"9754"),series.Revision);
            var competition=series.Competitions[0]; competitionId=competition.Id; var revision=series.Revision;
            for(var i=0;i<12;i++)
            { revision=(await workspace.SaveDeskRowAsync(null,new($"TEST{i:00}","Synthetic",2000,$"{123456+i}","FIN","Test Club",Gender.Female),competition.Id,true,null,revision)).Revision; }
            await SaveCachedFisPointsAsync(workspace, cache);
            using var vm=new DesktopViewModels(workspace,new FileDialogsStub { OpenPath=file,NewPath=file,BackupPath=file+".backup" },fisStore:cache,recentSeriesStore:new RecentSeriesStore(root));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition,1)); await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition,1)); Assert.False(vm.Window.IsError,vm.Window.StatusMessage);
            var window=new MainWindow { DataContext=vm,Width=1280,Height=850 }; window.Show();
            try
            {
                vm.Live.LiveTimeZone="Europe/Helsinki"; vm.Live.LiveLocalEndpoint=$"http://localhost:{ProcessFixture.Port()}"; vm.Live.LiveCloudEndpoint=cloudServer.Endpoint;
                // Settings saves the operator-issued key per server; the control panel reads it only when Cloud starts.
                vm.Settings.LivePublisherKeyInput="too-short"; vm.Settings.SaveLivePublisherKeyCommand.Execute(null); Assert.True(vm.Window.IsError);
                vm.Settings.LivePublisherKeyInput=cloudServer.PublisherKey; vm.Settings.SaveLivePublisherKeyCommand.Execute(null);
                Assert.False(vm.Window.IsError,vm.Window.StatusMessage); Assert.Equal("",vm.Settings.LivePublisherKeyInput);
                Assert.Equal("Publisher key saved for this server and Windows user.",vm.Settings.LivePublisherKeyStatus);
                var local=vm.Live.LiveChannels[0]; var cloud=vm.Live.LiveChannels[1];
                await local.StartCommand.ExecuteAsync(null); await cloud.StartCommand.ExecuteAsync(null);
                await LiveUiUntil(()=>local.Status=="Running"&&cloud.Status=="Running");
                Assert.Equal("",vm.Live.LiveTimingError); Assert.NotEmpty(cloud.Expiration);
                using var http=new HttpClient();
                var localId=new Uri(local.PublicUrl).Segments[^1]; var cloudId=new Uri(cloud.PublicUrl).Segments[^1];
                UseSimulatorTiming(vm, 2);
                await vm.Timing.StartTimingAsync();
                // Starting timing with the configured intermediate saved it to the race; reopening the run keeps it.
                Assert.Equal(1,(await workspace.ReadAsync()).Competitions.Single().Values.IntermediateCount);
                vm.Navigation.ShowCompetitionsCommand.Execute(null);
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition,1)); Assert.False(vm.Window.IsError,vm.Window.StatusMessage);
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start"); await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish"); await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("intermediate:1");
                var bib=vm.Timing.TimingRows[0].Bib; vm.Timing.SimulationTime="12:00:00.1234567";
                await vm.Timing.SimulatePulseCommand.ExecuteAsync("start"); await WaitTimingAsync(vm,()=>vm.Timing.OnCourseRows.Count==1);
                await LiveUiUntil(()=>local.Detail.Contains("Last OK",StringComparison.Ordinal));
                await LiveApiUntil(http,vm.Live.LiveCloudEndpoint,cloudId,s=>s.Runs[0].Results.First(r=>r.Bib==bib).Status==LiveStatus.OnCourse);
                using(var worker=System.Diagnostics.Process.GetProcessById(cloud.WorkerProcessId!.Value)) { worker.Kill(true); await worker.WaitForExitAsync(); }
                await LiveUiUntil(()=>cloud.Status=="Error");
                Assert.True(vm.Timing.IsTimingConnected); Assert.True(workspace.Timing!.IsActive);
                vm.Timing.SimulationTime="12:00:21.9999999"; await vm.Timing.SimulatePulseCommand.ExecuteAsync("intermediate:1");
                await WaitTimingAsync(vm,()=>vm.Timing.TimingRows.First(r=>r.Bib==bib).HasSplits);
                // The live state follows the changed intermediate count instead of rejecting the split.
                await LiveApiUntil(http,vm.Live.LiveLocalEndpoint,localId,s=>s.Competition.IntermediateCount==1&&s.Runs[0].Results.First(r=>r.Bib==bib).Splits.Length==1);
                Assert.Equal("",vm.Live.LiveTimingError);
                vm.Timing.SimulationTime="12:01:00.9999999"; await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
                await WaitTimingAsync(vm,()=>vm.Timing.TimingRows.First(r=>r.Bib==bib).Status=="Finished");
                Assert.Equal("1:00.87",vm.Timing.TimingRows.First(r=>r.Bib==bib).Time);
                await LiveApiUntil(http,vm.Live.LiveLocalEndpoint,localId,s=>s.Runs[0].Results.First(r=>r.Bib==bib).Status==LiveStatus.Finished);
                await cloud.StartCommand.ExecuteAsync(null); await LiveUiUntil(()=>cloud.Status=="Running");
                Assert.Equal(cloudId,new Uri(cloud.PublicUrl).Segments[^1]);
                await LiveApiUntil(http,vm.Live.LiveCloudEndpoint,cloudId,s=>s.Runs[0].Results.First(r=>r.Bib==bib).Hundredths==6087);
                var raw=await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value);
                Assert.Equal(3,raw.Packets.Count); Assert.Contains(raw.Packets,p=>Encoding.ASCII.GetString(p.Bytes).Contains("1234567",StringComparison.Ordinal));
                var panelId=vm.Live.LiveControlPanelProcessId!.Value;
                await vm.Live.OpenLiveTimingCommand.ExecuteAsync(null);
                Assert.Equal(panelId,vm.Live.LiveControlPanelProcessId);
                using var localWorker=System.Diagnostics.Process.GetProcessById(local.WorkerProcessId!.Value);
                using var cloudWorker=System.Diagnostics.Process.GetProcessById(cloud.WorkerProcessId!.Value);
                var localHealth=await http.GetFromJsonAsync<System.Text.Json.JsonElement>(vm.Live.LiveLocalEndpoint+"/health");
                using var localServer=System.Diagnostics.Process.GetProcessById(localHealth.GetProperty("processId").GetInt32());
                using(var panel=System.Diagnostics.Process.GetProcessById(panelId))
                {
                    Assert.Equal("OpenSkiTime.LiveTiming.ControlPanel",panel.ProcessName);
                    Assert.NotEqual(IntPtr.Zero,panel.MainWindowHandle);
                    Assert.Contains("Live timing control panel",panel.MainWindowTitle);
                    panel.Kill(); await panel.WaitForExitAsync();
                }
                await LiveUiUntil(()=>local.Status=="Stopped"&&cloud.Status=="Stopped");
                await localWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await cloudWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await localServer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(vm.Timing.IsTimingConnected); Assert.True(workspace.Timing.IsActive);
                vm.Timing.SimulationTime="12:02:00.1234567"; await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
                await WaitTimingAsync(vm,()=>vm.Timing.OnCourseRows.Count==1);
                Assert.Equal(4,(await workspace.ReadTimingAsync(workspace.Timing.ListId!.Value)).Packets.Count);
                await local.StartCommand.ExecuteAsync(null); await cloud.StartCommand.ExecuteAsync(null);
                await LiveUiUntil(()=>local.Status=="Running"&&cloud.Status=="Running");
                Assert.NotEqual(panelId,vm.Live.LiveControlPanelProcessId);
                Assert.Equal(cloudId,new Uri(cloud.PublicUrl).Segments[^1]);
                await LiveApiUntil(http,vm.Live.LiveCloudEndpoint,cloudId,s=>s.Runs[0].Results.Any(r=>r.Status==LiveStatus.OnCourse));
                await cloud.StopCommand.ExecuteAsync(null); await LiveUiUntil(()=>cloud.Status=="Stopped");
                await cloud.RefreshCommand.ExecuteAsync(null); await LiveUiUntil(()=>cloud.Status=="Running");
                await local.DeleteCommand.ExecuteAsync(null); await cloud.DeleteAllDataCommand.ExecuteAsync(null);
                await LiveUiUntil(()=>local.PublicUrl==""&&cloud.PublicUrl=="");
                using var missing=await http.GetAsync(vm.Live.LiveCloudEndpoint+$"/api/sessions/{cloudId}/state"); Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
                using(var panel=System.Diagnostics.Process.GetProcessById(vm.Live.LiveControlPanelProcessId!.Value))
                {
                    // Closing the panel window only hides it: the same panel stays connected and Live timing shows it again.
                    var shownPanel=panel.Id;
                    Assert.True(panel.CloseMainWindow());
                    await Task.Delay(1500);
                    Assert.False(panel.HasExited);
                    Assert.Equal(shownPanel,vm.Live.LiveControlPanelProcessId);
                    await vm.Live.OpenLiveTimingCommand.ExecuteAsync(null);
                    Assert.Equal(shownPanel,vm.Live.LiveControlPanelProcessId); Assert.Equal("",vm.Live.LiveTimingError);
                    // Ending the panel process (as from Task Manager) stops its publishers.
                    panel.Kill(entireProcessTree:true);
                    await panel.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                await LiveUiUntil(()=>local.Status=="Stopped"&&cloud.Status=="Stopped");
                Assert.True(vm.Timing.IsTimingConnected); await vm.Timing.StopTimingAsync();
            }
            finally { if(workspace.Timing?.IsActive==true) { await vm.Timing.StopTimingAsync(); } window.Close(); }
        }
        finally
        {
            if(OperatingSystem.IsWindows()&&cloudEndpoint is not null&&competitionId!=Guid.Empty)
            { new WindowsCredentialStore("OpenSkiTime.LiveTiming:"+competitionId.ToString("N")+":"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cloudEndpoint)))[..16]).Remove(); }
            if(OperatingSystem.IsWindows()&&cloudEndpoint is not null)
            { new WindowsCredentialStore(OpenSkiTime.LiveTiming.Client.PublisherKeyCredential.Target(cloudEndpoint)).Remove(); }
            Directory.Delete(root,true);
        }
    }
    private static async Task LiveUiUntil(Func<bool> condition)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while(!condition()) { await Task.Delay(50,timeout.Token); Dispatcher.UIThread.RunJobs(); }
    }
    private static async Task LiveApiUntil(HttpClient http,string endpoint,string sessionId,Func<LiveSnapshot,bool> condition)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while(true)
        {
            using var response = await http.GetAsync(endpoint + $"/api/sessions/{sessionId}/state", timeout.Token);
            var snapshot = response.StatusCode == HttpStatusCode.NotFound ? null
                : await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<LiveSnapshot>(LiveJson.Options, timeout.Token);
            if(snapshot is not null&&condition(snapshot)) { return; }
            await Task.Delay(100,timeout.Token); Dispatcher.UIThread.RunJobs();
        }
    }
}
