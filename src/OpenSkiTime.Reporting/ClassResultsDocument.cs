using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;
using QuestPDF.Fluent;

namespace OpenSkiTime.Reporting;

/// <summary>
/// The results of a Club race in one document: the jury and the course of every run, then every class with its ranked
/// competitors and, below them, those who did not start, did not finish or were disqualified, by run.
/// </summary>
internal static class ClassResultsDocument
{
    // Races with many runs show the total only; the time of every run would not fit the page.
    private const int MaxRunColumns = 4;

    // Both rendering and freshness use exactly this scope. Keep the next start list as evidence for
    // manually entered times. The class result builder reads timing only through the specified run.
    private static PdfReportSource ResultsSource(PdfReportData data)
    {
        var source = data.Source;
        if (data.Descriptor.RunNumber is not { } last || source.Competition is not { } race) { return source; }
        return source with
        {
            Competition = race with { Values = race.Values with { RunCount = last } },
            Information = source.Information is { } info ? info with { Runs = info.Runs.Where(x => x.Number <= last).ToArray() } : null
        };
    }

    public static void Compose(ColumnDescriptor column, PdfReportData data)
    {
        var source = ResultsSource(data);
        var runCount = source.Competition?.Values.RunCount ?? 1;
        var showRuns = data.Descriptor.RunNumber is null && runCount <= MaxRunColumns;
        if (!ClassResultsBuilder.IsComplete(source))
        {
            column.Item().Text(data.Descriptor.RunNumber is 1 ? "PRELIMINARY - Run 1 is not finished."
                : "PRELIMINARY - not every run is finished. Current timing results.").Bold();
        }
        if (source.Information is { } information) { RaceInformationBlock(column, information, runCount <= MaxRunColumns); }
        var groups = ClassResultsBuilder.Build(source);
        if (groups.Count == 0) { column.Item().Text("No results."); }
        var showCode = ShowCode(data, groups);
        foreach (var group in groups)
        {
            ReportComponents.Heading(column, group.Class.Length > 0 ? group.Class : "Other");
            if (group.Classified.Any())
            {
                ReportComponents.Table(column.Item(), Headers(runCount, showRuns, showCode, ranked: true), group.Classified.Select(x => Row(x, showRuns, showCode, ranked: true)),
                    Widths(runCount, showRuns, showCode));
            }
            foreach (var other in group.Others)
            {
                column.Item().PaddingTop(4).Text(Title(other.Key.Outcome, other.Key.Run) + " (" + other.Count().ToString(CultureInfo.InvariantCulture) + ")").SemiBold();
                ReportComponents.Table(column.Item(), Headers(runCount, showRuns, showCode, ranked: false), other.Select(x => Row(x, showRuns, showCode, ranked: false)),
                    Widths(runCount, showRuns, showCode));
            }
        }
        column.Item().PaddingTop(8).Text(Totals(groups));
        // The race date, place and organizer are in the page header too, so the report's content covers them there.
        var series = source.Series.Values;
        column.Item().Text($"{(source.Competition?.Values.Date ?? series.StartDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} / {series.Location} ({series.Nation}) / {series.Organizer}").FontSize(7);
    }

    /// <summary>What the report prints below the page header: the jury, the courses and every class with its rows.</summary>
    public static object Content(PdfReportData data)
    {
        var source = ResultsSource(data);
        var runCount = source.Competition?.Values.RunCount ?? 1;
        var showRuns = data.Descriptor.RunNumber is null && runCount <= MaxRunColumns;
        var information = source.Information;
        var groups = ClassResultsBuilder.Build(source);
        var showCode = ShowCode(data, groups);
        object[][] Cells(IEnumerable<ClassResultRow> rows, bool ranked) => rows.Select(x => Row(x, showRuns, showCode, ranked)).ToArray();
        return new
        {
            Complete = ClassResultsBuilder.IsComplete(source), RunCount = runCount, ShowCode = showCode,
            Jury = information is null ? null : ReportComponents.JuryLines(information),
            Courses = information is null || runCount > MaxRunColumns ? null : CourseRows(information),
            Groups = groups.Select(x => new
            {
                x.Class, Classified = Cells(x.Classified, ranked: true),
                Others = x.Others.Select(o => new { Title = Title(o.Key.Outcome, o.Key.Run), Rows = Cells(o, ranked: false) }).ToArray()
            }).ToArray(),
            Totals = Totals(groups)
        };
    }

    private static bool ShowCode(PdfReportData data, IReadOnlyList<ClassResultGroup> groups)
        => data.ShowCompetitorCodes && groups.SelectMany(x => x.Rows).Any(x => !string.IsNullOrWhiteSpace(x.Athlete.FederationCode));

