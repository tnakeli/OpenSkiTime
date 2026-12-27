using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using OpenSkiTime.Application;
using OpenSkiTime.Tests.FullRace;
using static OpenSkiTime.Desktop.E2E.OfficeTutorialTests;

namespace OpenSkiTime.Desktop.E2E;

// The narrated demonstration of a complete race (scripts/tutorial-video/tutorials/full-race.json, docs/tutorial-videos.md):
// 100 fictional racers from the entry list to the PDF documents, with a missing System A time, EET and a disqualification.
// The long parts of both runs are performed between two cue words, so the composer shows them in fast motion.
// Opt-in like TimingTutorialTests; OPENSKITIME_DEMO_LETTERHEAD names an optional A4 background PDF for the documents
// (scripts/demo-video/make-letterhead.py).
public sealed class FullRaceVideoTests
{
    private const string ReportsTitle = "OpenSkiTime documents";
    private static readonly string[] s_reports = ["OfficialResults", "PenaltyCalculation", "TimingReport"];
    private static readonly string[] s_sections = ["Competitors", "Start lists", "Timing", "Results", "Timing report", "PDF Factory"];
    private static readonly (string Field, string Time)[] s_synchronization = [("SYNC TIME", "09:00:00.0000"), ("A SYNC CHECK", "09:05:00.0000"), ("B SYNC CHECK", "09:05:00.0003"), ("HAND SYNC", "09:00:00.00")];
    private static readonly string[] s_inputs = ["START", "I1", "FINISH"];
    // Athletes (by points) whose result counts neither for the penalty nor for a tie that the narration mentions.
    private static readonly int[] s_exchange = [11, 13];
    private static readonly System.Drawing.Rectangle s_upperLeft = new(0, 36, 1264, 711);

    [DesktopE2EFact]
    public void RecordFullRace()
    {
        KioskBrowser? live = null, documents = null;
        try
        {
            TimingTutorial.Record("full-race", t =>
            {
                PrepareTiming(t);
                if (Environment.GetEnvironmentVariable("OPENSKITIME_DEMO_LETTERHEAD") is { Length: > 0 } letterhead)
                {
                    var copy = Path.Combine(t.App.Root, "Organizer letterhead.pdf");
                    File.Copy(letterhead, copy);
                    t.Office.UsePdfBackground(copy);
                }
                documents = KioskBrowser.Open(t.App, "DocumentsProfile", DocumentsPage(t.App.Root), ReportsTitle);
                documents.Hide();
                t.App.Maximize();
                // The local live page opens before the draw and follows the race from there.
                t.Office.Navigate("Competitions");
                live = KioskBrowser.Open(t.App, "BrowserProfile", LiveTutorialTests.StartLocalLive(t.App), LiveTutorialTests.PageTitle);
                live.Hide();
                t.App.Maximize();
                t.Office.Navigate("Competitors");
            }, (t, video) => Perform(t, video, live!, documents!), TimingTutorial.Stage.Competition, seed: SeedReportDefaults);
        }
        finally
        {
            live?.Dispose();
            documents?.Dispose();
        }
    }

    // Settings → Timing report: invented equipment and people, so that the timing report is complete.
    private static void SeedReportDefaults(string localData)
    {
        static TimingReportDevice Device(string model, string serial) => new("Synthetic", model, serial, "SYN." + serial);
        File.WriteAllText(Path.Combine(localData, "timing-report-defaults.json"), JsonSerializer.Serialize(new TimingReportDefaults
        {
            TimerA = Device("Timer T1", "1001"), TimerB = Device("Timer T1", "1002"), StartDevice = Device("Start gate G1", "2001"),
            FinishCellsA = Device("Photocell P1", "3001"), FinishCellsB = Device("Photocell P1", "3002"),
            ChiefOfTiming = new("Taru", "SYNTHCHIEF", "FIN", "chief@example.com", "+000 000 0001"), Timekeeper = new("Timo", "SYNTHTIMER", "FIN", "timer@example.com", "+000 000 0002", Company: "Synthetic Timing"),
        }));
    }

