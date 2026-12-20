using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using OpenSkiTime.Timing;
using UglyToad.PdfPig;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ForerunnerTimesTests
{
    private static readonly TimingForerunner s_a = new("A", "Ada", "Synthrunner", "FIN");
    private static readonly TimingForerunner s_b = new("B", "", "", "FIN");

    [Fact]
    public async Task TheSheetHoldsTheForerunnersOfEveryRunWhileTheSecondRunIsTimed()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-forerunner-times", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var first = await TimingStorageTests.SeedAsync(workspace, Path.Combine(root, "synthetic.ost"), 2);
            var competition = first.Plan.CompetitionId;
            var timing = workspace.Timing!;
            Task<ForerunnerTimesSheet> ReadAsync() => ForerunnerTimesSheet.ReadAsync(workspace, competition, new AlgeDecoderFactory(), TimingRulesTests.At);
            var options = new CaptureOptions("Simulator", "Test", TimingRulesTests.Date, Simulation: true);

            await timing.SelectRunAsync(first.Id);
            await ForerunnerTimingTests.SaveForerunnersAsync(workspace, first, s_a, s_b);
            await timing.SetForerunnersAsync(first.Id, [s_a, s_b]);
            Assert.False((await ReadAsync()).HasTimes);
            await timing.FollowStartOrderAsync(true);
            var source = new SimulatorTimingSource();
            await timing.StartAsync(source, options, "Test operator");
            await ForerunnerTimingTests.PulseAsync(timing, source, 0, 0);
            await ForerunnerTimingTests.PulseAsync(timing, source, 1, 45);
            await timing.StopAsync();
            await timing.CorrectStatusesAsync([s_b.Key], TimingStatus.DNS, "Test operator", "Did not run");
            foreach (var entry in first.Plan.Entries)
            { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 7000 + entry.Bib), "Test operator", "Synthetic time"); }
            // Run 2 has no start list yet: its forerunners are listed already.
            await ForerunnerTimingTests.SaveForerunnersAsync(workspace, first with { Plan = first.Plan with { RunNumber = 2 } }, s_b);
            Assert.Equal([("A", "0:45.00"), ("B", "DNS"), ("B", "Not started")], (await ReadAsync()).Runs.SelectMany(x => x.Rows).Select(x => (x.Letter, x.Time)));
            var started = (await workspace.ReadStartListsAsync(competition)).Revisions.Single(x => x.Id == first.Id);
            var second = (await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(started, timing.Snapshot!.ToRunFinishes()),
                (await workspace.ReadAsync()).Revision, "Operator", "Run 2", TimingRulesTests.At,
                TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);

            await timing.SelectRunAsync(second.Id);
            await ForerunnerTimingTests.SaveForerunnersAsync(workspace, second, s_a, s_b);
            await timing.SetForerunnersAsync(second.Id, [s_a, s_b]);
            await timing.FollowStartOrderAsync(true);
            source = new SimulatorTimingSource();
            await timing.StartAsync(source, options, "Test operator");
            await ForerunnerTimingTests.PulseAsync(timing, source, 0, 600);
            await ForerunnerTimingTests.PulseAsync(timing, source, 1, 662);
            await ForerunnerTimingTests.PulseAsync(timing, source, 0, 700);
            var before = (timing.Snapshot, timing.ArmedStart, timing.ArmedFinish, (await workspace.ReadAsync()).Revision);

            var sheet = await ReadAsync();
            Assert.Equal(["Run 1", "Run 2"], sheet.Runs.Select(x => x.Title));
            Assert.Equal([("A", "Synthrunner", "0:45.00"), ("B", "", "DNS")], sheet.Runs[0].Rows.Select(x => (x.Letter, x.Surname, x.Time)));
            Assert.Equal([("A", "Synthrunner", "1:02.00"), ("B", "", "On course")], sheet.Runs[1].Rows.Select(x => (x.Letter, x.Surname, x.Time)));
            // Reading changes neither the series nor the running capture.
            Assert.Equal(before, (timing.Snapshot, timing.ArmedStart, timing.ArmedFinish, (await workspace.ReadAsync()).Revision));
            Assert.True(timing.IsActive);
            await timing.StopAsync();

            var text = Text(ForerunnerTimesPdf.Render(sheet));
            Assert.Contains("Forerunner times " + first.Plan.Competition.Name, text, StringComparison.Ordinal);
            Assert.Contains("Run 1 Forerunner Name Time A SYNTHRUNNER Ada 0:45.00 B DNS Run 2 Forerunner Name Time A SYNTHRUNNER Ada 1:02.00 B On course", text, StringComparison.Ordinal);
            Assert.All(first.Plan.Entries, x => Assert.DoesNotContain(x.Entrant.Athlete.Surname, text, StringComparison.OrdinalIgnoreCase));
            if (Environment.GetEnvironmentVariable("OST_PDF_QA_DIRECTORY") is { Length: > 0 } folder)
            { await File.WriteAllBytesAsync(Path.Combine(folder, "forerunner-times.pdf"), ForerunnerTimesPdf.Render(sheet)); }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ARunWithSeparateStartListsNamesTheGenderAndAnEmptyRunIsListed()
    {
        var values = TimingRulesTests.List().Plan.Competition;
        var sheet = new ForerunnerTimesSheet("Synthetic", values, [new(1, Gender.Female, [new("A", "Synthrunner", "Ada", 4512, "")]),
            new(1, Gender.Male, [new("A", "Synthrunner", "Ada", null, "DNF")]), new(2, null, [])], TimingRulesTests.At);
        Assert.True(sheet.HasTimes);
        var text = Text(ForerunnerTimesPdf.Render(sheet));
        Assert.Contains("Run 1 | Women Forerunner Name Time A SYNTHRUNNER Ada 0:45.12 Run 1 | Men Forerunner Name Time A SYNTHRUNNER Ada DNF Run 2 No forerunners.", text, StringComparison.Ordinal);
    }

    // Each read takes the open series: one opened in between could be a copy with the same race and lists.
    [Fact]
    public async Task ASeriesOpenedDuringTheReadDiscardsTheSheet()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-forerunner-times", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            await TimingStorageTests.SeedAsync(workspace, Path.Combine(root, "other.ost"), 1);
            await workspace.CloseAsync();
            var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(root, "synthetic.ost"), 1);
            var timing = workspace.Timing!;
            await timing.SelectRunAsync(list.Id);
            var source = new SimulatorTimingSource();
            await timing.StartAsync(source, new("Simulator", "Test", TimingRulesTests.Date, Simulation: true), "Test operator");
            await ForerunnerTimingTests.PulseAsync(timing, source, 0, 0);
            await timing.StopAsync();
            var switching = new SwitchingDecoderFactory(() => Task.Run(async () =>
            {
                await workspace.CloseAsync();
                await workspace.OpenAsync(Path.Combine(root, "other.ost"));
            }).GetAwaiter().GetResult());
            await Assert.ThrowsAsync<SeriesConflictException>(() => ForerunnerTimesSheet.ReadAsync(workspace, list.Plan.CompetitionId, switching, TimingRulesTests.At));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class SwitchingDecoderFactory(Action onFirstUse) : ITimingDecoderFactory
    {
        private bool _used;
        public ITimingDecoder Create(CaptureSession session, string protocol, string source, string stream)
        {
            if (!_used) { _used = true; onFirstUse(); }
            return new AlgeDecoderFactory().Create(session, protocol, source, stream);
        }
    }

    private static string Text(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return string.Join(" ", document.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
    }
}
