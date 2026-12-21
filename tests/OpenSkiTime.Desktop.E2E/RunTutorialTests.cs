using System.Globalization;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static OpenSkiTime.Desktop.E2E.OfficeTutorialTests;

namespace OpenSkiTime.Desktop.E2E;

// Tutorials of a run after its timing (scripts/tutorial-video/tutorials/disqualification.json and second-run.json,
// docs/tutorial-videos.md): a disqualification and its cancellation, and the second run from its start list to the
// results. The fictional race is timed with the training simulator before the recording. Opt-in like TimingTutorialTests.
public sealed class RunTutorialTests
{
    private const string SimulatorConnection = "SIMULATION · no physical device";
    private const int DisqualificationRacers = 8;
    private const int SecondRunRacers = 40;
    // Run times of the disqualification race, in start order: all different, so no tie distracts.
    private static readonly double[] s_shortRace = [52.31, 51.87, 53.04, 52.66, 51.42, 53.58, 52.09, 52.95];
    private static readonly System.Drawing.Rectangle s_upperLeft = new(0, 36, 1080, 607);
    private static readonly (string Input, string Cue)[] s_inputs = [("START", "start"), ("I1", "i1"), ("FINISH", "finish")];

    [DesktopE2EFact]
    public void RecordDisqualification() => TimingTutorial.Record("disqualification",
        // Eight racers, so that the whole Ranking is in view with the disqualified racer at its end.
        t => TimeRun(t.App, s_shortRace, Earlier(20)),
        (t, video) =>
        {
            var app = t.App;
            // Two racers from the middle of the ranking: the first is disqualified and cleared, the second recorded with details.
            var quick = RankedBib(t, 2);
            var detailed = RankedBib(t, 4);
            video.Step("intro", () => video.Overview());
            video.Step("quick", () =>
                video.Drag(t.Name("RankingGrid", quick), TutorialRecorder.Center(app.ById("StatusDropDSQ")), "grab", "drop", 900));
            video.Step("result", () =>
            {
                Thread.Sleep(600);
                video.Overview();
                video.Move(t.Name("RankingGrid", quick), "status");
                Rest(t, video);
            });
            video.Step("clear", () =>
                video.Drag(t.Name("RankingGrid", quick), TutorialRecorder.Center(app.ById("StatusDropClear")), "grab", "drop", 900));
            AutomationElement dialog = null!;
            AutomationElement Competitor() => app.Retry(() => dialog.FindAllDescendants(app.By.ByControlType(ControlType.Edit)).FirstOrDefault(x => x.BoundingRectangle.Width > 0));
            video.Step("edit", () =>
            {
                Thread.Sleep(600);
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
                // Clear of the taskbar at the bottom edge (see the b-clock tutorial).
                LiveTutorialTests.Place(dialog, 330, 70, 1260, 830);
                Thread.Sleep(500);
                video.Camera(dialog.BoundingRectangle, 20);
                video.Click(Competitor(), "bib");
                Competitor().Focus();
                Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
                video.Type(detailed.ToString(CultureInfo.InvariantCulture));
                Keyboard.Type(VirtualKeyShort.RETURN);
                Thread.Sleep(500);
            });
            video.Step("fill", () =>
            {
                video.Click(app.ById("TimingResultStatusTab", dialog), "tab");
                Thread.Sleep(300);
                video.Click(app.ById("TimingClassificationChoice", dialog), "dsq");
                Thread.Sleep(300);
                video.Click(t.Option("DSQ"));
                video.Click(t.Office.FieldAfter("STATUS", "GATE (OPTIONAL)", dialog), "gate");
                video.Type("12");
                video.Click(t.Office.FieldAfter("STATUS", "DSQ REASON / ICR RULE (OPTIONAL)", dialog), "reason");
                video.Type("Straddled gate 12");
                video.Click(t.Office.FieldAfter("STATUS", "JUDGE (OPTIONAL)", dialog), "judge");
                video.Type("Gate judge 2");
                video.Click(app.ById("SaveTimingClassification", dialog), "save");
                Thread.Sleep(1200);
            });
            video.Step("history", () =>
            {
                app.ById("CloseTimingClassification", dialog).Patterns.Invoke.Pattern.Invoke();
                Thread.Sleep(600);
                video.Overview();
                video.Move(t.Name("RankingGrid", detailed), "row");
                Rest(t, video);
            });
            video.Step("end", () => video.Hover(app.Button("Prepare Run 2")), gap: 1.2);
            if (StatusOf(t, detailed) != "DSQ" || StatusOf(t, quick) == "DSQ")
            { throw new InvalidOperationException($"Expected bib {detailed} DSQ and bib {quick} classified again."); }
        }, racers: DisqualificationRacers);

