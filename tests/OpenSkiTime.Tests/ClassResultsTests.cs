using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using OpenSkiTime.Timing;
using UglyToad.PdfPig;
using Xunit;

namespace OpenSkiTime.Tests;

// A Club race has no penalty or official FIS results: its results come out per class.
public sealed class ClassResultsTests
{
    private static readonly DateOnly s_date = new(2026, 11, 7);
    private static readonly DateTimeOffset s_at = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ClubRaceResultsAreRankedPerClassAndWrittenToPdf()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-class-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var race = new CompetitionValues("Class race", "CR", s_date, Discipline.GiantSlalom, RaceType.Club, 2, 0);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(Path.Combine(root, "results.ost"), new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, race, series.Revision);
            var competition = series.Competitions[0];
            var revision = (await workspace.SaveCategoryRuleAsync(null, new("N10", 2016, 2016, Gender.Female, 0), series.Revision)).Revision;
            revision = (await workspace.SaveCategoryRuleAsync(null, new("M10", 2016, 2016, Gender.Male, 1), revision)).Revision;
            var entrants = new List<DrawEntrant>();
            for (var i = 0; i < 6; i++)
            {
                var athlete = new CompetitorValues("RESULT" + i, "Racer", 2016, null, "FIN", "Club " + i, i < 3 ? Gender.Female : Gender.Male);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, null, i < 3 ? "N10" : "M10"));
            }
            var blocks = new StartOrderSetup([new("N10", ["N10"], new(), new(), "a"), new("M10", ["M10"], new(), new(), "b")]);
            var plan = FlexStartOrder.FirstRun(competition.Id, race, null, entrants, PointsListSource.None, new(), blocks);
            var desk = await workspace.SaveStartListAsync(new(plan, revision, "Test", "Draw", s_at));
            var first = desk.Revisions.Single();
            desk = await workspace.MarkRunStartedAsync(first.Id, desk.SeriesRevision, "Test", s_at);
            await TimeAsync(workspace, first, bib => 5000 + bib * 10);
            var version = TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id));
            var secondPlan = FlexStartOrder.LaterRun(desk.Revisions.Single(), [], blocks);
            desk = await workspace.SaveStartListAsync(new(secondPlan, desk.SeriesRevision, "Test", "Run 2", s_at, version));
            var second = desk.Revisions.Single(x => x.Plan.RunNumber == 2);
            var builder = new PdfReportSourceBuilder(new AlgeDecoderFactory());
            var beforeRun2 = await builder.BuildAsync(workspace, competition.Id);
            // Run 2 is faster for the higher bibs, but not enough to change the order. In N10 bib 2 does not finish
            // and bib 3 is disqualified at gate 4; with both runs finished the race is complete.
            await TimeAsync(workspace, second, bib => bib is 2 or 3 ? null : 6000 - bib * 5);
            foreach (var (bib, status) in new[] { (2, TimingStatus.DNF), (3, TimingStatus.DSQ) })
            {
                var id = second.Plan.Entries.Single(x => x.Bib == bib).Entrant.CompetitorId;
                await workspace.Timing!.CorrectAsync(new(DecisionKind.Status, CompetitorId: id, Status: status,
                    Disqualification: status == TimingStatus.DSQ ? new DisqualificationDetails(4, "Missed gate", "Judge") : null), "Test", "Classified");
            }

            var source = await builder.BuildAsync(workspace, competition.Id);
            var catalog = ReportCatalog.GetAvailableReports(source);
            // Timing Run 2 outdates the results, but not the start lists or entries, which show no Run 2 timing.
            string Version(PdfReportSource from, PdfReportType type, int? run = null)
                => ReportStatusService.VersionFor(from, ReportCatalog.GetAvailableReports(from).Single(x => x.Type == type && x.RunNumber == run));
            Assert.Equal(Version(beforeRun2, PdfReportType.StartList, 1), Version(source, PdfReportType.StartList, 1));
            Assert.Equal(Version(beforeRun2, PdfReportType.StartList, 2), Version(source, PdfReportType.StartList, 2));
            Assert.Equal(Version(beforeRun2, PdfReportType.CompetitionEntries), Version(source, PdfReportType.CompetitionEntries));
            Assert.NotEqual(Version(beforeRun2, PdfReportType.ClassResults), Version(source, PdfReportType.ClassResults));
            Assert.Equal(Version(beforeRun2, PdfReportType.ClassResults, 1), Version(source, PdfReportType.ClassResults, 1));
            Assert.DoesNotContain(catalog, x => x.Type is PdfReportType.OfficialResults or PdfReportType.PenaltyCalculation);
            var descriptor = catalog.Single(x => x.Type == PdfReportType.ClassResults && x.RunNumber is null);
            Assert.True(descriptor.CanGenerate, descriptor.UnavailableReason);
            Assert.EndsWith("_Results.pdf", descriptor.FileName, StringComparison.Ordinal);
            var firstResults = catalog.Single(x => x.Type == PdfReportType.ClassResults && x.RunNumber == 1);
            Assert.EndsWith("_Results_Run1.pdf", firstResults.FileName, StringComparison.Ordinal);
            Assert.NotEqual(descriptor.Id, firstResults.Id);

            var groups = ClassResultsBuilder.Build(source);
            Assert.Equal(["N10", "M10"], groups.Select(x => x.Class));
            var women = groups[0];
            Assert.Equal([1], women.Classified.Select(x => x.Bib));
            Assert.Equal<int?>([1], women.Classified.Select(x => x.Rank));
            Assert.Equal<long?>([5010L + 5995], women.Classified.Select(x => x.TotalHundredths));
            var others = women.Others.ToArray();
            Assert.Equal([(TimingStatus.DNF, 2), (TimingStatus.DSQ, 2)], others.Select(x => (x.Key.Outcome!.Value, x.Key.Run)));
            Assert.Equal([2], others[0].Select(x => x.Bib));
            Assert.Equal("Gate 4", others[1].Single().Detail);
            var men = groups[1];
            Assert.Equal([4, 5, 6], men.Classified.Select(x => x.Bib).Order());
            Assert.Equal<int?>([1, 2, 3], men.Classified.Select(x => x.Rank));
            Assert.Equal(["+0:00.00", "+0:00.05", "+0:00.10"], men.Classified.Select(x => x.Difference));
            Assert.Empty(men.Others);
            Assert.True(ClassResultsBuilder.IsComplete(source));

            // A Club race also has its timing report as a PDF (it is not sent to FIS).
            var timingReport = catalog.Single(x => x.Type == PdfReportType.TimingReport);
            Assert.True(timingReport.CanGenerate, timingReport.UnavailableReason);
            Assert.True((await new ReportGenerationService(new QuestPdfRenderer()).GenerateAsync(source, timingReport, _ => Task.CompletedTask, s_at)).Success);
            Assert.True(File.Exists(Path.Combine(root, timingReport.RelativePath)));
            var service = new ReportGenerationService(new QuestPdfRenderer());
            Assert.True((await service.GenerateAsync(source, firstResults, _ => Task.CompletedTask, s_at)).Success);
            var firstPath = Path.Combine(root, firstResults.RelativePath);
            var bytes = await File.ReadAllBytesAsync(firstPath);
            Assert.True((await service.GenerateAsync(source, descriptor, _ => Task.CompletedTask, s_at)).Success);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(firstPath));
            using var firstPdf = PdfDocument.Open(firstPath);
            var firstText = string.Join(" ", firstPdf.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
            Assert.Contains("Results - Run 1", firstText, StringComparison.Ordinal);
            Assert.DoesNotContain("PRELIMINARY", firstText, StringComparison.Ordinal);
            Assert.DoesNotContain("Run 2", firstText, StringComparison.Ordinal);
            Assert.DoesNotContain("Did Not Finish", firstText, StringComparison.Ordinal);
            Assert.DoesNotContain("Disqualified", firstText, StringComparison.Ordinal);
            Assert.Contains("0:50.20", firstText, StringComparison.Ordinal);
            Assert.DoesNotContain("1:50.05", firstText, StringComparison.Ordinal);
            using var pdf = PdfDocument.Open(Path.Combine(root, descriptor.RelativePath));
            var text = string.Join(" ", pdf.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
            Assert.DoesNotContain("PRELIMINARY", text, StringComparison.Ordinal);
            Assert.Contains("N10", text, StringComparison.Ordinal);
            Assert.Contains("M10", text, StringComparison.Ordinal);
            Assert.Contains("RESULT0", text, StringComparison.Ordinal);
            Assert.Contains("1:50.05", text, StringComparison.Ordinal);
            Assert.Contains("Did Not Finish - Run 2 (1)", text, StringComparison.Ordinal);
            Assert.Contains("Disqualified - Run 2 (1)", text, StringComparison.Ordinal);
            Assert.Contains("Number of competitors 6", text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task RunOnePdfCombinesTimedAndManuallyEnteredFields()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-class-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var race = new CompetitionValues("Two fields", "TF", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(Path.Combine(root, "fields.ost"), new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"), [race]);
            var competition = series.Competitions.Single();
            var revision = series.Revision;
            var entrants = new List<DrawEntrant>();
            foreach (var gender in new[] { Gender.Female, Gender.Male })
            {
                var athlete = new CompetitorValues("SYNTHETIC", gender.ToString(), 2000, null, "FIN", "Club", gender);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision;
                entrants.Add(new(saved.Value.Id, athlete, null, gender.ToString()));
            }
            var lists = new List<StartListRevision>();
            foreach (var entrant in entrants)
            {
                var gender = entrant.Athlete.Gender;
                var blocks = new StartOrderSetup([new(entrant.Class, [entrant.Class], new(), new(), "field")]);
                var plan = FlexStartOrder.FirstRun(competition.Id, race, gender, [entrant], PointsListSource.None,
                    new(FirstBib: gender == Gender.Female ? 1 : 2), blocks);
                var desk = await workspace.SaveStartListAsync(new(plan, revision, "Operator", "Draw", s_at));
                lists.Add(desk.Revisions.Single(x => x.Plan.Gender == gender));
                revision = desk.SeriesRevision;
            }
            var started = await workspace.MarkRunStartedAsync(lists[0].Id, revision, "Operator", s_at);
            started = await workspace.MarkRunStartedAsync(lists[1].Id, started.SeriesRevision, "Operator", s_at);
            var manual = started.Revisions.Single(x => x.Plan.Gender == Gender.Male);
            var second = FlexStartOrder.LaterRun(manual,
                [new(manual.Plan.Entries.Single().Entrant.CompetitorId, FinishStatus.Finished, 5267)], manual.Plan.Setup!);
            await workspace.SaveStartListAsync(new(second, started.SeriesRevision, "Operator", "Manual Run 1 results", s_at));
            await TimeAsync(workspace, lists[0], _ => 5101);
            var source = await new PdfReportSourceBuilder(new AlgeDecoderFactory()).BuildAsync(workspace, competition.Id);
            var report = ReportCatalog.GetAvailableReports(source).Single(x => x.Type == PdfReportType.ClassResults && x.RunNumber == 1);
            IPdfOutput renderer = new QuestPdfRenderer();
            string Print(PdfReportSource from)
            {
                var (bytes, _) = renderer.Print(from, report, s_at);
                using var pdf = PdfDocument.Open(bytes);
                return string.Join(" ", pdf.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
            }
            var womenDrawn = source with { Runs = source.Runs.Where(x => x.List.Plan.Gender == Gender.Female).ToArray() };
            var womenOnly = womenDrawn with { Desk = source.Desk with
                { Participations = source.Desk.Participations.Where(x => x.CompetitorId == entrants[0].CompetitorId).ToArray() } };
            Assert.DoesNotContain("PRELIMINARY", Print(womenOnly), StringComparison.Ordinal);
            Assert.Contains("PRELIMINARY", Print(womenDrawn), StringComparison.Ordinal);
            Assert.NotEqual(ReportStatusService.VersionFor(womenOnly, report), ReportStatusService.VersionFor(womenDrawn, report));
            var text = Print(source);
            Assert.DoesNotContain("PRELIMINARY", text, StringComparison.Ordinal);
            Assert.DoesNotContain("No result", text, StringComparison.Ordinal);
            Assert.Contains("0:51.01", text, StringComparison.Ordinal);
            Assert.Contains("0:52.67", text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task LaterRunOrderedWithoutResultsIsNotInvalidatedByTheTimingOfTheRunBefore()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-class-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var race = new CompetitionValues("Class race", "CR", s_date, Discipline.GiantSlalom, RaceType.Club, 2, 0);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(Path.Combine(root, "independent.ost"), new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, race, series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            var entrants = new List<DrawEntrant>();
            for (var i = 0; i < 3; i++)
            {
                var athlete = new CompetitorValues("INDEP" + i, "Racer", 2016, null, "FIN", "Club", Gender.Female);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, null, "N10"));
            }
            var blocks = new StartOrderSetup([new("N10", ["N10"], new(), new(), "a")]);
            var plan = FlexStartOrder.FirstRun(competition.Id, race, null, entrants, PointsListSource.None, new(), blocks);
            var desk = await workspace.SaveStartListAsync(new(plan, revision, "Test", "Draw", s_at));
            var first = desk.Revisions.Single();
            desk = await workspace.MarkRunStartedAsync(first.Id, desk.SeriesRevision, "Test", s_at);
            await TimeAsync(workspace, first, bib => bib == 1 ? 5000 : null);
            // Run 2 is ordered by the start order only: it is saved without a timing version although Run 1 is unfinished.
            var secondPlan = FlexStartOrder.LaterRun(desk.Revisions.Single(), [], blocks);
            desk = await workspace.SaveStartListAsync(new(secondPlan, desk.SeriesRevision, "Test", "Run 2", s_at));
            var second = desk.Revisions.Single(x => x.Plan.RunNumber == 2);
            // Run 1 timing changes afterwards; starting Run 2 is still allowed.
            await workspace.Timing!.SelectRunAsync(first.Id);
            await workspace.Timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", s_date), "Test");
            await workspace.Timing.StopAsync();
            await workspace.Timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: first.Plan.Entries[1].Entrant.CompetitorId, Hundredths: 5100), "Test", "Late time");
            desk = await workspace.MarkRunStartedAsync(second.Id, desk.SeriesRevision, "Test", s_at);
            Assert.NotNull(desk.Revisions.Single(x => x.Plan.RunNumber == 2).StartedAt);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task TimeAsync(SeriesWorkspace workspace, StartListRevision list, Func<int, long?> time)
    {
        await workspace.Timing!.SelectRunAsync(list.Id);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", s_date, Simulation: true), "Test");
        await workspace.Timing.StopAsync();
        foreach (var entry in list.Plan.Entries)
        {
            if (time(entry.Bib) is not { } hundredths) { continue; }
            await workspace.Timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: hundredths), "Test", "Synthetic verified time");
        }
    }
}
