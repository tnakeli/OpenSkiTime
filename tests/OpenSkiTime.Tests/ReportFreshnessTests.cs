using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

/// <summary>A report is outdated exactly when a change shows in it, and Generate All waits for a complete run before its referee report.</summary>
public sealed class ReportFreshnessTests
{
    private static readonly DateOnly s_date = new(2026, 12, 12);
    private static readonly DateTimeOffset s_at = new(2026, 12, 12, 12, 0, 0, TimeSpan.FromHours(2));
    private static CompetitionValues Race => new("Synthetic Slalom", "Levi SL", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
    private static CompetitorValues Racer(int number) => new("RACER" + number, "Synthetic", 2000 + number, "90000" + number, "FIN", "Synthetic club", Gender.Male);
    private static readonly string[] s_entryLists = ["CompetitionEntries", "CompetitionEntriesByCategory", "CompetitionEntriesByNation", "CompetitionEntriesByPoints",
        "EventSeriesEntries", "EventSeriesEntriesByCategory", "EventSeriesEntriesByNation"];

    [Fact]
    public async Task InputThatChangesNoReportOutdatesNone()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        // The first capture makes the timing report available.
        await race.AssertChangesAsync(["TimingReport"], race.CaptureMalformedPacketAsync);
        // More raw input, a correction that repeats the saved time and the season, which no report prints.
        await race.AssertChangesAsync([], race.CaptureMalformedPacketAsync);
        await race.AssertChangesAsync([], async () => { await race.SelectAsync(1); await race.TimeAsync(1, 0, 5100); });
        await race.AssertChangesAsync([], async () =>
        {
            var series = await race.Workspace.ReadAsync();
            await race.Workspace.SaveSeriesAsync(series.Values with { Season = "2027/28" }, series.Revision);
        });
    }

