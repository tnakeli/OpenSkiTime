using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace OpenSkiTime.Desktop.E2E;

// Tutorials of the B Clock and EET, the live timing control panel and the live page
// (scripts/tutorial-video/tutorials/{b-clock,live-timing,live-page}.json, docs/tutorial-videos.md) with the fictional
// synthetic race. Opt-in like TimingTutorialTests. The live timing tutorial publishes the fictional race on the hosted
// Cloud service for about a minute and deletes the session before the recording ends.
public sealed partial class LiveTutorialTests
{
    private const string PanelTitle = "OpenSkiTime · Live timing control panel";
    private const string PageTitle = "OpenSkiTime Live";
    // B Clock tutorial: the racers timed before the one whose System A finish is missing.
    private const int References = 11;

    [DesktopE2EFact]
    public void RecordBClock() => TimingTutorial.Record("b-clock", t =>
    {
        t.Office.Navigate("Settings");
        t.Office.SelectTab("Timing devices");
    }, (t, video) =>
    {
        var app = t.App;
        // Typed device times an hour back, 45 seconds apart; the racer with the missing finish starts after the others.
        var first = new TimeOnly(DateTime.Now.Hour, 0).AddHours(-1);
        var target = first.Add(TimeSpan.FromSeconds(45 * References));
        var bib = t.Bibs[References].ToString(CultureInfo.InvariantCulture);
        video.Step("intro", () => { });
        video.Step("add", () =>
        {
            var add = app.Button("Add B Clock");
            video.Camera(new System.Drawing.Rectangle(0, 330, 1264, 560), 0);
            video.Click(add, "add");
            Thread.Sleep(700);
            var source = t.Office.FieldAfter("ROLE", "B Clock Start");
            video.Click(source, "source");
            Thread.Sleep(500);
            video.Click(t.Option("Simulator"));
            Thread.Sleep(600);
        });
        video.Step("limits", () =>
        {
            var warning = t.Office.FieldAfter("B Clock", "FINISH WARNING (MS)").BoundingRectangle;
            video.Move(new(warning.Left + 60, warning.Top + warning.Height / 2), "warn");
        });
        video.Step("back", () =>
        {
            video.Click(app.Button("Back to timing"), "back");
            video.Wait(() => app.TryByName("SIMULATION · no physical device") is not null, "timing open", 20);
            Thread.Sleep(600);
            video.Overview();
            video.Hover(app.ById("BackupClockStatusText"), "status");
        });
        video.Step("race", () =>
        {
            t.Office.SwitchInputsOn();
            video.Camera(app.ById("TimestampsGrid"));
            video.At("both", -1.5);
            TimingTutorial.SimulateWithB(app, References, first);
            video.Overview();
        });
        video.Step("showb", () =>
        {
            video.Click(app.ById("ShowBackupButton"), "show");
            Thread.Sleep(600);
            // The B panel itself is not in the automation tree; its Hide B button and grid are.
            var grid = app.ById("BackupTimesGrid").BoundingRectangle;
            var panel = System.Drawing.Rectangle.Union(grid, app.ById("HideBackupButton").BoundingRectangle);
            video.Camera(panel, 40);
            video.Move(new(grid.Left + 500, grid.Top + 60), "diff");
        });
        video.Step("missing", () =>
        {
            video.Overview();
            video.Camera(new System.Drawing.Rectangle(0, 110, 1920, 450), 0);
            video.Fire(() =>
            {
                TimingTutorial.Impulse(app, "Test start", target);
                TimingTutorial.Impulse(app, "Test B start", target.Add(TimeSpan.FromTicks(4200)));
            }, "start");
            TimingTutorial.Impulse(app, "Test I1", target.Add(TimeSpan.FromSeconds(5.31)));
            video.Fire(() => TimingTutorial.Impulse(app, "Test B finish", target.Add(TimeSpan.FromSeconds(10.7438))), "miss");
            Thread.Sleep(1200);
            video.Hover(t.Row("RunningGrid", t.Bibs[References]));
        });
        AutomationElement dialog = null!;
        video.Step("open", () =>
        {
            video.Overview();
            video.Click(app.ById("EditClassificationToggle"), "edit");
            dialog = app.Retry(() => app.Window.FindFirstDescendant(app.By.ByName("Edit result").And(app.By.ByControlType(ControlType.Window))));
            // The calculation needs the whole screen, but its buttons must stay clear of the taskbar at the bottom edge.
            Place(dialog, 0, 0, 1920, 1000);
            Thread.Sleep(600);
            var box = app.Retry(() => dialog.FindAllDescendants(app.By.ByControlType(ControlType.Edit)).FirstOrDefault(x => x.BoundingRectangle.Width > 0));
            video.Click(box, "bib");
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            video.Type(bib);
            Keyboard.Type(VirtualKeyShort.RETURN);
            Thread.Sleep(600);
            video.Click(app.ById("TimingResultEetTab", dialog), "eet");
            Thread.Sleep(800);
        });
        video.Step("choose", () =>
        {
            video.Click(app.ById("EetPositionChoice", dialog), "finish");
            Thread.Sleep(400);
            video.Click(t.Option("Finish"));
            video.Wait(() => app.ById("EetReferenceGrid", dialog).FindAllDescendants(app.By.ByControlType(ControlType.DataItem)).Length > 5, "references listed", 20);
            Thread.Sleep(500);
            video.Camera(app.ById("EetPositionChoice", dialog), app.ById("EetReplacementReasonChoice", dialog));
            video.Hover(app.ById("EetSourceChoice", dialog), "source");
            video.Hover(app.ById("EetBackupTime", dialog), "time");
        });
        video.Step("refs", () =>
        {
            var grid = app.ById("EetReferenceGrid", dialog);
            video.Camera(grid);
            video.Hover(grid, "refs");
            var diff = Visible(app, "DIFF B − A", dialog).BoundingRectangle;
            video.Move(new(diff.Left + 40, diff.Bottom + 120), "diff");
            video.Camera(app.ById("EetSumText", dialog), app.ById("EetNetTimeText", dialog));
            video.Hover(app.ById("EetAverageText", dialog), "avg");
        });
        video.Step("result", () =>
        {
            video.Hover(app.ById("EetResultText", dialog), "eetv");
            video.Hover(app.ById("EetNetTimeText", dialog), "net");
            video.Camera(app.ById("EetPositionChoice", dialog), app.ById("EetReplacementReasonChoice", dialog));
            video.Click(app.ById("EetReplacementReasonChoice", dialog), "why");
            Thread.Sleep(400);
            video.Click(t.Option("Photocell alignment"));
            Thread.Sleep(500);
            var save = app.ById("SaveEet", dialog);
            video.Camera(save, app.ById("SaveEetPdf", dialog));
            video.Click(save, "save");
            Thread.Sleep(1200);
        });
        video.Step("pdf", () => video.Hover(app.ById("SaveEetPdf", dialog), "pdf"));
        video.Step("end", () =>
        {
            var close = app.ById("CloseTimingClassification", dialog);
            video.Click(close);
            Thread.Sleep(800);
            // The first click after saving can leave the dialog open; the button's own action closes it then.
            if (DialogOpen(app)) { close.Patterns.Invoke.Pattern.Invoke(); }
            app.WaitUntil(() => !DialogOpen(app), "Edit result closed", TimeSpan.FromSeconds(10));
            Thread.Sleep(400);
            video.Overview();
            video.Hover(t.Row("RankingGrid", t.Bibs[References]));
        }, gap: 1.2);
    }, TimingTutorial.Stage.Timing, References + 1);

