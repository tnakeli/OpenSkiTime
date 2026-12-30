namespace OpenSkiTime.AiControl;

/// <summary>Every command of this version, in the order they are listed.</summary>
public static partial class CommandCatalogue
{
    public const int DefaultPage = 50;
    public const int MaxPage = 200;

    private static readonly CommandParameter s_competition = new("competition", ParameterKind.Text,
        "The race: its short name, FIS codex or ID, as competitions.list shows them.") { Required = true };
    private static readonly CommandParameter s_run = new("run", ParameterKind.WholeNumber, "The run number.") { Required = true, Minimum = 1, Maximum = 99 };
    private static readonly CommandParameter s_revision = new("revision", ParameterKind.WholeNumber, "An earlier revision of the list; the latest when left out.") { Minimum = 1 };
    private static readonly CommandParameter s_bib = new("bib", ParameterKind.WholeNumber, "The bib number.") { Minimum = 1, Maximum = 99999 };
    private static readonly CommandParameter s_list = new("list", ParameterKind.Text,
        "Start list ID from startlists.list. Use it to distinguish two fields with the same run number.");
    private static readonly CommandParameter s_limit = new("limit", ParameterKind.WholeNumber, $"How many rows to return: {DefaultPage} when left out, at most {MaxPage}.") { Minimum = 1, Maximum = MaxPage };
    private static readonly CommandParameter s_cursor = new("cursor", ParameterKind.Text, "\"next\" of the previous page, with the other values unchanged. Refused when the data changed in between: then start again.");

    // Timing is what an operator asks about while it runs, so its reads find the run themselves. The answer names the run.
    private static readonly CommandParameter s_timingCompetition = s_competition with
    {
        Required = false,
        Description = "The race: its short name, FIS codex or ID. Leave out both race and run to read the run that receives times, or else the one open in Timing."
    };
    private static readonly CommandParameter s_timingRun = s_run with { Required = false, Description = "The run number. Needed when the race is given." };

