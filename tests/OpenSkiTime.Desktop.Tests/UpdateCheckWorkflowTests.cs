using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Application.Updates;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

// Update checking (docs/updates.md): HTTP rules of the client, state of the view model, and the chip and About controls.
// Every test uses a fake HTTP handler or a loopback listener; none reaches the real update server.
public sealed class UpdateCheckWorkflowTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-update-ui", Guid.NewGuid().ToString("N"));

    public UpdateCheckWorkflowTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string ManifestJson(string version = "99.0.0")
        => $$"""{ "version": "{{version}}", "windowsInstaller": { "size": 1234, "sha256": "{{Hash}}" }, "unknown": true }""";

    private static readonly UpdateEndpoint s_rehearsal = new(new Uri("http://127.0.0.1:5999/updates/v1/latest.json"), Rehearsal: true);

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<int> Threads { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) { Requests.Add(request); Threads.Add(Environment.CurrentManagedThreadId); }
            return respond(request, cancellationToken);
        }
        public int Count { get { lock (Requests) { return Requests.Count; } } }
        public static FakeHandler Json(string json) => new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));
        public static FakeHandler Offline() => new((_, _) => throw new HttpRequestException("offline"));
        public static FakeHandler Never() => new(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return new HttpResponseMessage(); });
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Dialogs : IFileDialogs
    {
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(null);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChooseSkiAlpProFileAsync() => Task.FromResult<string?>(null);
    }

    private DesktopViewModels Create(FakeHandler? handler, UpdateEndpoint? endpoint = null, bool installedCopy = true, TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        var client = handler is null ? null
            : new UpdateClient(new HttpClient(handler), endpoint ?? UpdateEndpoint.Default, ProductInfo.Version, timeout);
        return new DesktopViewModels(new SeriesWorkspace(new SqliteSeriesFileStore(), new Devices.AlgeDecoderFactory()), new Dialogs(),
            recentSeriesStore: new(_root), uiPreferencesStore: new(_root), reportDefaultsStore: new(_root),
            timingDeviceCache: new(_root), fisStore: new FisLocalStore(_root), timeProvider: clock,
            updateClient: client, installedCopy: installedCopy, backupPreferencesStore: new(_root));
    }

    // ---- client ----

    [Fact]
    public async Task RequestIsOneGetOfTheManifestWithProductUserAgentAndNoQueryCookiesOrBody()
    {
        var handler = FakeHandler.Json(ManifestJson());
        var client = new UpdateClient(new HttpClient(handler), UpdateEndpoint.Default, "1.2.3-preview.4");
        var manifest = await client.CheckAsync(CancellationToken.None);
        Assert.Equal("99.0.0", manifest.Version.Text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://openskiti.me/updates/v1/latest.json", request.RequestUri!.AbsoluteUri);
        Assert.Equal("", request.RequestUri.Query);
        Assert.Equal("OpenSkiTime/1.2.3-preview.4", request.Headers.UserAgent.ToString());
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.False(request.Headers.Contains("Authorization"));
        Assert.Null(request.Content);
        Assert.DoesNotContain("api.github.com", request.RequestUri.Host, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "https://openskiti.me/updates/v1/latest.json", false)]
    [InlineData("", "https://openskiti.me/updates/v1/latest.json", false)]
    [InlineData("  ", "https://openskiti.me/updates/v1/latest.json", false)]
    [InlineData("https://example.org/m.json", "https://example.org/m.json", true)]
    [InlineData("http://127.0.0.1:5999/m.json", "http://127.0.0.1:5999/m.json", true)]
    [InlineData("http://127.0.0.1/m.json", "http://127.0.0.1/m.json", true)]
    public void EnvironmentValueSelectsTheManifestAddress(string? value, string expected, bool rehearsal)
    {
        var endpoint = UpdateEndpoint.FromEnvironmentValue(value);
        Assert.NotNull(endpoint);
        Assert.Equal(expected, endpoint.ManifestUri.AbsoluteUri);
        Assert.Equal(rehearsal, endpoint.Rehearsal);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData(" off ")]
    [InlineData("http://example.org/m.json")]
    [InlineData("http://localhost:5999/m.json")]
    [InlineData("http://192.168.1.5/m.json")]
    [InlineData("http://127.0.0.2/m.json")]
    [InlineData("https://example.org/m.json?x=1")]
    [InlineData("https://example.org/m.json#top")]
    [InlineData("https://user:pw@example.org/m.json")]
    [InlineData("ftp://example.org/m.json")]
    [InlineData("file:///C:/m.json")]
    [InlineData("example.org/m.json")]
    [InlineData("nonsense")]
    public void OffAndUnsafeAddressesDisableChecking(string value)
        => Assert.Null(UpdateEndpoint.FromEnvironmentValue(value));

    [Fact]
    public void ClientRefusesAnAddressThatIsNotHttpsOrLoopback()
    {
        var http = new HttpClient(FakeHandler.Json(ManifestJson()));
        Assert.Throws<ArgumentException>(() => new UpdateClient(http, new(new Uri("http://example.org/m.json"), true), "1.0.0"));
        Assert.Throws<ArgumentException>(() => new UpdateClient(http, new(new Uri("https://openskiti.me/m.json?v=1"), false), "1.0.0"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task RedirectsAndErrorStatusesFailTheCheckWithoutFollowing(HttpStatusCode status)
    {
        var handler = new FakeHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(ManifestJson()) };
            response.Headers.Location = new Uri("https://elsewhere.example/latest.json");
            return Task.FromResult(response);
        });
        var client = new UpdateClient(new HttpClient(handler), UpdateEndpoint.Default, "1.0.0");
        await Assert.ThrowsAsync<UpdateCheckException>(() => client.CheckAsync(CancellationToken.None));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task OversizedResponseIsRejectedWithAndWithoutContentLength()
    {
        var big = ManifestJson() + new string(' ', UpdateManifest.MaxBytes);
        var withLength = FakeHandler.Json(big);
        await Assert.ThrowsAsync<UpdateCheckException>(() => new UpdateClient(new HttpClient(withLength), UpdateEndpoint.Default, "1.0.0").CheckAsync(CancellationToken.None));

        var counting = new CountingStream(big.Length);
        var unknownLength = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(counting) }));
        await Assert.ThrowsAsync<UpdateCheckException>(() => new UpdateClient(new HttpClient(unknownLength), UpdateEndpoint.Default, "1.0.0").CheckAsync(CancellationToken.None));
        Assert.True(counting.Delivered <= UpdateManifest.MaxBytes + 1, "The client must stop reading after the limit.");
    }

    [Fact]
    public async Task ProductionHandlerClosesTheConnectionOnAnOversizedResponseWithoutDrainingIt()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverSawClose = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                var stream = socket.GetStream();
                var request = new byte[4096];
                _ = await stream.ReadAsync(request);
                var head = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n");
                await stream.WriteAsync(head);
                var chunk = System.Text.Encoding.ASCII.GetBytes("10000\r\n").Concat(new byte[0x10000]).Concat("\r\n"u8.ToArray()).ToArray();
                // Keep sending 64 KB chunks; a draining client would keep reading, a closing client resets or ends the connection.
                var sent = 0;
                try
                {
                    while (sent < 64 * 1024 * 1024) { await stream.WriteAsync(chunk); sent += 0x10000; }
                }
                catch (IOException) { }
                return sent;
            });
            using var http = UpdateClient.CreateHttpClient();
            var endpoint = new UpdateEndpoint(new Uri($"http://127.0.0.1:{port}/updates/v1/latest.json"), Rehearsal: true);
            await Assert.ThrowsAsync<UpdateCheckException>(() => new UpdateClient(http, endpoint, "1.0.0").CheckAsync(CancellationToken.None));
            var sent = await serverSawClose.WaitAsync(TimeSpan.FromSeconds(20));
            // Socket buffers absorb a few MB at most; the unlimited stream above proves the client did not keep draining.
            Assert.True(sent < 64 * 1024 * 1024, "The connection must be closed instead of drained.");
        }
        finally { listener.Stop(); }
    }

    private sealed class CountingStream(int length) : Stream
    {
        public long Delivered { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Delivered; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Fill(buffer.Span));
        private int Fill(Span<byte> target)
        {
            var count = (int)Math.Min(target.Length, length - Delivered);
            target[..count].Fill((byte)' ');
            Delivered += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("{ \"version\": \"0.6.0\" }")]
    [InlineData("<html>maintenance</html>")]
    [InlineData("{ \"version\": \"\\ud800\", \"windowsInstaller\": { \"size\": 5, \"sha256\": \"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\" } }")]
    public async Task InvalidManifestFailsTheCheck(string body)
    {
        var client = new UpdateClient(new HttpClient(FakeHandler.Json(body)), UpdateEndpoint.Default, "1.0.0");
        await Assert.ThrowsAsync<UpdateCheckException>(() => client.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SlowServerTimesOutAsAFailureButCallerCancellationStaysCancellation()
    {
        var client = new UpdateClient(new HttpClient(FakeHandler.Never()), UpdateEndpoint.Default, "1.0.0", TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<UpdateCheckException>(() => client.CheckAsync(CancellationToken.None));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var longClient = new UpdateClient(new HttpClient(FakeHandler.Never()), UpdateEndpoint.Default, "1.0.0", TimeSpan.FromSeconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => longClient.CheckAsync(cancel.Token));
        Assert.Equal(TimeSpan.FromSeconds(10), UpdateClient.DefaultTimeout);
    }

    [Fact]
    public async Task DefaultHttpClientNeitherFollowsRedirectsNorKeepsCookiesAgainstALoopbackServer()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var seen = new List<(string Path, string? Cookie, string? Agent)>();
        // HttpListener.Stop does not always complete a GetContextAsync that begins at the same moment (seen on Linux), so
        // the server loop ends before the listener is stopped.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serve = Task.Run(async () =>
        {
            while (true)
            {
                var next = listener.GetContextAsync();
                if (await Task.WhenAny(next, finished.Task) != next)
                {
                    // Stopping the listener may fail this last wait; nobody else looks at the error.
                    _ = next.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return;
                }
                var context = await next;
                var request = context.Request;
                lock (seen) { seen.Add((request.Url!.PathAndQuery, request.Headers["Cookie"], request.UserAgent)); }
                if (request.Url.AbsolutePath == "/redirect")
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = $"http://127.0.0.1:{port}/target.json";
                }
                else
                {
                    context.Response.AppendHeader("Set-Cookie", "session=1; Path=/");
                    var bytes = System.Text.Encoding.UTF8.GetBytes(ManifestJson());
                    await context.Response.OutputStream.WriteAsync(bytes);
                }
                context.Response.Close();
            }
        });
        try
        {
            using var http = UpdateClient.CreateHttpClient();
            var redirecting = new UpdateClient(http, new(new Uri($"http://127.0.0.1:{port}/redirect"), true), "1.2.3");
            await Assert.ThrowsAsync<UpdateCheckException>(() => redirecting.CheckAsync(CancellationToken.None));
            var direct = new UpdateClient(http, new(new Uri($"http://127.0.0.1:{port}/latest.json"), true), "1.2.3");
            Assert.Equal("99.0.0", (await direct.CheckAsync(CancellationToken.None)).Version.Text);
            await direct.CheckAsync(CancellationToken.None);
            (string Path, string? Cookie, string? Agent)[] requests;
            lock (seen) { requests = [.. seen]; }
            Assert.DoesNotContain(requests, x => x.Path == "/target.json");
            Assert.Equal(["/redirect", "/latest.json", "/latest.json"], requests.Select(x => x.Path));
            Assert.All(requests, x => { Assert.Null(x.Cookie); Assert.Equal("OpenSkiTime/1.2.3", x.Agent); });
        }
        finally { finished.SetResult(); await serve; listener.Stop(); }
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }

    [Fact]
    public void OnlyACopyWithTheUninstallerIsAnInstalledCopy()
    {
        Assert.False(UpdateClient.IsInstalledCopy(_root));
        File.WriteAllText(Path.Combine(_root, "unins000.exe"), "x");
        Assert.True(UpdateClient.IsInstalledCopy(_root));
    }

    // ---- view model ----

    [AvaloniaFact]
    public async Task ProductionNeverRequestsAnythingWhenChecksAreOff()
    {
        using var vm = Create(handler: null);
        Assert.False(vm.Settings.IsUpdateCheckingEnabled);
        await vm.Settings.ScheduleStartupUpdateCheck(TimeSpan.Zero);
        vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
        vm.Navigation.ShowSettingsCommand.Execute(null);
        await vm.Settings.CheckForUpdatesAsync();
        await vm.Settings.UpdateCheckTask;
        Assert.Equal(UpdateCheckState.NotChecked, vm.Settings.UpdateState);
        Assert.False(vm.Settings.IsUpdateChipVisible);
        Assert.False(vm.Settings.CheckForUpdatesCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task StartupCheckIsDelayedAboutThirtySecondsAndOffersANewerStableVersion()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), SettingsViewModel.UpdateStartupDelay);
        var handler = FakeHandler.Json(ManifestJson("99.0.0"));
        using var vm = Create(handler);
        var pending = vm.Settings.ScheduleStartupUpdateCheck(TimeSpan.FromMilliseconds(300));
        Assert.False(pending.IsCompleted);
        await Task.Delay(50);
        Assert.Equal(0, handler.Count);
        Assert.False(vm.Settings.IsUpdateChipVisible);
        await pending;
        Assert.Equal(1, handler.Count);
        Assert.Equal(UpdateCheckState.Available, vm.Settings.UpdateState);
        Assert.True(vm.Settings.IsUpdateChipVisible);
        Assert.Equal("Update available", vm.Settings.UpdateChipText);
        Assert.Equal("OpenSkiTime 99.0.0 is available", vm.Settings.UpdateStatusText);
        Assert.Equal("https://github.com/tnakeli/OpenSkiTime/releases/tag/v99.0.0", vm.Settings.UpdateReleaseNotesUri!.AbsoluteUri);
        Assert.Equal("https://openskiti.me/download/", vm.Settings.UpdateDownloadPageUri.AbsoluteUri);
        // Scheduling twice never adds a second startup check.
        await vm.Settings.ScheduleStartupUpdateCheck(TimeSpan.Zero);
        Assert.Equal(1, handler.Count);
    }

    [AvaloniaTheory]
    [InlineData("0.0.1")]
    [InlineData("0.5.2")]
    [InlineData("99.0.0-preview.1")]
    public async Task EqualOlderAndProductionPreReleaseVersionsAreNotOffered(string manifestVersion)
    {
        var current = ReleaseVersion.Parse(ProductInfo.Version);
        var version = manifestVersion == "0.5.2" ? current.Text : manifestVersion;
        using var vm = Create(FakeHandler.Json(ManifestJson(version)));
        await vm.Settings.CheckForUpdatesAsync();
        Assert.Equal(UpdateCheckState.UpToDate, vm.Settings.UpdateState);
        Assert.False(vm.Settings.IsUpdateChipVisible);
        Assert.False(vm.Settings.IsUpdateAvailable);
        Assert.StartsWith("Up to date", vm.Settings.UpdateStatusText, StringComparison.Ordinal);
        Assert.Null(vm.Settings.UpdateReleaseNotesUri);
    }

    [AvaloniaFact]
    public async Task ExplicitRehearsalOverrideOffersAPreRelease()
    {
        using var vm = Create(FakeHandler.Json(ManifestJson("99.0.0-preview.2")), s_rehearsal);
        await vm.Settings.CheckForUpdatesAsync();
        Assert.Equal(UpdateCheckState.Available, vm.Settings.UpdateState);
        Assert.Equal("OpenSkiTime 99.0.0-preview.2 is available", vm.Settings.UpdateStatusText);
    }

    [AvaloniaFact]
    public async Task OpeningAboutChecksAndOtherTabsDoNot()
    {
        var handler = FakeHandler.Json(ManifestJson());
        using var vm = Create(handler);
        vm.Settings.SelectedSettingsTab = 0;
        vm.Navigation.ShowSettingsCommand.Execute(null);
        await vm.Settings.UpdateCheckTask;
        Assert.Equal(0, handler.Count);
        vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
        await vm.Settings.UpdateCheckTask;
        Assert.Equal(1, handler.Count);
        Assert.True(vm.Settings.IsAboutOpen);
        // Leaving and opening About again checks again; Settings itself opened on About does too.
        vm.Settings.SelectedSettingsTab = 1;
        vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
        await vm.Settings.UpdateCheckTask;
        Assert.Equal(2, handler.Count);
    }

    [AvaloniaFact]
    public async Task CheckNowChecksAgainAndTheChipOpensAbout()
    {
        var handler = FakeHandler.Json(ManifestJson());
        using var vm = Create(handler);
        Assert.True(vm.Settings.CheckForUpdatesCommand.CanExecute(null));
        await vm.Settings.CheckForUpdatesCommand.ExecuteAsync(null);
        await vm.Settings.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal(2, handler.Count);
        vm.Settings.ShowAboutCommand.Execute(null);
        Assert.True(vm.Navigation.IsSettingsSection);
        Assert.Equal(SettingsViewModel.AboutSettingsTab, vm.Settings.SelectedSettingsTab);
        await vm.Settings.UpdateCheckTask;
        Assert.Equal(3, handler.Count);
    }

    [AvaloniaFact]
    public async Task OfflineFailureShowsOnlyInAboutWithTheLastSuccessfulCheckTime()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 30, 10, 42, 0, TimeSpan.Zero));
        var online = true;
        var handler = new FakeHandler((_, _) => online
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ManifestJson("0.0.1")) })
            : throw new HttpRequestException("offline"));
        using var vm = Create(handler, clock: clock);
        var statusBefore = vm.Window.StatusMessage;
        await vm.Settings.CheckForUpdatesAsync();
        Assert.Equal("Up to date · checked 10:42", vm.Settings.UpdateStatusText);
        online = false;
        clock.Now = clock.Now.AddHours(1);
        await vm.Settings.CheckForUpdatesAsync();
        Assert.Equal(UpdateCheckState.Failed, vm.Settings.UpdateState);
        Assert.Equal("Could not check for updates · last checked 10:42", vm.Settings.UpdateStatusText);
        Assert.False(vm.Settings.IsUpdateChipVisible);
        Assert.False(vm.Settings.IsUpdateAvailable);
        Assert.Equal(statusBefore, vm.Window.StatusMessage);
        Assert.False(vm.Window.IsError);
    }

    [AvaloniaFact]
    public async Task FailureBeforeAnySuccessHasNoTimeAndInvalidManifestIsAFailureToo()
    {
        using var offline = Create(FakeHandler.Offline());
        await offline.Settings.CheckForUpdatesAsync();
        Assert.Equal("Could not check for updates", offline.Settings.UpdateStatusText);
        Assert.False(offline.Settings.IsUpdateChipVisible);
        Assert.False(offline.Window.IsError);

        using var invalid = Create(FakeHandler.Json("{ \"version\": \"99.0.0\" }"));
        await invalid.Settings.CheckForUpdatesAsync();
        Assert.Equal(UpdateCheckState.Failed, invalid.Settings.UpdateState);
        Assert.False(invalid.Window.IsError);
    }

    [AvaloniaFact]
    public async Task AFailedCheckHidesTheChipOfAnEarlierOffer()
    {
        var offer = true;
        var handler = new FakeHandler((_, _) => offer
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ManifestJson()) })
            : throw new HttpRequestException("offline"));
        using var vm = Create(handler);
        await vm.Settings.CheckForUpdatesAsync();
        Assert.True(vm.Settings.IsUpdateChipVisible);
        offer = false;
        await vm.Settings.CheckForUpdatesAsync();
        Assert.False(vm.Settings.IsUpdateChipVisible);
        Assert.False(vm.Settings.IsUpdateAvailable);
    }

    [AvaloniaFact]
    public async Task CheckRunsOffTheUiThreadAndNeverBlocksTheCaller()
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var handler = FakeHandler.Never();
        using var vm = Create(handler);
        var running = vm.Settings.CheckForUpdatesAsync();
        Assert.False(running.IsCompleted);
        Assert.Equal(UpdateCheckState.Checking, vm.Settings.UpdateState);
        Assert.Equal("Checking for updates…", vm.Settings.UpdateStatusText);
        Assert.False(vm.Settings.CheckForUpdatesCommand.CanExecute(null));
        // The operator keeps working while the request hangs.
        vm.Settings.SelectedSettingsTab = 1;
        vm.Navigation.ShowSettingsCommand.Execute(null);
        for (var i = 0; i < 100 && handler.Count == 0; i++) { await Task.Delay(20); }
        Assert.Equal(1, handler.Count);
        Assert.NotEqual(uiThread, handler.Threads[0]);
        vm.Dispose();
        await running;
    }

    [AvaloniaFact]
    public async Task DisposalCancelsARunningCheckWithoutAFailureAndStopsAScheduledStartupCheck()
    {
        var cancelled = new TaskCompletionSource();
        var handler = new FakeHandler(async (_, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled.SetResult(); throw; }
            return new HttpResponseMessage();
        });
        var vm = Create(handler);
        var running = vm.Settings.CheckForUpdatesAsync();
        for (var i = 0; i < 100 && handler.Count == 0; i++) { await Task.Delay(20); }
        vm.Dispose();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(UpdateCheckState.Failed, vm.Settings.UpdateState);
        Assert.False(vm.Settings.IsUpdateChipVisible);
        Assert.False(vm.Window.IsError);

        var quiet = FakeHandler.Json(ManifestJson());
        var scheduled = Create(quiet);
        var startup = scheduled.Settings.ScheduleStartupUpdateCheck(TimeSpan.FromMilliseconds(200));
        scheduled.Dispose();
        await startup.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.Equal(0, quiet.Count);
        await scheduled.Settings.CheckForUpdatesAsync();
        Assert.Equal(0, quiet.Count);
    }

    // ---- controls ----

    private static void Layout(Window window) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }

    private static T Find<T>(Window window, string name) where T : Control
        => window.GetVisualDescendants().OfType<T>().Single(x => x.Name == name);

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AboutAndChipShowTheOfferAndPortableCopiesGetOnlyTheDownloadPage(bool installedCopy)
    {
        using var vm = Create(FakeHandler.Json(ManifestJson()), installedCopy: installedCopy);
        if (!installedCopy)
        {
            Assert.False(UpdateClient.IsInstalledCopy(_root));
            vm.Settings.RequestUpdateClose = _ => Assert.Fail("Unexpected restart request from a portable or development copy");
        }
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
        window.Show();
        try
        {
            var chip = Find<Button>(window, "UpdateChipButton");
            Layout(window);
            Assert.False(chip.IsVisible);
            Assert.False(chip.Focusable);
            Assert.False(chip.IsTabStop);
            Assert.Contains("updateChip", chip.Classes);

            vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
            vm.Navigation.ShowSettingsCommand.Execute(null);
            await vm.Settings.UpdateCheckTask;
            Layout(window);
            Assert.True(chip.IsEffectivelyVisible);
            Assert.Equal("Update available", chip.Content);
            var status = Find<TextBlock>(window, "UpdateStatusText");
            Assert.Equal("OpenSkiTime 99.0.0 is available", status.Text);
            Assert.True(Find<Button>(window, "CheckForUpdatesButton").IsEffectivelyEnabled);
            var notes = Find<HyperlinkButton>(window, "UpdateReleaseNotesLink");
            var page = Find<HyperlinkButton>(window, "UpdateDownloadPageLink");
            Assert.True(notes.IsEffectivelyVisible);
            Assert.Equal("https://github.com/tnakeli/OpenSkiTime/releases/tag/v99.0.0", notes.NavigateUri!.AbsoluteUri);
            var supportsDownload = installedCopy && OperatingSystem.IsWindows();
            Assert.Equal(!supportsDownload, page.IsEffectivelyVisible);
            Assert.Equal(supportsDownload, Find<Button>(window, "DownloadUpdateButton").IsEffectivelyVisible);
            Assert.False(Find<Button>(window, "RestartToUpdateButton").IsEffectivelyVisible);
            Assert.False(Find<Button>(window, "CancelUpdateDownloadButton").IsEffectivelyVisible);
            Assert.Equal("https://openskiti.me/download/", page.NavigateUri!.AbsoluteUri);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                x => x.Text is { } text && text.Contains("checks openskiti.me for new versions without sending race data", StringComparison.Ordinal));

            // The chip opens Settings > About from any other view.
            vm.Navigation.ShowSeriesCommand.Execute(null);
            Assert.False(vm.Navigation.IsSettingsSection);
            chip.Command!.Execute(null);
            Assert.True(vm.Navigation.IsSettingsSection);
            Assert.Equal(SettingsViewModel.AboutSettingsTab, vm.Settings.SelectedSettingsTab);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task InstalledAboutCancelsAnExplicitDownloadAndOffersTheFallbackAfterFailure()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "In-app installer downloads require Windows.");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloads = 0;
        using var vm = Create(new FakeHandler(async (request, token) =>
        {
            if (request.RequestUri == UpdateEndpoint.Default.ManifestUri)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ManifestJson()) };
            }

            if (++downloads == 1)
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
        window.Show();
        try
        {
            vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
            vm.Navigation.ShowSettingsCommand.Execute(null);
            await vm.Settings.UpdateCheckTask;
            Layout(window);
            Assert.Equal(0, downloads);

            var download = Find<Button>(window, "DownloadUpdateButton");
            var cancel = Find<Button>(window, "CancelUpdateDownloadButton");
            var status = Find<TextBlock>(window, "UpdateDownloadStatusText");
            var fallback = Find<HyperlinkButton>(window, "UpdateDownloadPageLink");
            download.Command!.Execute(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Layout(window);
            Assert.Equal("Connecting to the installer server…", status.Text);
            Assert.True(cancel.IsEffectivelyVisible);
            Assert.False(download.IsEffectivelyVisible);
            Assert.False(Find<Button>(window, "CheckForUpdatesButton").IsEffectivelyEnabled);

            cancel.Command!.Execute(null);
            await vm.Settings.DownloadUpdateCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Layout(window);
            Assert.Equal("Download cancelled. Choose Download update to retry.", status.Text);
            Assert.False(cancel.IsEffectivelyVisible);

            await vm.Settings.DownloadUpdateCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
            Layout(window);
            Assert.Equal(2, downloads);
            Assert.Equal("The installer server returned HTTP 503. Retry or open the download page.", status.Text);
            Assert.True(fallback.IsEffectivelyVisible);
            Assert.True(download.IsEffectivelyEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task OfflineStartupLeavesTheChipHiddenAndTheStatusLineUntouchedWhileAboutSaysSo()
    {
        // The startup status line is only the plain prompt on Windows; elsewhere it reports the missing credential storage.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The startup status line differs without Windows credential storage.");
        using var vm = Create(FakeHandler.Offline());
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
        window.Show();
        try
        {
            var statusBefore = vm.Window.StatusMessage;
            await vm.Settings.ScheduleStartupUpdateCheck(TimeSpan.Zero);
            vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
            vm.Navigation.ShowSettingsCommand.Execute(null);
            await vm.Settings.UpdateCheckTask;
            Layout(window);
            Assert.False(Find<Button>(window, "UpdateChipButton").IsEffectivelyVisible);
            Assert.Equal("Could not check for updates", Find<TextBlock>(window, "UpdateStatusText").Text);
            Assert.False(Find<HyperlinkButton>(window, "UpdateReleaseNotesLink").IsEffectivelyVisible);
            Assert.False(Find<HyperlinkButton>(window, "UpdateDownloadPageLink").IsEffectivelyVisible);
            Assert.Equal(statusBefore, vm.Window.StatusMessage);
            Assert.False(vm.Window.IsError);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WithChecksOffAboutShowsNoUpdateControls()
    {
        using var vm = Create(handler: null);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
        window.Show();
        try
        {
            vm.Settings.SelectedSettingsTab = SettingsViewModel.AboutSettingsTab;
            vm.Navigation.ShowSettingsCommand.Execute(null);
            Layout(window);
            Assert.False(Find<Button>(window, "UpdateChipButton").IsEffectivelyVisible);
            Assert.False(Find<TextBlock>(window, "UpdateStatusText").IsEffectivelyVisible);
            Assert.False(Find<Button>(window, "CheckForUpdatesButton").IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedDownloadLaunchesOnlyWithConsentAndACompletedWindowClose(bool consentAfterRefusal)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "In-app installer restart requires Windows.");
        var offer = new UpdateManifest(ReleaseVersion.Parse("99.0.0"), 3, UpdateRestartTests.Hash);
        var launches = 0;
        var verifications = 0;
        var disposed = false;
        var consentVerificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishConsentVerification = new ManualResetEventSlim();
        using var vm = Create(FakeHandler.Json(
            $$"""{"version":"99.0.0","windowsInstaller":{"size":3,"sha256":"{{UpdateRestartTests.Hash}}" } }"""));
        var restart = new UpdateRestart(_root, ProductInfo.Version, (_, _) =>
        {
            if (Interlocked.Increment(ref verifications) != 2) { return; }
            consentVerificationStarted.SetResult();
            Assert.True(finishConsentVerification.Wait(TimeSpan.FromSeconds(10)));
        }, _ =>
        {
            Assert.True(disposed);
            launches++;
            return 0;
        });
        using var http = new HttpClient(new FakeHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abc") })));
        await new UpdateDownloader(http, _root, (_, _) => { }).DownloadAsync(offer, null, CancellationToken.None);
        Assert.Equal(0, launches);

        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Settings.UpdateRestartHandler = restart;
        vm.Settings.RequestUpdateClose = window.CloseForUpdate;
        window.Closed += (_, _) =>
        {
            restart.CompleteShutdown(() =>
            {
                disposed = true;
            }, vm.Settings.CurrentUpdateOffer);
            closed.SetResult();
        };
        window.Show();
        vm.Settings.ShowAboutCommand.Execute(null);
        await vm.Settings.UpdateCheckTask;
        Layout(window);
        var button = Find<Button>(window, "RestartToUpdateButton");
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        Assert.False(Find<Button>(window, "DownloadUpdateButton").IsEffectivelyVisible);

        var pending = Path.Combine(_root, "pending-update.json");
        vm.Draw.HasUnsavedRunInput = true;
        var request = vm.Settings.RestartToUpdateCommand.ExecuteAsync(null);
        await consentVerificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            window.Close();
            Assert.True(window.IsVisible);
            Assert.False(vm.Settings.CanCheckForUpdates);
        }
        finally { finishConsentVerification.Set(); }
        await request;
        Layout(window);
        Assert.True(window.IsVisible);
        Assert.False(File.Exists(pending));
        Assert.Contains("discard changes", vm.Window.StatusMessage);
        Assert.Equal(0, launches);

        vm.Draw.HasUnsavedRunInput = false;
        if (consentAfterRefusal) { await vm.Settings.RestartToUpdateCommand.ExecuteAsync(null); }
        else { window.Close(); }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(consentAfterRefusal ? 1 : 0, launches);
        Assert.Equal(consentAfterRefusal, File.Exists(pending));
    }

    [AvaloniaTheory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("wrong version")]
    [InlineData("no series")]
    public async Task StartupReportsOutcomeAndRestoresThroughOpenRecent(string scenario)
    {
        var path = Path.Combine(_root, "synthetic.ost");
        if (scenario is "valid" or "wrong version")
        {
            await using var seed = new SeriesWorkspace(new SqliteSeriesFileStore());
            var day = new DateOnly(2026, 12, 1);
            var series = await seed.CreateAsync(path, new SeriesValues("Synthetic Series", "Test Hill", "Club",
                day, day, "FIN", "2026/27"));
            await seed.SaveDeskRowAsync(null, new CompetitorValues("SYNTHETIC", "Test", 2002,
                "123456", "FIN", "Test Club", Gender.Female), null, false, null, series.Revision);
        }
        else if (scenario == "invalid")
        {
            await File.WriteAllTextAsync(path, "Synthetic invalid database");
        }

        var log = Path.Combine(_root, "install-2.0.0.log");
        var offer = new UpdateManifest(ReleaseVersion.Parse("2.0.0"), 3, UpdateRestartTests.Hash);
        var cached = Path.Combine(_root, $"OpenSkiTime-update-{UpdateRestartTests.Hash}.exe");
        await File.WriteAllTextAsync(cached, "abc");
        var original = new UpdateRestart(_root, "1.0.0", (_, _) => { }, _ => 0);
        original.Begin(offer, false, scenario == "no series" ? null : path);
        original.AcceptClose();
        original.CompleteShutdown(() => { }, offer);

        var running = new UpdateRestart(_root, scenario == "wrong version" ? "1.0.0" : "2.0.0",
            (_, _) => Assert.Fail("Unexpected verification"), _ => { Assert.Fail("Unexpected launch"); return 0; });
        using var vm = Create(handler: null);
        var pending = Assert.IsType<PendingUpdate>(running.Consume(["--after-update"]));
        await vm.Settings.RestoreAfterUpdateAsync(running, pending);
        Assert.False(File.Exists(Path.Combine(_root, "pending-update.json")));
        Assert.Equal(scenario == "valid", vm.Series.IsOpen);

        if (scenario == "wrong version")
        {
            Assert.True(vm.Window.IsError);
            Assert.Equal($"The update to 2.0.0 did not finish. Check the installer log at {log} and retry from Settings > About.", vm.Window.StatusMessage);
            Assert.Null(vm.Settings.UpdatedFrom);
            Assert.True(File.Exists(cached));
        }
        else
        {
            Assert.Equal("Updated from 1.0.0", vm.Settings.UpdatedFrom);
            Assert.False(File.Exists(cached));
            if (scenario is "missing" or "invalid")
            {
                Assert.True(vm.Window.IsError);
                Assert.StartsWith("Updated to 2.0.0. Could not reopen the previous series.", vm.Window.StatusMessage);
                Assert.EndsWith("Use File > Open to try again.", vm.Window.StatusMessage);
            }
            else
            {
                Assert.False(vm.Window.IsError);
                Assert.Equal("Updated to 2.0.0.", vm.Window.StatusMessage);
            }
        }

        if (scenario == "valid")
        {
            Assert.Equal(path, vm.Series.RecentFiles[0]);
            var row = Assert.Single(vm.Competitors.VisibleCompetitors, row => !row.IsPlaceholder);
            Assert.Equal("SYNTHETIC", row.Surname);
            Assert.Equal("Test", row.FirstName);
            await vm.Series.CloseSeriesCommand.ExecuteAsync(null);
            await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore());
            Assert.Equal("Synthetic Series", (await reopened.OpenAsync(path)).Values.Name);
        }
        if (scenario == "invalid") { Assert.Equal("Synthetic invalid database", await File.ReadAllTextAsync(path)); }
        if (scenario == "missing") { Assert.False(File.Exists(path)); }
    }
}