    [DesktopE2EFact]
    public void RecordLiveTiming() => TimingTutorial.Record("live-timing", t =>
    {
        TimingTutorial.Simulate(t.App, 5);
        WakeCloud();
    }, (t, video) =>
    {
        var app = t.App;
        AutomationElement panel = null!;
        var closed = false;
        AutomationElement[] Buttons(string name) => panel.FindAllDescendants(app.By.ByName(name).And(app.By.ByControlType(ControlType.Button)))
            .Where(x => x.BoundingRectangle.Width > 0).OrderBy(x => x.BoundingRectangle.Top).ToArray();
        AutomationElement Url(string prefix) => app.Retry(() => panel.FindAllDescendants(app.By.ByControlType(ControlType.Text))
            .FirstOrDefault(x => (x.Name ?? "").StartsWith(prefix, StringComparison.Ordinal)), TimeSpan.FromSeconds(60));
        bool Published() => panel.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Any(x => (x.Name ?? "").StartsWith("https://live.openskiti.me/", StringComparison.Ordinal));
        // The public session never outlives the recording, also when a step failed: the panel is brought to the front
        // (the main window may cover it) and the session deleted.
        void DeleteCloud()
        {
            if (panel is null || closed || !Published()) { return; }
            Place(panel, 40, 40, 980, 990);
            DesktopApp.Invoke(Buttons("Delete session").Last());
            app.WaitUntil(() => !Published(), "cloud session deleted", TimeSpan.FromSeconds(30));
        }
        try
        {
            video.Step("intro", () => { });
            video.Step("open", () =>
            {
                video.Click(app.Button("Live timing…"), "button");
                panel = app.Retry(() => app.Automation.GetDesktop().FindFirstChild(app.By.ByName(PanelTitle)), TimeSpan.FromSeconds(30));
                Place(panel, 40, 40, 980, 990);
                Thread.Sleep(1500);
            });
            video.Step("local", () =>
            {
                video.Camera(panel.BoundingRectangle with { Width = 480 }, 0);
                video.Hover(Text(app, panel, "LOCAL"), "local");
                video.Click(Buttons("Start")[0], "start");
                video.Hover(Url("http://"), "url");
            });
            video.Step("cloud", () =>
            {
                video.Camera(panel.BoundingRectangle, 0);
                video.Hover(Text(app, panel, "CLOUD"), "cloud");
                video.Hover(app.Field("Cloud URL", panel), "server");
                video.Click(Buttons("Start")[1], "start");
                video.Hover(Url("https://live.openskiti.me/"), "url");
                video.Hover(Buttons("Copy URL").Last(), "copy");
            });
            video.Step("fis", () =>
            {
                video.Hover(Text(app, panel, "FIS Live Timing"), "fis");
                video.Hover(app.Field("Password", panel), "password");
                video.Hover(app.Field("HTTPS URL", panel), "https");
                video.Hover(app.Retry(() => panel.FindFirstDescendant(app.By.ByName("Use TCP instead of HTTPS"))), "tcp");
                video.Hover(Buttons("Start")[2], "start");
            });
            video.Step("together", () =>
            {
                video.Overview();
                var lights = app.Retry(() => app.Window.FindAllDescendants(app.By.ByName("Cloud")).FirstOrDefault(x => x.BoundingRectangle.Top < 110 && x.BoundingRectangle.Left > 1200));
                video.Camera(new System.Drawing.Rectangle(1080, 36, 840, 470), 0);
                video.Hover(lights, "lights");
                // Racers finish meanwhile; the live channels publish every change.
                t.Pulse("Test start");
            });
            video.Step("stop", () =>
            {
                Place(panel, 40, 40, 980, 990);
                video.Camera(panel.BoundingRectangle with { Width = 480 }, 0);
                video.Hover(Buttons("Stop")[1], "stop");
                video.Click(Buttons("Delete session").Last(), "delete");
                video.Wait(() => !Published(), "cloud session deleted", 30);
            });
            video.Step("end", () =>
            {
                // A failed stop step (rehearsal goes on) left the session published; closing the panel would not delete it.
                DeleteCloud();
                Place(panel, 40, 40, 980, 990);
                var close = app.Retry(() => panel.FindAllDescendants(app.By.ByAutomationId("Close")).FirstOrDefault(x => x.BoundingRectangle.Width > 0));
                video.Click(close);
                app.WaitUntil(() => app.Automation.GetDesktop().FindFirstChild(app.By.ByName(PanelTitle)) is null, "control panel closed", TimeSpan.FromSeconds(20));
                closed = true;
                video.Overview();
                video.Move(new(1300, 300));
            }, gap: 1.2);
        }
        finally
        {
            DeleteCloud();
        }
    });