    // The simulator as System A with one intermediate, and as an independent B Clock.
    private static void PrepareTiming(TimingTutorial t)
    {
        var (app, office) = (t.App, t.Office);
        office.Navigate("Settings");
        office.SelectTab("Timing devices");
        office.Select(t.StartSource(), "Simulator");
        app.SetText(office.FieldAfter("DEVICE DATE", "OPERATOR"), "Race office");
        if (app.TryByName("Intermediate 1") is null) { app.Click("Add intermediate"); Thread.Sleep(500); }
        app.Click("Add B Clock");
        // The new B Clock looks for a Timy first, and the connection message moves the form, which closes an open list.
        Thread.Sleep(3000);
        for (var attempt = 0; ; attempt++)
        {
            try { office.Select(office.FieldAfter("ROLE", "B Clock Start"), "Simulator"); break; }
            catch (TimeoutException) when (attempt < 2) { }
        }
        Thread.Sleep(600);
        office.BackupClock = true;
        office.FastImpulses = true;
    }

    private static void Perform(TimingTutorial t, TutorialRecorder video, KioskBrowser live, KioskBrowser documents)
    {
        var (app, office, race) = (t.App, t.Office, t.Office.Race);
        IReadOnlyList<(int Position, int Bib, string Code)> order = [];
        IReadOnlyList<(int Position, string Kind, Action Act)> events = [];
        Dictionary<string, SyntheticRun> run1 = [], run2 = [];
        var next = 0;
        // Performs the events of the run up to and including this one.
        void Through(int position, string kind)
        {
            bool last;
            do { last = events[next].Position == position && events[next].Kind == kind; events[next++].Act(); } while (!last);
        }
        void Open(string section, int run, string? cue, string? runCue)
        {
            video.Click(app.Button(section), cue);
            Thread.Sleep(300);
            video.Click(t.MenuItem(t.Competition));
            Thread.Sleep(300);
            video.Click(t.MenuItem($"Run {run}"), runCue);
            Thread.Sleep(600);
            CloseMenus(app);
        }

        video.Step("intro", () =>
        {
            // The sections of the race from the entry list to the reports, while the narration names them.
            Thread.Sleep(7600);
            foreach (var section in s_sections) { video.Hover(app.Button(section)); Thread.Sleep(250); }
        });
        video.Step("entries", () =>
        {
            Clipboard.SetText(race.CompetitorTsv());
            var grid = app.ById("CompetitorGrid").BoundingRectangle;
            video.ClickAt(new(grid.Left + grid.Width / 2, grid.Top + 60));
            video.Keys("paste", VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            video.Wait(() => app.TryByName($"Pasted {SyntheticRace.AthleteCount} rows. Review the highlighted cells, then choose Save.") is not null, "pasted rows", 30);
            video.Click(app.Button("Save"), "save");
            video.Wait(() => app.TryByName("All changes saved") is not null, "competitors saved", 30);
        });
        video.Step("draw", () =>
        {
            Open("Start lists", 1, "lists", "run");
            video.Wait(() => app.TryByName("Waiting for draw") is not null, "start list open", 20);
            video.Click(app.Button("Draw"), "draw");
            video.Wait(() => app.TryByName("Start list ready") is not null, "start list drawn", 30);
            var group = Header(app, "GROUP");
            video.Move(new(group.Left + 40, group.Bottom + 31 * 17), "rest");
            video.At("last");
            for (var i = 0; i < 40; i++) { Mouse.Scroll(-3); Thread.Sleep(25); }
            order = SeriesFileEvidence.StartOrder(t.File, 1);
            (run1, run2) = Plans(race, order);
            if (order.Count != SyntheticRace.AthleteCount) { throw new InvalidOperationException($"{order.Count} racers were drawn."); }
        });
        video.Step("timing", () =>
        {
            Open("Timing", 1, "timing", null);
            video.Wait(() => app.TryByName("SIMULATION · no physical device") is not null, "timing open", 20);
            events = office.RunEvents(1, order, run1);
            video.Click(t.Toggle("START"), "on");
            video.Click(t.Toggle("I1"));
            video.Click(t.Toggle("FINISH"));
            video.Fire(() => Through(1, "start"), "start");
            var course = app.ById("RunningGrid").BoundingRectangle;
            video.Move(new(course.Left + 200, course.Top + 120));
            video.Fire(() => Through(1, "intermediate"), "inter");
            video.Fire(() => Through(2, "start"), "next");
            video.Fire(() => Through(1, "finish"), "finish");
            Thread.Sleep(500);
            video.Hover(t.Row("RankingGrid", order[0].Bib));
            var net = t.Header("RankingGrid", "RUN 1");
            video.Move(new(net.Left + 50, net.Bottom + 14), "net");
        });
        var target = SyntheticRace.AthleteCount;
        video.Step("fast", () =>
        {
            video.Fire(() => { while (events[next] is not (SyntheticRace.AthleteCount, "start", _)) { events[next++].Act(); } }, "go");
            video.Fire(() => { }, "done");
        });
        video.Step("missing", () =>
        {
            video.Camera(new System.Drawing.Rectangle(0, 72, 1920, 470), 0);
            video.Fire(() => Through(target, "start"), "start");
            Through(target, "intermediate");
            video.Fire(() => Through(target, "finish"), "miss");
            Thread.Sleep(900);
            video.Hover(t.Row("RunningGrid", order[^1].Bib));
            // The warning comes some seconds later and moves the panels down, so nothing is clicked before it.
            video.Wait(() => app.TryByName("B only finish: A signal missing (B only)") is not null, "B Clock warning", 20);
            Thread.Sleep(500);
        });
        AutomationElement dialog = null!;
        AutomationElement Competitor() => app.Retry(() => dialog.FindAllDescendants(app.By.ByControlType(ControlType.Edit)).FirstOrDefault(x => x.BoundingRectangle.Width > 0));
        void Choose(int bib)
        {
            Competitor().Focus();
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            video.Type(bib.ToString(CultureInfo.InvariantCulture));
            Keyboard.Type(VirtualKeyShort.RETURN);
            Thread.Sleep(500);
        }
        video.Step("eet", () =>
        {
            video.Overview();
            // Along the panel heading: a tooltip of the timestamps on the way would open over the button and take the click.
            var edit = app.ById("EditClassificationToggle");
            video.Move(new(edit.BoundingRectangle.Left - 560, edit.BoundingRectangle.Top + edit.BoundingRectangle.Height / 2));
            Thread.Sleep(700);
            video.Click(edit, "edit");
            AutomationElement? Dialog() => app.Window.FindFirstDescendant(app.By.ByName("Edit result").And(app.By.ByControlType(ControlType.Window)));
            Thread.Sleep(900);
            if (Dialog() is null) { video.Click(edit); }
            dialog = app.Retry(Dialog);
            // Sized so that the whole calculation is in one picture, clear of the taskbar at the bottom edge.
            LiveTutorialTests.Place(dialog, 330, 70, 1260, 830);
            Thread.Sleep(500);
            video.Camera(dialog.BoundingRectangle, 20);
            Choose(order[^1].Bib);
            video.Click(app.ById("TimingResultEetTab", dialog), "eet");
            Thread.Sleep(500);
            office.Select(app.ById("EetPositionChoice", dialog), "Finish");
            var references = app.ById("EetReferenceGrid", dialog);
            video.Wait(() => references.FindAllDescendants(app.By.ByControlType(ControlType.DataItem)).Length > 4, "references listed", 20);
            video.Hover(references, "refs");
            video.Hover(app.ById("EetAverageText", dialog), "avg");
            video.Hover(app.ById("EetResultText", dialog), "eetv");
            video.Click(app.ById("EetReplacementReasonChoice", dialog), "why");
            Thread.Sleep(300);
            video.Click(t.Option("Photocell alignment"));
            video.Click(app.ById("SaveEet", dialog), "save");
            Thread.Sleep(900);
        });
        video.Step("dsq", () =>
        {
            var athlete = race.Athletes[SyntheticRace.Run1Dsq].Code;
            video.Click(Competitor(), "bib");
            Choose(order.Single(x => x.Code == athlete).Bib);
            video.Click(app.ById("TimingResultStatusTab", dialog));
            Thread.Sleep(300);
            video.Click(app.ById("TimingClassificationChoice", dialog), "dsq");
            Thread.Sleep(300);
            video.Click(t.Option("DSQ"));
            var gate = office.FieldAfter("STATUS", "GATE (OPTIONAL)", dialog);
            video.Click(gate, "gate");
            video.Type("27");
            video.Click(office.FieldAfter("STATUS", "DSQ REASON / ICR RULE (OPTIONAL)", dialog));
            video.Type("Straddled gate 27");
            video.Click(office.FieldAfter("STATUS", "JUDGE (OPTIONAL)", dialog));
            video.Type("Gate judge 3");
            video.Click(app.ById("SaveTimingClassification", dialog), "save");
            Thread.Sleep(1200);
            app.ById("CloseTimingClassification", dialog).Patterns.Invoke.Pattern.Invoke();
            video.Overview();
        });
        video.Step("second", () =>
        {
            video.Click(app.Button("Prepare Run 2"), "prepare");
            video.Wait(() => app.TryByName("Create start list") is { IsEnabled: true }, "run 2 start list can be created", 30);
            video.Click(app.Button("Create start list"), "create");
            video.Wait(() => app.TryByName("Start list ready") is not null, "run 2 start list saved", 30);
            var time = Header(app, "RUN 1 TIME");
            video.Move(new(time.Left + 40, time.Bottom + 31), "tie");
            var second = SeriesFileEvidence.StartOrder(t.File, 2);
            events = office.RunEvents(2, second, run2);
            next = 0;
            Thread.Sleep(1800);
            Open("Timing", 2, null, null);
            video.Wait(() => app.TryByName("SIMULATION · no physical device") is not null, "timing open", 20);
            foreach (var input in s_inputs) { t.Toggle(input).Patterns.Toggle.Pattern.Toggle(); Thread.Sleep(200); }
        });
        office.QuietStatus = true;
        var place = System.Drawing.Point.Empty;
        video.Step("live", () =>
        {
            video.Fire(() => Through(3, "start"), "timing");
            video.Fire(live.Show, "page");
            place = KioskBrowser.Park(app.Window, new(-6000, 0));
            video.Move(new(960, 120));
            video.Fire(() => { while (next < events.Count) { events[next++].Act(); } }, "go");
            video.Fire(() => { }, "done");
            Thread.Sleep(1000);
        });
        video.Step("results", () =>
        {
            KioskBrowser.Park(app.Window, place);
            live.Hide();
            office.QuietStatus = false;
            app.Maximize();
            video.Click(app.Button("Results"), "results");
            Thread.Sleep(300);
            video.Click(t.MenuItem(t.Competition));
            Thread.Sleep(500);
            CloseMenus(app);
            video.Wait(() => app.Window.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Any(x => x.Name.Contains(" classified · ", StringComparison.Ordinal)), "results open", 30);
            video.Camera(s_upperLeft, 0);
            var total = Header(app, "TOTAL");
            video.Move(new(total.Left + 40, total.Bottom + 29 * 3), "tie");
        });
        video.Step("penalty", () =>
        {
            video.Click(Tab(app, "Penalty"), "penalty");
            Thread.Sleep(500);
            video.Overview();
            video.Hover(Visible(app, "A · BEST 5 IN TOP 10"), "a");
            video.Hover(Visible(app, "B · BEST 5 STARTERS"), "b");
            video.Hover(Visible(app, "C · RACE POINTS"), "c");
            var (calculated, applied) = (Visible(app, "(A + B − C) / 10"), app.ById("AppliedPenaltyText"));
            video.Camera(calculated, applied);
            video.Hover(calculated, "calc");
            video.Hover(applied, "applied");
            // The narration names both figures.
            if (applied.Name != "23.00") { throw new InvalidOperationException("The applied penalty is " + applied.Name); }
            Visible(app, "3.13");
        });
        video.Step("report", () =>
        {
            video.Overview();
            video.Click(app.Button("Timing report"), "report");
            Thread.Sleep(300);
            ChooseCompetition(t);
            video.Wait(() => app.TryByName("Equipment and officials") is not null, "timing report open", 20);
            video.Click(Tab(app, "Times"), "times");
            Thread.Sleep(500);
            // What the timekeeper adds by hand: the synchronization of the clocks before the race, and the hand times.
            foreach (var (field, time) in s_synchronization) { office.FieldAfter("Synchronization", field).Patterns.Value.Pattern.SetValue(time); }
            EnterHandTimes(app);
            var b = Header(app, "SYSTEM B");
            video.Move(new(b.Left + 60, b.Bottom + 60), "sysb");
            video.Click(Tab(app, "Overview"), "overview");
            Thread.Sleep(500);
            var reason = Header(app, "REASON");
            video.Move(new(reason.Left + 60, reason.Bottom + 24), "repl");
            video.Hover(app.Button("Send to FIS"), "send");
        });
        video.Step("pdf", () =>
        {
            video.Click(app.Button("PDF Factory"), "factory");
            Thread.Sleep(400);
            ChooseCompetition(t);
            video.Click(app.Button("Generate All"), "all");
            video.Wait(() => app.Window.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Any(x => x.Name.Contains("report(s) generated", StringComparison.Ordinal)), "PDFs generated", 120);
            ShowDocuments(t);
            video.Fire(documents.Show, "pages");
            video.Move(new(1860, 980));
        });
        video.Step("end", () => { }, gap: 1.2);
    }

    // The hand times of the first and last finisher, some hundredths from System A: the field in the HAND column on the row
    // of each System A field.
    private static void EnterHandTimes(DesktopApp app)
    {
        var texts = app.Window.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Where(x => x.BoundingRectangle.Width > 0).ToArray();
        var edits = app.Window.FindAllDescendants(app.By.ByControlType(ControlType.Edit)).Where(x => x.BoundingRectangle.Width > 0).ToArray();
        AutomationElement[] Column(string header, int run)
        {
            var left = texts.Where(x => x.Name == header).OrderBy(x => x.BoundingRectangle.Left).ElementAt(run).BoundingRectangle;
            return edits.Where(x => x.BoundingRectangle.Top > left.Top && Math.Abs(x.BoundingRectangle.Left - left.Left) < 20).OrderBy(x => x.BoundingRectangle.Top).ToArray();
        }
        for (var run = 0; run < 2; run++)
        {
            var (system, hand) = (Column("SYSTEM A", run), Column("HAND", run));
            if (system.Length != 4 || hand.Length != 4) { throw new InvalidOperationException($"Run {run + 1}: {system.Length} System A and {hand.Length} hand fields were found."); }
            for (var i = 0; i < 4; i++)
            {
                var time = TimeSpan.Parse(system[i].Patterns.Value.Pattern.Value.Value, CultureInfo.InvariantCulture) + TimeSpan.FromMilliseconds(40 + 30 * ((i + run) % 4));
                hand[i].Patterns.Value.Pattern.SetValue(time.ToString(@"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture));
            }
        }
    }

    // The narration follows the first racers past every point, so a racer planned to fail must not start first or second.
    // The whole race of that racer is exchanged with a racer outside the ones that count for the penalty.
    private static (Dictionary<string, SyntheticRun> Run1, Dictionary<string, SyntheticRun> Run2) Plans(SyntheticRace race, IReadOnlyList<(int Position, int Bib, string Code)> order)
    {
        var (run1, run2) = (new Dictionary<string, SyntheticRun>(FullRaceWindowTests.WindowPlan(race.Run1)), new Dictionary<string, SyntheticRun>(FullRaceWindowTests.WindowPlan(race.Run2)));
        var first = order.Where(x => x.Position <= 2).Select(x => x.Code).ToArray();
        if (first.FirstOrDefault(x => run1[x].Outcome != RunOutcome.Finished) is { } failing)
        {
            var other = s_exchange.Select(i => race.Athletes[i].Code).First(x => !first.Contains(x));
            (run1[failing], run1[other]) = (run1[other], run1[failing]);
            run2.Remove(other, out var second);
            run2[failing] = second!;
        }
        var last = order[^1].Code;
        run1[last] = run1[last] with { MissingFinish = true };
        return (run1, run2);
    }

    // A page that waits behind the application and shows the first pages of three documents when they exist.
    private static string DocumentsPage(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Documents")).FullName;
        var page = Path.Combine(folder, "documents.html");
        File.WriteAllText(page, $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><title>{{ReportsTitle}}</title><style>
            body { margin: 0; height: 1032px; display: flex; justify-content: center; align-items: center; gap: 44px; background: linear-gradient(135deg, #14234A, #1E3A8A); overflow: hidden; }
            img { height: 830px; background: white; box-shadow: 0 18px 50px rgba(0,0,0,.45); opacity: 0; transition: opacity .3s; }
            img.ready { opacity: 1; }</style></head><body>
            {{string.Concat(s_reports.Select(x => $"<img data-file=\"{x}.png\" alt=\"\">"))}}
            <script>
            for (const image of document.images) {
              image.onload = () => image.classList.add('ready');
              const timer = setInterval(() => image.classList.contains('ready') ? clearInterval(timer) : image.src = image.dataset.file + '?' + Date.now(), 400);
            }</script></body></html>
            """);
        return new Uri(page).AbsoluteUri;
    }

    private static void ShowDocuments(TimingTutorial t)
    {
        var folder = Path.Combine(t.App.Root, "Documents");
        var script = Path.Combine(DesktopApp.RepositoryRoot(), "scripts", "demo-video", "Render-PdfPage.ps1");
        Parallel.ForEach(s_reports, report =>
        {
            var pdf = Directory.GetFiles(Path.GetDirectoryName(t.File)!, $"*_{report}.pdf", SearchOption.AllDirectories).Single();
            var png = Path.Combine(folder, report + ".tmp");
            using var render = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Pdf \"{pdf}\" -Png \"{png}\" -Width 1180")
            { UseShellExecute = false, CreateNoWindow = true })!;
            if (!render.WaitForExit(60000) || render.ExitCode != 0) { throw new InvalidOperationException("Rendering failed: " + pdf); }
            File.Move(png, Path.Combine(folder, report + ".png"));
        });
        Thread.Sleep(1500);
    }
}