    public static IReadOnlyList<ControlCommand> All { get; } =
    [
        new("app.status", RiskClass.Read, "Tells what is open, what the operator is looking at and whether times are being received.",
            "version, pseudonymised (whether to use aliases), open event and file when visible, viewed and armed runs, published race, timing state, fault indicators, access, pending approvals and editor types."),
        .. Preparation(),
        .. StartLists(),
        .. TimingChanges(),
        .. Results(),
        .. Reports(),
        .. Pdfs(),
        .. LiveChanges(),

        new("series.show", RiskClass.Read, "Shows the open event series.",
            "name, location, organizer, dates, nation, season and the number of races and competitors."),
        new("series.recent", RiskClass.Read, "Lists the event files opened last on this computer.",
            "file paths, the latest first."),

        new("competitions.list", RiskClass.Read, "Lists the races of the event series.",
            "for each race: ID, short name, name, date, discipline, race type, codex, number of runs, entries and the runs that have a start list."),
        new("competitions.show", RiskClass.Read, "Shows the settings of a race.",
            "all race settings: FIS calendar data, technical delegate, course and homologation.", s_competition),
        new("competitions.checklist", RiskClass.Read, "Tells what the setup of a race still lacks.",
            "the setup items of the race with whether each is given, as counted in Race setup, and the saved timing report defaults of this computer.", s_competition),

        new("competitors.find", RiskClass.Read, "Finds competitors by name, code, club or nation. With pseudonymisation use exact app-issued competitor or club aliases.",
            "for each competitor: ID, name, birth year, code, nation, club, gender, category and the races entered.",
            new("text", ParameterKind.Text, "Part of a name, code, club or nation. Everybody when left out."),
            s_competition with { Required = false, Description = "Only those entered in this race: its short name, FIS codex or ID." },
            new("category", ParameterKind.Text, "Only this category."),
            s_limit, s_cursor),
        new("competitors.show", RiskClass.Read, "Shows one competitor.",
            "the competitor's details, category, saved FIS points by discipline, and for each race the entry, imported bib and start list places.",
            new CommandParameter("id", ParameterKind.Text, "ID or Competitor alias from competitors.find. Alternatively give competition, run and bib on a current list."),
            s_competition with { Required = false }, s_run with { Required = false }, s_bib, s_list),
        new("categories.list", RiskClass.Read, "Lists the categories of the event series.",
            "label, birth years, gender, order and the number of competitors."),
        new("points.lists", RiskClass.Read, "Lists the FIS points lists whose points are saved in the event series.",
            "code, name, validity and the number of competitors with points from it."),

        new("startlists.list", RiskClass.Read, "Lists the start lists of a race with their earlier revisions.",
            "for each list: run, revision, when and by whom it was saved and why, starters, and whether it has timing.", s_competition),
        new("startlists.show", RiskClass.Read, "Shows the start list of a run.",
            "place, bib, name, code, nation, club, class, points and draw group of every starter, and the time of the run before.",
            s_competition, s_run, s_revision, s_list, s_limit, s_cursor),
        new("startlists.evidence", RiskClass.Read, "Shows how a start list was made.",
            "the rule version, draw seed, options, points list, start blocks, and every later move, bib change and late entry with its reason.",
            s_competition, s_run, s_revision, s_list),

        new("timing.state", RiskClass.Read, "Tells how a run is going.",
            "counts by status, who starts next, who is on course with the running time, who is expected at the finish, positions on HOLD, input that needs review and the state of the connection.",
            s_timingCompetition, s_timingRun, s_list),
        new("timing.ranking", RiskClass.Read, "Shows the ranking of a run, also while it is going on.",
            "rank, time, difference and intermediates of every competitor by class, and from the second run on the total time and its rank. Unofficial: results.show gives the results of a FIS race.",
            s_timingCompetition, s_timingRun, s_list, new("class", ParameterKind.Text, "Only this class."), s_limit, s_cursor),
        new("timing.competitor", RiskClass.Read, "Explains the time of one competitor.",
            "status, time and how it was made, the timestamps assigned to the bib, unassigned timestamps received while the competitor was on course, and every change by the operator.",
            s_timingCompetition, s_timingRun, s_list, s_bib with { Required = true }),
        new("timing.timestamps", RiskClass.Read, "Lists the timestamps received for a run, the latest first.",
            "for each timestamp: key, exact device time, position, bib, state and where it came from.",
            s_timingCompetition, s_timingRun, s_list,
            new("state", ParameterKind.Choice, "Only these.") { Choices = ["unassigned", "review", "assigned", "ignored"] },
            new("position", ParameterKind.Text, "Only this position: \"start\", \"finish\" or an intermediate such as \"i1\"."),
            s_bib with { Description = "Only those of this bib." }, s_limit, s_cursor),
        new("timing.clocks", RiskClass.Read, "Compares System A with the B clock and the hand clocks of a run.",
            "for each start and finish the times of A, B and the hand clock with their differences, and whether each clock receives times.",
            s_timingCompetition, s_timingRun, s_list, s_limit, s_cursor),

        new("devices.list", RiskClass.Read, "Lists the timing devices set for each task.",
            "for each task (start, finish, intermediates, B clock, hand clocks): device, connection, channel, whether it receives and its last impulse, and the serial ports of this computer. Passwords are never included."),

        new("raceinfo.show", RiskClass.Read, "Shows the race information used in reports and result files.",
            "the jury, and for each run the course setter, course, gates, start time, forerunners and weather.", s_competition),

        new("results.show", RiskClass.Read, "Shows provisional standings during capture and results after the race.",
            "the active run’s provisional ranking, FIS ranks with run times, totals and race points, or Club results by class. Missing runs are listed.",
            s_competition, s_limit, s_cursor),
        new("results.penalty", RiskClass.Read, "Shows how the FIS penalty of a race is calculated.",
            "rule values, the best five at the finish and at the start, sums A, B and C, the calculated and the applied penalty.", s_competition),
        new("results.files", RiskClass.Read, "Lists the FIS result files (XML) saved for a race.",
            "revision, file name, approval, penalty, whether current, and recent FIS submission IDs, modes and outcomes.", s_competition),

        new("report.show", RiskClass.Read, "Shows the draft of the timing report.",
            "header, officials, devices, synchronization and for each run the reported times with the source each was read from.", s_competition),
        new("report.missing", RiskClass.Read, "Tells what the timing report still lacks.",
            "timing blockers, whether the draft or captured evidence needs refreshing, and the fields the FIS file needs.", s_competition),
        new("report.files", RiskClass.Read, "Lists the timing report files (XML) saved for a race.",
            "revision, file name, approval time, operator and the saved submission status and time.", s_competition),

        new("pdf.status", RiskClass.Read, "Lists PDF reports and their status. Multi-run Club races have separate Run 1 and overall results.",
            "for each report: name, file, whether it is generated, outdated or cannot be made and why, and whether it is selected for Live.",
            s_competition with { Required = false, Description = "The race whose reports are listed too: its short name, FIS codex or ID." }),

        new("live.status", RiskClass.Read, "Tells the state of live timing.",
            "published race, channel health, public links, pre-draw entry visibility and radio settings. Use its basis for Live actions."),
        new("announcements.list", RiskClass.Read, "Lists the announcements shown on the live page of a race.",
            "text, when and by whom it was posted.", s_competition),

        new("audit.search", RiskClass.Read, "Searches the history of the event file.",
            "for each record: when, who, from where (Desktop, CLI or MCP), race, run, bib and what happened. audit.show gives the details.",
            new("area", ParameterKind.Choice, "What to search; events when left out.") { Choices = ["events", "raw_timing", "current_state"] },
            s_competition with { Required = false, Description = "Only this race: its short name, FIS codex or ID." },
            s_run with { Required = false, Description = "Only this run." },
            s_bib with { Description = "Only this bib." },
            new("text", ParameterKind.Text, "Only records that contain this text."),
            new("operator", ParameterKind.Text, "Only changes by this operator."),
            new("changed_by", ParameterKind.Choice, "Only changes asked for from here.") { Choices = ["desktop", "cli", "mcp", "system"] },
            new("from", ParameterKind.DateTime, "Only from this moment on, such as 2027-01-16T09:00:00+02:00."),
            new("until", ParameterKind.DateTime, "Only before this moment."),
            s_limit, s_cursor),
        new("audit.show", RiskClass.Read, "Shows one record of the history in full.",
            "saved fields, old and new values and related records. Raw bytes, attachments, XML and connection settings stay in the application.",
            new CommandParameter("record", ParameterKind.Text, "\"record\" of a row from audit.search.") { Required = true }),
    ];

    private static readonly Dictionary<string, ControlCommand> s_byName = All.ToDictionary(x => x.Name, StringComparer.Ordinal);

    public static ControlCommand? Find(string name) => s_byName.GetValueOrDefault(name);
}