    private static string Totals(IReadOnlyList<ClassResultGroup> groups)
    {
        var all = groups.SelectMany(x => x.Rows).ToArray();
        var nations = all.Select(x => (x.Athlete.Nation ?? "").Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct().Count();
        return $"Number of competitors {all.Length.ToString(CultureInfo.InvariantCulture)}, number of nations {nations.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string Title(TimingStatus? outcome, int run) => outcome switch
    {
        TimingStatus.DNS => $"Did Not Start - Run {run}",
        TimingStatus.DNF => $"Did Not Finish - Run {run}",
        TimingStatus.DSQ => $"Disqualified - Run {run}",
        TimingStatus.NPS => $"Not Permitted to Start - Run {run}",
        _ => "No result",
    };

    private static string[] Headers(int runCount, bool showRuns, bool showCode, bool ranked)
    {
        var headers = new List<string> { "Rank", "Bib" };
        if (showCode) { headers.Add("ID"); }
        headers.AddRange(["Name", "Year", "Club"]);
        if (showRuns) { for (var run = 1; run <= runCount; run++) { headers.Add("Run " + run); } }
        headers.Add(ranked ? "Time" : "");
        return headers.ToArray();
    }

    private static float[] Widths(int runCount, bool showRuns, bool showCode)
    {
        var widths = new List<float> { 0.5f, 0.5f };
        if (showCode) { widths.Add(1f); }
        widths.AddRange([2.8f, 0.6f, 1.8f]);
        if (showRuns) { for (var run = 1; run <= runCount; run++) { widths.Add(0.9f); } }
        widths.Add(1f);
        return widths.ToArray();
    }

    private static object[] Row(ClassResultRow x, bool showRuns, bool showCode, bool ranked)
    {
        var cells = new List<object> { ranked ? ReportComponents.Number(x.Rank) : "", ReportComponents.Number(x.Bib) };
        if (showCode) { cells.Add(x.Athlete.FederationCode ?? ""); }
        cells.AddRange([new PersonName(x.Athlete.Surname, x.Athlete.FirstName), ReportComponents.Number(x.Athlete.BirthYear), x.Athlete.Club ?? ""]);
        if (showRuns)
        {
            for (var i = 0; i < x.RunTimes.Count; i++)
            { cells.Add(!ranked && i + 1 == x.OutcomeRun && x.Detail.Length > 0 ? x.Detail : x.RunTimes[i]); }
        }
        cells.Add(ranked ? TimingTime.Format(x.TotalHundredths) : !showRuns && x.RunTimes.Count == 1 ? x.Detail : "");
        return cells.ToArray();
    }

    // The jury, then one column per run with the course setter, forerunners, course data, start time and weather.
    private static void RaceInformationBlock(ColumnDescriptor column, RaceInformation information, bool showRuns)
    {
        if (ReportComponents.JuryLines(information).Count > 0)
        {
            column.Item().PaddingTop(4).Text("Competition jury").SemiBold();
            ReportComponents.Jury(column, information);
        }
        if (!showRuns || information.Runs.Count == 0) { return; }
        var rows = CourseRows(information);
        if (rows.Length == 0) { return; }
        column.Item().PaddingTop(6).Text("Courses").SemiBold();
        string[] runHeaders = ["", .. information.Runs.Select(r => "Run " + r.Number.ToString(CultureInfo.InvariantCulture))];
        float[] runWidths = [1.6f, .. information.Runs.Select(_ => 2f)];
        ReportComponents.Table(column.Item(), runHeaders, rows, runWidths);
    }

    private static object[][] CourseRows(RaceInformation information)
    {
        object Person(FisPerson? p) => p is null ? "" : new PersonName(p.LastName, p.FirstName);
        string Meters(int? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) + " m" : "";
        string Count(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        string Degrees(decimal? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) + " °C" : "";
        var rows = new List<object[]>();
        void Add(string label, Func<RaceRunInformation, object> value)
        {
            var cells = information.Runs.Select(value).ToArray();
            if (cells.Any(x => !string.IsNullOrEmpty(x.ToString()))) { rows.Add([label, .. cells]); }
        }
        Add("Course", r => r.Course);
        Add("Course setter", r => Person(r.CourseSetter));
        foreach (var letter in information.Runs.SelectMany(r => r.Forerunners ?? []).Select(f => f.Letter).Distinct())
        {
            Add("Forerunner " + letter, r => Person(r.Forerunners?.FirstOrDefault(f => f.Letter == letter)?.Person));
        }
        Add("Start", r => Meters(r.StartAltitude));
        Add("Finish", r => Meters(r.FinishAltitude));
        Add("Drop", r => Meters(r.Drop));
        Add("Length", r => Meters(r.Length));
        Add("Gates", r => Count(r.Gates));
        Add("Turns", r => Count(r.TurningGates));
        Add("Starting time", r => r.StartTime);
        Add("Conditions", r => r.Weather?.Conditions ?? "");
        Add("Snow", r => r.Weather?.Snow ?? "");
        Add("Air temperature start", r => Degrees(r.Weather?.StartTemperature));
        Add("Air temperature finish", r => Degrees(r.Weather?.FinishTemperature));
        return rows.ToArray();
    }
}