    [DesktopE2EFact]
    public void RecordSecondRun()
    {
        var firstRun = new Dictionary<int, double>();
        TimingTutorial.Record("second-run",
        t =>
        {
            var times = FirstRunTimes();
            for (var i = 0; i < times.Length; i++) { firstRun[t.Bibs[i]] = times[i]; }
            TimeRun(t.App, times, Earlier(40));
            // The two slowest are DNF and DSQ, so the tie for thirtieth place stays among the finishers.
            var slowest = Enumerable.Range(0, times.Length).OrderByDescending(i => times[i]).Take(2).ToArray();
            // The slowest are below the visible Ranking, so each is found with the bib filter, cleared after it.
            t.Office.Classify("RankingGrid", t.Bibs[slowest[0]], "DNF", null);
            t.Office.FilterRanking("");
            t.Office.Classify("RankingGrid", t.Bibs[slowest[1]], "DSQ", null);
            t.Office.FilterRanking("");
        },
        (t, video) =>
        {
            var app = t.App;
            video.Step("intro", () => video.Overview());
            video.Step("prepare", () =>
            {
                video.Click(app.Button("Prepare Run 2"), "prepare");
                video.Wait(() => app.TryByName("Create start list") is { IsEnabled: true }, "run 2 start list can be created", 30);
            });
            video.Step("create", () =>
            {
                video.Click(app.Button("Create start list"), "create");
                video.Wait(() => app.TryByName("Start list ready") is not null, "run 2 start list saved", 30);
            });
            video.Step("rules", () =>
            {
                video.Overview();
                video.Hover(app.ById("DrawReversePicker"), "reverse");
                var time = Header(app, "RUN 1 TIME");
                // The others are at the end of the list: scrolled into view at their word, without moving the pointer.
                video.Move(new(time.Left + 40, time.Bottom + 29 * 12), "others");
                Mouse.Scroll(-15);
                Thread.Sleep(2500);
            });
            video.Step("tie", () =>
            {
                var time = Header(app, "RUN 1 TIME");
                Mouse.Scroll(15);
                Thread.Sleep(300);
                video.Camera(s_upperLeft, 0);
                video.Move(new(time.Left + 40, time.Bottom + 29), "tie");
            });
            var starters = 0;
            video.Step("timing", () =>
            {
                starters = SeriesFileEvidence.StartOrder(t.File, 2).Count;
                video.Camera(s_upperLeft, 0);
                video.Click(app.Button("Timing"), "timing");
                Thread.Sleep(300);
                video.Click(t.MenuItem(t.Competition));
                Thread.Sleep(300);
                video.Click(t.MenuItem("Run 2"), "run");
                Thread.Sleep(600);
                CloseMenus(app);
                video.Wait(() => app.TryByName(SimulatorConnection) is not null, "timing open", 20);
                if (app.TryByName("Test start", ControlType.Button) is not { IsEnabled: true }) { t.Office.ConnectSimulator(); }
                t.Find("Test start", "Test I1", "Test finish");
                foreach (var (input, cue) in s_inputs) { video.Click(t.Toggle(input), cue); }
                TutorialRecorder.Until(TutorialRecorder.Now + 0.6);
                video.Overview();
            });
            video.Step("first", () =>
            {
                // A real slalom run on the PC clock between two words: the composer shows it in fast motion.
                video.Fire(() => t.Pulse("Test start"), "go");
                Thread.Sleep(24700);
                t.Pulse("Test I1");
                Thread.Sleep(26900);
                video.Fire(() => t.Pulse("Test finish"), "fin");
                Thread.Sleep(400);
                var total = t.Header("RankingGrid", "TOTAL");
                video.Move(new(total.Left + 40, total.Bottom + 20), "total");
            });
            video.Step("fast", () =>
            {
                video.Fire(() => TimeRun(app, SecondRunTimes(starters - 1), TimeOnly.FromDateTime(DateTime.Now).Add(TimeSpan.FromMinutes(1))), "rest");
                video.Fire(() => { }, "done");
            });
            video.Step("results", () =>
            {
                video.Click(app.Button("Results"), "results");
                Thread.Sleep(300);
                video.Click(t.MenuItem(t.Competition));
                Thread.Sleep(500);
                CloseMenus(app);
                video.Wait(() => app.Window.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Any(x => x.Name.Contains(" classified · ", StringComparison.Ordinal)), "results open", 30);
                video.Camera(s_upperLeft, 0);
                var total = Header(app, "TOTAL");
                video.Move(new(total.Left + 40, total.Bottom + 29 * 2));
            });
            video.Step("end", () => video.Overview(), gap: 1.2);
            // Two finishers tie for thirtieth place, so the reversed group has 31.
            if (starters != SecondRunRacers - 2) { throw new InvalidOperationException($"Run 2 has {starters} starters, expected {SecondRunRacers - 2}."); }
            var order = SeriesFileEvidence.StartOrder(t.File, 2);
            var tied = FirstRunTimes().OrderBy(x => x).ElementAt(29);
            if (firstRun[order[0].Bib] != tied || firstRun[order[1].Bib] != tied)
            { throw new InvalidOperationException("The two racers tied for thirtieth place do not start first in Run 2."); }
        }, racers: SecondRunRacers);
    }

