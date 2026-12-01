using System.Net;
using System.Text;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

// Update checking in the real window against a local loopback manifest server (OPENSKITIME_UPDATE_MANIFEST=http://127.0.0.1:<port>/...).
// The startup check runs about 30 seconds after the window opens, so the first test waits for the chip without opening About.
public sealed class UpdateCheckTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // Serves the manifest for a newer stable version and counts requests; a failing server answers 500.
    private sealed class ManifestServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _serve;
        private int _requests;
        public string Url { get; }
        public int Requests => Volatile.Read(ref _requests);
        public string? LastUserAgent { get; private set; }
        public string? LastQuery { get; private set; }

        public ManifestServer(bool fail = false)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/updates/v1/latest.json";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _serve = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                    Interlocked.Increment(ref _requests);
                    LastUserAgent = context.Request.UserAgent;
                    LastQuery = context.Request.Url!.Query;
                    if (fail) { context.Response.StatusCode = 500; }
                    else
                    {
                        var bytes = Encoding.UTF8.GetBytes($$"""{ "version": "99.0.0", "windowsInstaller": { "size": 1234, "sha256": "{{Hash}}" } }""");
                        await context.Response.OutputStream.WriteAsync(bytes);
                    }
                    context.Response.Close();
                }
            });
        }

        public void Dispose() { _listener.Close(); _serve.Wait(TimeSpan.FromSeconds(5)); }
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "openskiti-e2e-update", Guid.NewGuid().ToString("N"));

    private static void OpenAbout(DesktopApp app, bool updatesEnabled = true)
    {
        app.Click("Settings");
        Thread.Sleep(300);
        app.Press(VirtualKeyShort.ESCAPE);
        Thread.Sleep(200);
        DesktopApp.Invoke(app.ByName("About", ControlType.TabItem));
        if (updatesEnabled) { app.ById("UpdateStatusText"); } else { app.ById("AboutProductText"); }
    }

    private static string Text(AutomationElement element) => element.Name ?? "";

    [DesktopE2EFact]
    public void StartupCheckShowsAPassiveChipThatOpensAboutAndAboutOffersTheLinks()
    {
        using var server = new ManifestServer();
        var root = NewRoot();
        try
        {
            using var app = DesktopApp.Launch(root, environment: new Dictionary<string, string> { [DesktopApp.UpdateManifestVariable] = server.Url });
            // No About visit: the check about 30 seconds after the window opened offers the update.
            app.WaitUntil(() => FindChip(app) is not null, "update chip after the startup check", TimeSpan.FromSeconds(75));
            var chip = FindChip(app)!;
            Assert.False(chip.Properties.IsKeyboardFocusable.ValueOrDefault, "The chip is passive and never takes focus.");
            Assert.Equal("OpenSkiTime/" + OpenSkiTimeVersion(), server.LastUserAgent);
            Assert.Equal("", server.LastQuery);

            DesktopApp.Invoke(chip);
            var status = app.ById("UpdateStatusText");
            app.WaitUntil(() => Text(app.ById("UpdateStatusText")).Contains("99.0.0", StringComparison.Ordinal), "About shows the offered version");
            Assert.Contains("is available", Text(status), StringComparison.Ordinal);
            app.ById("CheckForUpdatesButton");
            app.ById("UpdateReleaseNotesLink");
            // The built application folder has no unins000.exe, so it is a portable/development copy: the download page link is shown.
            app.ById("UpdateDownloadPageLink");

            var before = server.Requests;
            app.Click("Check now");
            app.WaitUntil(() => server.Requests > before, "Check now sends a request");
        }
        finally { DeleteRoot(root); }
    }

    [DesktopE2EFact]
    public void UnreachableServerShowsTheFailureOnlyInAbout()
    {
        var root = NewRoot();
        string unreachable;
        using (var probe = new ManifestServer()) { unreachable = probe.Url; } // the port is free again once the server is closed
        try
        {
            using var app = DesktopApp.Launch(root, environment: new Dictionary<string, string> { [DesktopApp.UpdateManifestVariable] = unreachable });
            OpenAbout(app);
            app.WaitUntil(() => Text(app.ById("UpdateStatusText")).StartsWith("Could not check for updates", StringComparison.Ordinal), "About reports the failed check");
            Assert.Null(FindChip(app));
            Assert.Null(app.TryByName("Update available"));
            app.Press(VirtualKeyShort.ESCAPE);
            Assert.Null(FindChip(app));
        }
        finally { DeleteRoot(root); }
    }

    [DesktopE2EFact]
    public void FailingServerAnswerShowsTheFailureOnlyInAbout()
    {
        using var server = new ManifestServer(fail: true);
        var root = NewRoot();
        try
        {
            using var app = DesktopApp.Launch(root, environment: new Dictionary<string, string> { [DesktopApp.UpdateManifestVariable] = server.Url });
            OpenAbout(app);
            app.WaitUntil(() => Text(app.ById("UpdateStatusText")).StartsWith("Could not check for updates", StringComparison.Ordinal), "About reports the failed check");
            Assert.True(server.Requests >= 1);
            Assert.Null(FindChip(app));
        }
        finally { DeleteRoot(root); }
    }

    [DesktopE2EFact]
    public void DefaultLaunchMakesNoUpdateRequest()
    {
        using var server = new ManifestServer();
        var root = NewRoot();
        try
        {
            // The inherited environment points at the loopback server, but DesktopApp launches with updates off by default.
            var inherited = Environment.GetEnvironmentVariable(DesktopApp.UpdateManifestVariable);
            Environment.SetEnvironmentVariable(DesktopApp.UpdateManifestVariable, server.Url);
            DesktopApp app;
            try { app = DesktopApp.Launch(root); }
            finally { Environment.SetEnvironmentVariable(DesktopApp.UpdateManifestVariable, inherited); }
            using (app)
            {
                OpenAbout(app, updatesEnabled: false);
                Thread.Sleep(1500);
                Assert.Equal(0, server.Requests);
                Assert.Null(FindChip(app));
                Assert.Null(app.Window.FindFirstDescendant(app.By.ByAutomationId("UpdateStatusText")));
                Assert.Null(app.Window.FindFirstDescendant(app.By.ByAutomationId("CheckForUpdatesButton")));
            }
        }
        finally { DeleteRoot(root); }
    }

    private static AutomationElement? FindChip(DesktopApp app)
        => app.Window.FindFirstDescendant(app.By.ByAutomationId("UpdateChipButton"));

    private static string OpenSkiTimeVersion()
    {
        var exe = DesktopApp.Executable();
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
        return (info.ProductVersion ?? "").Split('+', 2)[0];
    }

    private static void DeleteRoot(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the application may still release files */ }
    }
}