    [Fact]
    public async Task TimingChangesOutdateOnlyTheReportsThatShowThem()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        await race.DrawSecondRunAsync();
        await race.FinishRunAsync(2);
        // The start list of Run 2 prints the gap after Run 1; the referee report lists no times.
        await race.AssertChangesAsync(["ClassResults", "ClassResults 1", "StartList 2"], async () => { await race.SelectAsync(1); await race.TimeAsync(1, 2, 5999); });
        await race.AssertChangesAsync(["ClassResults"], async () => { await race.SelectAsync(2); await race.TimeAsync(2, 2, 6999); });
        await race.AssertChangesAsync(["ClassResults", "RefereeReport 2"], () => race.DisqualifyAsync(2, 1, "Missed gate"));
        // The reason is printed only on the referee's form.
        await race.AssertChangesAsync(["RefereeReport 2"], () => race.DisqualifyAsync(2, 1, "Straddled gate"));
    }

    [Fact]
    public async Task SeriesChangesOutdateOnlyTheReportsThatShowThem()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        // The FIS form of the timing report and the referee report do not name the organizer.
        await race.AssertChangesAsync([.. s_entryLists, "ClassResults", "ClassResults 1", "StartList 1"], async () =>
        {
            var series = await race.Workspace.ReadAsync();
            await race.Workspace.SaveSeriesAsync(series.Values with { Organizer = "Another club" }, series.Revision);
        });
        // The series entries list every competitor of the series; the race's own lists only those entered in it.
        await race.AssertChangesAsync([.. s_entryLists.Where(x => x.StartsWith("EventSeries", StringComparison.Ordinal))], () => race.SaveRacerAsync(8, enter: false));
        await race.AssertChangesAsync(s_entryLists, () => race.SaveRacerAsync(9, enter: true));
        // Course data is printed with the results; the jury's referee signs the referee reports too.
        var information = RaceInformation.Empty(Race);
        information = information with { Runs = information.Runs.Select(x => x with { Gates = 42 }).ToArray() };
        await race.AssertChangesAsync(["ClassResults", "ClassResults 1"], () => race.SaveInformationAsync(information));
        information = information with { Runs = information.Runs.Select(x => x.Number == 2 ? x with { Gates = 48 } : x).ToArray() };
        await race.AssertChangesAsync(["ClassResults"], () => race.SaveInformationAsync(information));
        information = information with
        { Jury = information.Jury.Select(x => x.Function == "Referee" ? x with { Person = new("Test", "REFEREE", "FIN") } : x).ToArray() };
        await race.AssertChangesAsync(["ClassResults", "ClassResults 1", "RefereeReport 1", "RefereeReport 2"], () => race.SaveInformationAsync(information));
    }

    [Fact]
    public async Task ThePrintProfileOutdatesOnlyTheReportsThatUseIt()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        await race.AssertChangesAsync([.. s_entryLists, "ClassResults", "ClassResults 1", "StartList 1"], () => race.Workspace.SavePrintProfileAsync(new(TopMm: 25)));
        // The background's name is shown in the settings only.
        await race.AssertChangesAsync([.. s_entryLists, "ClassResults", "ClassResults 1", "StartList 1"],
            () => race.Workspace.SavePrintProfileAsync(new(TopMm: 25, TemplateName: "a.pdf", TemplatePdf: PdfFactoryTests.BackgroundPdf())));
        var profile = (await race.Workspace.ReadPdfFactoryAsync()).Profile;
        await race.AssertChangesAsync([], () => race.Workspace.SavePrintProfileAsync(profile with { TemplateName = "b.pdf" }));
    }

    [Fact]
    public async Task AGeneratedReportStaysCurrentUntilAChangeShowsInIt()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        var service = new ReportGenerationService(new QuestPdfRenderer());
        var source = await race.SourceAsync();
        Assert.All(await service.GenerateAllAsync(source, r => race.Workspace.SaveGeneratedPdfAsync(r), s_at), x => Assert.True(x.Success, x.Error));
        await race.DrawSecondRunAsync();
        await race.SelectAsync(2);
        await race.TimeAsync(2, 0, 6100);
        source = await race.SourceAsync();
        PdfReportStatus Status(string key) => ReportStatusService.GetStatus(source, ReportCatalog.GetAvailableReports(source).Single(x => Fixture.Key(x) == key));
        Assert.All(s_entryLists.Append("StartList 1").Append("RefereeReport 1"), x => Assert.Equal(PdfReportStatus.Generated, Status(x)));
        Assert.Equal(PdfReportStatus.Outdated, Status("ClassResults"));
        Assert.Equal(PdfReportStatus.Generated, Status("ClassResults 1"));
        var firstReport = source.Settings.Reports.Single(x => x.ReportId.EndsWith("/ClassResults/1", StringComparison.Ordinal));
        var path = Path.Combine(Path.GetDirectoryName(source.FilePath)!, firstReport.FileName);
        var original = await File.ReadAllBytesAsync(path);
        var later = await service.GenerateAllAsync(source, r => race.Workspace.SaveGeneratedPdfAsync(r), s_at.AddHours(1));
        Assert.All(later, x => Assert.True(x.Success, x.Error));
        Assert.DoesNotContain(later, x => x.ReportId == firstReport.ReportId);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        await race.DisqualifyAsync(1, 3, "Missed gate", select: true);
        source = await race.SourceAsync();
        Assert.Equal(PdfReportStatus.Outdated, Status("RefereeReport 1"));
        Assert.Equal(PdfReportStatus.Outdated, Status("ClassResults 1"));
        Assert.Equal(PdfReportStatus.Generated, Status("StartList 1"));
    }

    private static async Task<string> PrintFirstRunAsync(Fixture race)
    {
        var source = await race.SourceAsync();
        var report = ReportCatalog.GetAvailableReports(source).Single(x => x.Type == PdfReportType.ClassResults && x.RunNumber == 1);
        Assert.True(report.CanGenerate, report.UnavailableReason);
        IPdfOutput renderer = new QuestPdfRenderer();
        var (bytes, _) = renderer.Print(source, report, s_at);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        return string.Join(" ", pdf.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
    }

    [Fact]
    public async Task RunOnePdfShowsPartialTimingAndBecomesCompleteBeforeTheNextDraw()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1, except: 1);
        Assert.Contains("PRELIMINARY", await PrintFirstRunAsync(race), StringComparison.Ordinal);
        await race.DisqualifyAsync(1, 5, "Missed gate");
        var complete = await PrintFirstRunAsync(race);
        Assert.DoesNotContain("PRELIMINARY", complete, StringComparison.Ordinal);
        Assert.Contains("Disqualified - Run 1", complete, StringComparison.Ordinal);
        Assert.Contains("Gate 12", complete, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunOnePdfReadsManuallyEnteredResultsFromTheNextStartList()
    {
        await using var race = await Fixture.CreateAsync();
        await race.DrawSecondRunAsync(manual: true);
        var text = await PrintFirstRunAsync(race);
        Assert.DoesNotContain("PRELIMINARY", text, StringComparison.Ordinal);
        Assert.Contains("0:55.01", text, StringComparison.Ordinal);

        // A saved result linked to a different list cannot enable printing or overwrite an earlier PDF.
        var source = await race.SourceAsync();
        var second = source.Runs.Single(x => x.List.Plan.RunNumber == 2);
        var unrelated = second with { List = second.List with { Plan = second.List.Plan with { SourceListId = Guid.Empty } } };
        var stale = source with { Runs = [source.Runs.Single(x => x.List.Plan.RunNumber == 1), unrelated] };
        var report = ReportCatalog.GetAvailableReports(stale).Single(x => x.Type == PdfReportType.ClassResults && x.RunNumber == 1);
        Assert.False(report.CanGenerate);
    }

    [Fact]
    public async Task RunOnePdfPrintsTheCourseSetterAndForerunnersSurnameFirst()
    {
        await using var race = await Fixture.CreateAsync();
        await race.FinishRunAsync(1);
        var information = RaceInformation.Empty(Race);
        await race.SaveInformationAsync(information with
        {
            Runs = information.Runs.Select(x => x with
            {
                CourseSetter = new("Synthetic", x.Number == 1 ? "Setter" : "Later", "FIN"),
                Forerunners = [new("A", new("Test", "Opener", "FIN"))]
            }).ToArray()
        });
        var text = await PrintFirstRunAsync(race);
        Assert.Contains("SETTER Synthetic", text, StringComparison.Ordinal);
        Assert.Contains("OPENER Test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("LATER", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAllMakesARefereeReportOnlyOfACompleteRun()
    {
        await using var race = await Fixture.CreateAsync();
        async Task<string[]> GenerateAllAsync()
        {
            var source = await race.SourceAsync();
            var outcomes = await new ReportGenerationService(new QuestPdfRenderer()).GenerateAllAsync(source, _ => Task.CompletedTask, s_at);
            Assert.All(outcomes, x => Assert.True(x.Success, x.Error));
            var reports = ReportCatalog.GetAvailableReports(source);
            // The referee reports stay available on their own, as a form for handwriting.
            Assert.All(reports.Where(x => x.Type == PdfReportType.RefereeReport), x => Assert.True(x.CanGenerate));
            return outcomes.Select(x => Fixture.Key(reports.Single(r => r.Id == x.ReportId))).Where(x => !s_entryLists.Contains(x)).Order(StringComparer.Ordinal).ToArray();
        }
        Assert.Equal(["StartList 1"], await GenerateAllAsync());
        // One starter still has no result.
        await race.FinishRunAsync(1, except: 1);
        Assert.DoesNotContain("RefereeReport 1", await GenerateAllAsync());
        await race.DisqualifyAsync(1, 5, "Missed gate");
        Assert.Equal(["ClassResults", "ClassResults 1", "RefereeReport 1", "StartList 1"], await GenerateAllAsync());
        await race.DrawSecondRunAsync();
        Assert.Equal(["ClassResults", "ClassResults 1", "RefereeReport 1", "StartList 1", "StartList 2"], await GenerateAllAsync());
        // A connection check before the first start is not Run 2 timing.
        await race.SelectAsync(2);
        await race.Workspace.Timing!.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", s_date), "Operator");
        await race.Workspace.Timing.StopAsync();
        Assert.Contains("ClassResults 1", await GenerateAllAsync());
        await race.FinishRunAsync(2);
        Assert.Equal(["ClassResults", "RefereeReport 1", "RefereeReport 2", "StartList 1", "StartList 2", "TimingReport"], await GenerateAllAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "OpenSkiTime-Freshness-" + Guid.NewGuid().ToString("N"));
        private readonly Dictionary<int, StartListRevision> _lists = [];
        public SeriesWorkspace Workspace { get; } = new(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        private static readonly StartOrderSetup s_blocks = new([new("Open", ["Open"], new(), new(), "freshness")]);
        private Guid _race;

        public static string Key(PdfReportDescriptor x) => x.Type + (x.RunNumber is { } run ? " " + run : "");

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(fixture._folder);
            var series = await fixture.Workspace.CreateAsync(Path.Combine(fixture._folder, "race.ost"),
                new("Synthetic series", "Levi", "Synthetic club", s_date, s_date, "FIN", "2026/27"), [Race]);
            fixture._race = series.Competitions[0].Id;
            var entrants = new List<DrawEntrant>();
            for (var i = 1; i <= 6; i++) { entrants.Add(new(await fixture.SaveRacerAsync(i, enter: true), Racer(i), null, "Open")); }
            var plan = FlexStartOrder.FirstRun(fixture._race, Race, null, entrants, PointsListSource.None, new(), s_blocks);
            await fixture.SaveListAsync(new(plan, (await fixture.Workspace.ReadAsync()).Revision, "Operator", "Synthetic draw", s_at));
            fixture._lists[1] = (await fixture.Workspace.MarkRunStartedAsync(fixture._lists[1].Id, (await fixture.Workspace.ReadAsync()).Revision, "Operator", s_at)).Revisions[0];
            return fixture;
        }

        public Task<PdfReportSource> SourceAsync() => new PdfReportSourceBuilder(new AlgeDecoderFactory()).BuildAsync(Workspace, _race);

        public async Task AssertChangesAsync(string[] expected, Func<Task> change)
        {
            var before = await VersionsAsync();
            await change();
            var after = await VersionsAsync();
            Assert.Equal(expected.Order(StringComparer.Ordinal), after.Where(x => before[x.Key] != x.Value).Select(x => x.Key).Order(StringComparer.Ordinal));
        }

        private async Task<Dictionary<string, string>> VersionsAsync()
        {
            var source = await SourceAsync();
            return ReportCatalog.GetAvailableReports(source).ToDictionary(Key, x => ReportStatusService.VersionFor(source, x));
        }

        public async Task<Guid> SaveRacerAsync(int number, bool enter)
            => (await Workspace.SaveDeskRowAsync(null, Racer(number), _race, enter, null, (await Workspace.ReadAsync()).Revision)).Value.Id;

        public async Task SaveInformationAsync(RaceInformation information)
            => await Workspace.SaveRaceInformationAsync(_race, information, (await Workspace.ReadAsync()).Revision, s_at);

        private async Task SaveListAsync(SaveStartList request)
        {
            var run = request.Plan.RunNumber;
            _lists[run] = (await Workspace.SaveStartListAsync(request)).Revisions.Where(x => x.Plan.RunNumber == run).MaxBy(x => x.Revision)!;
        }

        public async Task DrawSecondRunAsync(bool manual = false)
        {
            var replay = await Workspace.ReadTimingAsync(_lists[1].Id);
            var results = manual ? _lists[1].Plan.Entries.Select(e => new RunFinish(e.Entrant.CompetitorId, FinishStatus.Finished, 5500 + e.Bib)).ToArray()
                : TimingReplay.Restore(replay, new AlgeDecoderFactory()).ToRunFinishes();
            var plan = FlexStartOrder.LaterRun(_lists[1], results, s_blocks);
            await SaveListAsync(new(plan, (await Workspace.ReadAsync()).Revision, "Operator", "Synthetic second run", s_at, manual ? null : TimingReplay.InputVersion(replay)));
        }

        public async Task CaptureMalformedPacketAsync()
        {
            await using var session = await new SqliteSeriesFileStore().OpenAsync(Workspace.FilePath!);
            var store = (ITimingStore)session;
            var capture = await store.BeginCaptureAsync(_lists[1].Id, new("Synthetic", "Test", s_date), "Operator", s_at);
            await store.AppendRawAsync(new(capture.Id, 1, s_at, "alge", "Synthetic", "A", "malformed synthetic input"u8.ToArray()));
            await store.EndCaptureAsync(capture.Id, s_at.AddMinutes(1));
        }

        public Task SelectAsync(int run) => Workspace.Timing!.SelectRunAsync(_lists[run].Id);

        public Task TimeAsync(int run, int index, long hundredths) => Workspace.Timing!.CorrectAsync(
            new(DecisionKind.Time, CompetitorId: _lists[run].Plan.Entries[index].Entrant.CompetitorId, Hundredths: hundredths), "Operator", "Synthetic test time");

        public async Task DisqualifyAsync(int run, int index, string reason, bool select = false)
        {
            if (select) { await SelectAsync(run); }
            await Workspace.Timing!.CorrectAsync(new(DecisionKind.Status, CompetitorId: _lists[run].Plan.Entries[index].Entrant.CompetitorId,
                Status: TimingStatus.DSQ, Disqualification: new(12, reason, "Judge")), "Operator", "Synthetic test status");
        }

        public async Task FinishRunAsync(int run, int except = 0)
        {
            await SelectAsync(run);
            for (var i = 0; i < _lists[run].Plan.Entries.Count - except; i++) { await TimeAsync(run, i, run * 1000 + 4100 + i * 100); }
        }

        public async ValueTask DisposeAsync()
        {
            await Workspace.DisposeAsync();
            Directory.Delete(_folder, recursive: true);
        }
    }
}