    // Times a run on typed device times 45 seconds apart, as in a race: every racer starts, passes the intermediate
    // and finishes with the given run time. Typing a time pauses the simulator clock; it follows the PC clock again after.
    private static void TimeRun(DesktopApp app, double[] seconds, TimeOnly firstStart)
    {
        for (var i = 0; i < seconds.Length; i++)
        {
            var start = firstStart.Add(TimeSpan.FromSeconds(45 * i + i * 0.3719 % 1));
            TimingTutorial.Impulse(app, "Test start", start);
            TimingTutorial.Impulse(app, "Test I1", start.Add(TimeSpan.FromSeconds(seconds[i] * 0.48)));
            TimingTutorial.Impulse(app, "Test finish", start.Add(TimeSpan.FromSeconds(seconds[i])));
        }
        Thread.Sleep(1500);
        FollowPcClock(app);
    }

    // A typed time pauses the simulator clock; this lets it follow the PC clock again. Through UI Automation, so the
    // pointer does not move during a recording.
    private static void FollowPcClock(DesktopApp app)
    {
        var clock = app.ById("SimulationClockToggle");
        if (!clock.Name.Contains("Live", StringComparison.Ordinal)) { return; }
        if (clock.Patterns.Toggle.IsSupported) { clock.Patterns.Toggle.Pattern.Toggle(); } else { clock.Patterns.Invoke.Pattern.Invoke(); }
        Thread.Sleep(300);
    }

    // After a second on a row, the pointer moves to the Ranking heading, before the grid's tooltip opens over the rows.
    private static void Rest(TimingTutorial t, TutorialRecorder video)
    {
        Thread.Sleep(1000);
        var heading = t.App.ByName("RANKING").BoundingRectangle;
        video.Move(new(heading.Right + 300, heading.Top + heading.Height / 2));
    }

    private static TimeOnly Earlier(int minutes)
    {
        var now = DateTime.Now.AddMinutes(-minutes);
        return new(now.Hour, now.Minute);
    }

    // Run 1 of the second-run race, in start order: forty different times, except two that tie for thirtieth place.
    private static double[] FirstRunTimes()
    {
        var byRank = Enumerable.Range(0, SecondRunRacers).Select(r => Math.Round(49.80 + 0.17 * r + (r % 3) * 0.02, 2)).ToArray();
        byRank[30] = byRank[29];
        return Enumerable.Range(0, SecondRunRacers).Select(p => byRank[p * 17 % SecondRunRacers]).ToArray();
    }

    // Run 2 after the first racer, in start order.
    private static double[] SecondRunTimes(int count)
        => Enumerable.Range(0, count).Select(i => Math.Round(50.40 + (i * 29 % 37) * 0.13 + (i % 4) * 0.03, 2)).ToArray();

    // The bib in a row of the Ranking (cells: marker, rank, bib, ...), counted from the top.
    private static int RankedBib(TimingTutorial t, int index)
        => int.Parse(t.Rows("RankingGrid")[index].FindAllDescendants(t.App.By.ByAutomationId("CellTextBlock")).ElementAt(2).Name, CultureInfo.InvariantCulture);

    // The run time or status shown for the racer in the Ranking.
    private static string StatusOf(TimingTutorial t, int bib)
        => t.App.Retry(() => t.Texts(t.Row("RankingGrid", bib)).FirstOrDefault(x => x is "DSQ" or "DNF" or "DNS" or "NPS") ?? "finished");
}