    [DesktopE2EFact]
    public void RecordLivePage()
    {
        Process? browser = null;
        AutomationElement page = null!;
        try
        {
            TimingTutorial.Record("live-page", t =>
            {
                var app = t.App;
                TimingTutorial.Simulate(app, 5);
                app.Click("Live timing…");
                var panel = app.Retry(() => app.Automation.GetDesktop().FindFirstChild(app.By.ByName(PanelTitle)), TimeSpan.FromSeconds(30));
                DesktopApp.Invoke(panel.FindAllDescendants(app.By.ByName("Start").And(app.By.ByControlType(ControlType.Button))).OrderBy(x => x.BoundingRectangle.Top).First());
                var url = app.Retry(() => panel.FindAllDescendants(app.By.ByControlType(ControlType.Text))
                    .FirstOrDefault(x => (x.Name ?? "").StartsWith("http://", StringComparison.Ordinal))?.Name, TimeSpan.FromSeconds(60));
                Thread.Sleep(2000);
                // A browser of its own with an empty profile, full screen without address bar or account.
                var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
                var profile = Path.Combine(app.Root, "BrowserProfile");
                if (Directory.Exists(profile)) { Directory.Delete(profile, true); }
                Directory.CreateDirectory(profile);
                browser = Process.Start(edge, $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --disable-features=msEdgeSidebarV2 --kiosk {url} --edge-kiosk-type=fullscreen");
                var window = app.Retry(() => app.Automation.GetDesktop().FindAllChildren()
                    .FirstOrDefault(x => (x.Name ?? "").Contains(PageTitle, StringComparison.Ordinal) && x.BoundingRectangle.Width > 1800), TimeSpan.FromSeconds(40));
                var handle = window.Properties.NativeWindowHandle.Value;
                SetWindowPos(handle, -1, 0, 0, 1920, 1080, 0x0040);
                SetForegroundWindow(handle);
                page = app.Retry(() => window.FindFirstDescendant(app.By.ByControlType(ControlType.Document)), TimeSpan.FromSeconds(30));
                app.WaitUntil(() => page.FindAllDescendants(app.By.ByControlType(ControlType.ListItem)).Any(x => (x.Name ?? "").StartsWith("Last finish", StringComparison.Ordinal)), "live page shows the race", TimeSpan.FromSeconds(30));
                Thread.Sleep(1500);
            }, (t, video) =>
            {
                var app = t.App;
                AutomationElement Find(Func<AutomationElement, bool> match) => app.Retry(() => page.FindAllDescendants().FirstOrDefault(x => x.BoundingRectangle.Width > 0 && match(x)));
                AutomationElement Named(string name, ControlType type) => Find(x => x.ControlType == type && x.Name == name);
                AutomationElement Banner(string start) => Find(x => x.ControlType == ControlType.ListItem && (x.Name ?? "").StartsWith(start, StringComparison.Ordinal));
                video.Step("intro", () => { });
                video.Step("bar", () =>
                {
                    video.Camera(new System.Drawing.Rectangle(840, 0, 1080, 607), 0);
                    video.Hover(Find(x => x.ControlType == ControlType.Text && (x.Name ?? "").StartsWith("Run 1 · ", StringComparison.Ordinal)), "update");
                    video.Hover(Named("Live", ControlType.Text), "live");
                });
                video.Step("banner", () =>
                {
                    t.Pulse("Test start");
                    video.Camera(new System.Drawing.Rectangle(0, 0, 1080, 607), 0);
                    // The topmost banner rows are the next starters, above the racers on course and the latest finisher.
                    video.Hover(Find(x => x.ControlType == ControlType.ListItem && x.Parent?.Name == "Start, course and finish"
                        && !(x.Name ?? "").StartsWith("On course", StringComparison.Ordinal) && !(x.Name ?? "").StartsWith("Last finish", StringComparison.Ordinal)), "next");
                    video.Hover(Banner("On course"), "course");
                    t.Pulse("Test I1");
                    video.Hover(Banner("Last finish"), "last");
                });
                video.Step("splits", () =>
                {
                    video.Camera(new System.Drawing.Rectangle(840, 0, 1080, 607), 0);
                    video.Hover(Named("Intermediate", ControlType.Button), "inter");
                    video.Click(Named("Sector", ControlType.Button), "sector");
                    Thread.Sleep(500);
                    video.Hover(Find(x => x.ControlType == ControlType.DataItem && SplitWithRank().IsMatch(x.Name ?? "")), "rank");
                    Thread.Sleep(1200);
                    video.Click(Named("Intermediate", ControlType.Button));
                });
                video.Step("finish", () =>
                {
                    video.Overview();
                    video.Fire(() => t.Pulse("Test finish"), "finish");
                    Thread.Sleep(800);
                    video.Hover(Banner("Last finish"));
                });
                video.Step("search", () =>
                {
                    var search = Find(x => x.ControlType == ControlType.Edit && (x.Name ?? "").StartsWith("Search racers", StringComparison.Ordinal));
                    video.Camera(new System.Drawing.Rectangle(0, 120, 1080, 607), 0);
                    video.Click(search, "search");
                    video.Type("can");
                    video.Keys("enter", VirtualKeyShort.RETURN);
                    Thread.Sleep(600);
                    video.Click(Find(x => x.ControlType == ControlType.Button && (x.Name ?? "").StartsWith("Remove filter", StringComparison.Ordinal)), "clear");
                    Thread.Sleep(400);
                });
                video.Step("favorites", () =>
                {
                    var star = Find(x => x.ControlType == ControlType.Button && (x.Name ?? "").StartsWith("Favorite ", StringComparison.Ordinal));
                    video.Click(star, "star");
                    var favorites = Named("★ Favorites", ControlType.Button);
                    video.Click(favorites, "fav");
                    Thread.Sleep(1500);
                    video.Click(favorites);
                    Thread.Sleep(400);
                });
                video.Step("stats", () =>
                {
                    video.Overview();
                    video.Move(new(960, 700));
                    Mouse.Scroll(-15);
                    Thread.Sleep(800);
                    var stats = Find(x => (x.Name ?? "") == "Race statistics");
                    video.Hover(stats, "stats");
                    var nations = Find(x => (x.Name ?? "").StartsWith("Racers by nation", StringComparison.Ordinal));
                    video.Click(nations, "nation");
                    Thread.Sleep(700);
                    var below = nations.BoundingRectangle.Bottom;
                    var nation = Find(x => x.ControlType == ControlType.Button && x.BoundingRectangle.Top > below && (x.Name ?? "").Length > 2);
                    video.Click(nation, "filter");
                    Thread.Sleep(900);
                });
                video.Step("end", () => { video.Overview(); video.Move(new(1300, 300)); }, gap: 1.2);
            }, TimingTutorial.Stage.Timing);
        }
        finally
        {
            if (browser is { HasExited: false }) { browser.Kill(entireProcessTree: true); }
            browser?.Dispose();
        }
    }

    // The hosted service sleeps when idle and takes up to two minutes to wake; waking it before the recording keeps the
    // public address on screen while the narration speaks of it.
    private static void WakeCloud()
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var until = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < until)
        {
            try { if (http.GetAsync(new Uri("https://live.openskiti.me/health")).GetAwaiter().GetResult().IsSuccessStatusCode) { return; } }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { }
            Thread.Sleep(3000);
        }
    }

    private static bool DialogOpen(DesktopApp app)
        => app.Window.FindFirstDescendant(app.By.ByName("Edit result").And(app.By.ByControlType(ControlType.Window))) is not null;

    private static AutomationElement Visible(DesktopApp app, string name, AutomationElement scope)
        => app.Retry(() => scope.FindAllDescendants(app.By.ByName(name)).FirstOrDefault(x => x.BoundingRectangle.Width > 0 && !x.IsOffscreen));

    private static AutomationElement Text(DesktopApp app, AutomationElement scope, string name)
        => app.Retry(() => scope.FindAllDescendants(app.By.ByName(name).And(app.By.ByControlType(ControlType.Text))).FirstOrDefault(x => x.BoundingRectangle.Width > 0));

    private static void Place(AutomationElement window, int x, int y, int width, int height)
    {
        var handle = window.Properties.NativeWindowHandle.Value;
        SetWindowPos(handle, 0, x, y, width, height, 0x0040);
        SetForegroundWindow(handle);
    }

    [GeneratedRegex(@"^\d+:\d\d\.\d\d \(\d+\)$")]
    private static partial Regex SplitWithRank();

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint handle);
}
