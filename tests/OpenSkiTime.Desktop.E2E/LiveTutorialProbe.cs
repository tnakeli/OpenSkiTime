using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using OpenSkiTime.Tests.FullRace;

namespace OpenSkiTime.Desktop.E2E;

// Diagnostic for writing the B Clock, live timing and live page tutorials (docs/tutorial-videos.md): a small synthetic
// race with a simulated B Clock, a missing System A finish, the EET tab, the live timing control panel with Local running
// and the local live page in a browser. Each stage leaves a screenshot of the screen and the UI Automation tree; a stage
// that fails is written to probe.log and the next one is tried. Opt-in: OPENSKITIME_TUTORIAL_PROBE_LIVE=<folder>.
public sealed class LiveTutorialProbe
{
    private const string PanelTitle = "OpenSkiTime · Live timing control panel";

    [DesktopE2EFact]
    public void ProbeBackupAndLive()
    {
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_TUTORIAL_PROBE_LIVE");
        if (string.IsNullOrWhiteSpace(output)) { return; }
        Directory.CreateDirectory(output);
        var root = DemoVideoTests.DemoRoot();
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Events")).FullName, "Synthetic Alpine Cup 2026.ost");
        var race = new SyntheticRace(raceDate: DateOnly.FromDateTime(DateTime.Now));
        using var app = DesktopApp.Launch(root, local => File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive()));
        app.Maximize();
        var office = new RaceOffice(app, race) { OperatorName = "Race office" };
        void Dump(string name, AutomationElement? scope = null)
        {
            Thread.Sleep(800);
            Capture.Screen().ToFile(Path.Combine(output, name + ".png"));
            File.WriteAllText(Path.Combine(output, name + ".txt"), app.Tree(scope));
        }
        void Stage(string name, Action act)
        {
            try { act(); File.AppendAllText(Path.Combine(output, "probe.log"), name + ": ok\n"); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                File.AppendAllText(Path.Combine(output, "probe.log"), name + ": FAILED " + ex + "\n");
                try { Dump("failed-" + name); } catch (Exception inner) when (inner is not OutOfMemoryException) { }
            }
        }
        office.CreateSeries(file);
        office.CreateCompetition();
        TimingTutorial.Import(app, office, race, 13);
        office.DrawFirstRun();
        var bibs = SeriesFileEvidence.StartOrder(file, 1).OrderBy(x => x.Position).Select(x => x.Bib).ToArray();
        office.OpenRun("Timing", 1);
        office.ConnectSimulator();
        Stage("b-settings", () =>
        {
            office.Navigate("Settings");
            office.SelectTab("Timing devices");
            Dump("b-01-settings");
            app.Click("Add B Clock");
            Thread.Sleep(800);
            Dump("b-02-added");
            office.Select(office.FieldAfter("ROLE", "B Clock Start"), "Simulator");
            Thread.Sleep(800);
            Dump("b-03-simulator");
            app.Click("Back to timing");
            Thread.Sleep(2500);
            office.SwitchInputsOn();
            Dump("b-04-timing");
        });
        Stage("b-race", () =>
        {
            var first = new TimeOnly(DateTime.Now.Hour, 0).AddHours(-1);
            TimingTutorial.SimulateWithB(app, 12, first);
            Thread.Sleep(1500);
            Dump("b-05-timed");
            Invoke(app.ById("ShowBackupButton"));
            Dump("b-06-show-b");
            var start = first.Add(TimeSpan.FromSeconds(45 * 12));
            TimingTutorial.Impulse(app, "Test start", start);
            TimingTutorial.Impulse(app, "Test B start", start.Add(TimeSpan.FromTicks(4200)));
            TimingTutorial.Impulse(app, "Test I1", start.Add(TimeSpan.FromSeconds(5.31)));
            TimingTutorial.Impulse(app, "Test B finish", start.Add(TimeSpan.FromSeconds(10.7438)));
            Thread.Sleep(7000);
            Dump("b-07-missing-a-finish");
        });
        Stage("eet", () =>
        {
            app.Click("Edit result…");
            var dialog = app.Retry(() => app.Window.FindFirstDescendant(app.By.ByName("Edit result").And(app.By.ByControlType(ControlType.Window))));
            Dump("e-01-dialog", dialog);
            var box = dialog.FindAllDescendants(app.By.ByControlType(ControlType.Edit)).First(x => x.BoundingRectangle.Width > 0);
            app.SetText(box, bibs[12].ToString(System.Globalization.CultureInfo.InvariantCulture));
            app.Press(VirtualKeyShort.RETURN);
            Thread.Sleep(800);
            Invoke(app.ById("TimingResultEetTab", dialog));
            Thread.Sleep(800);
            Dump("e-02-eet", dialog);
            office.Select(app.ById("EetPositionChoice", dialog), "Finish");
            Thread.Sleep(1200);
            Dump("e-03-eet-finish", dialog);
            Invoke(app.ById("CloseTimingClassification", dialog));
        });
        Stage("live-panel", () =>
        {
            app.Click("Live timing…");
            var panel = app.Retry(() => app.Automation.GetDesktop().FindFirstChild(app.By.ByName(PanelTitle)), TimeSpan.FromSeconds(30));
            Thread.Sleep(2000);
            Dump("l-01-panel", panel);
            var local = panel.FindAllDescendants(app.By.ByName("Start").And(app.By.ByControlType(ControlType.Button))).First();
            Invoke(local);
            var url = app.Retry(() => panel.FindAllDescendants(app.By.ByControlType(ControlType.Text))
                .FirstOrDefault(x => (x.Name ?? "").StartsWith("http://", StringComparison.Ordinal))?.Name, TimeSpan.FromSeconds(60));
            Thread.Sleep(3000);
            Dump("l-02-local-running", panel);
            File.WriteAllText(Path.Combine(output, "local-url.txt"), url);
            var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
            var profile = Directory.CreateDirectory(Path.Combine(root, "EdgeProfile")).FullName;
            using var browser = Process.Start(edge, $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --start-maximized --app={url}");
            try
            {
                Thread.Sleep(8000);
                var window = app.Retry(() => app.Automation.GetDesktop().FindAllChildren().FirstOrDefault(x => (x.ClassName ?? "").StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) && x.BoundingRectangle.Width > 800), TimeSpan.FromSeconds(30));
                Dump("w-01-page", window);
                // Racers on course and finished while the page is open.
                var start = app.Button("Test start");
                start.Patterns.Invoke.Pattern.Invoke();
                Thread.Sleep(6000);
                Dump("w-02-on-course", window);
            }
            finally
            {
                // The window must not stay over the desktop for the next run.
                try { if (browser is { HasExited: false }) { browser.Kill(entireProcessTree: true); } } catch (InvalidOperationException) { }
            }
        });
    }

    private static void Invoke(AutomationElement element)
    {
        if (element.Patterns.Invoke.IsSupported) { element.Patterns.Invoke.Pattern.Invoke(); }
        else if (element.Patterns.SelectionItem.IsSupported) { element.Patterns.SelectionItem.Pattern.Select(); }
        else if (element.Patterns.Toggle.IsSupported) { element.Patterns.Toggle.Pattern.Toggle(); }
        else { DesktopApp.Invoke(element); }
        Thread.Sleep(400);
    }
}
