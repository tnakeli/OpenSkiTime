using System.Globalization;
using System.Xml.Linq;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class FisLateEntryExportsTests
{
    private static readonly DateOnly Date = TimingRulesTests.Date;
    private static readonly DateTimeOffset At = TimingRulesTests.At;
    private const string Operator = "Test operator";

    [Theory]
    [InlineData("1327", 2, 54, 54)]
    [InlineData("1227", 4, 85, 330)]
    [InlineData(null, 4, 85, 330)]
    public async Task RebuiltSecondRunFeedsPenaltyAndApprovedFisXml(string? edition, int position,
        int expectedCalculated, int expectedApplied)
    {
        using var folder = new TestFolder();
        var decoders = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), decoders);
        var first = await CreateRaceAsync(workspace, folder.File("race.ost"), 2, 3);
        var started = await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, Operator, At);
        var originalFinishes = first.Plan.Entries.Select(x => x.Bib == 3
            ? new RunFinish(x.Entrant.CompetitorId, FinishStatus.DNS, null)
            : new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 5000 + 100 * x.Bib)).ToArray();
        var prepared = await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(first, originalFinishes),
            started.SeriesRevision, Operator, "Prepared order", At));
        var oldSecond = Assert.Single(prepared.Revisions, x => x.Plan.RunNumber == 2);
        await RejectAsync(workspace, oldSecond.Id, 1, "current Run 1");
        await workspace.Timing!.SelectRunAsync(first.Id);
        var source = await StartAsync(workspace.Timing);
        await SkiAsync(workspace.Timing, source, 1, 0, 5100);
        var beforeInsertion = await workspace.ReadTimingAsync(first.Id);
        await RejectAsync(workspace, first.Id, 1, "timing");
        var request = Request(first.Id, (await workspace.ReadAsync()).Revision, 8, position, edition);
        if (edition != "1327")
        {
            await Assert.ThrowsAsync<DomainValidationException>(() =>
                workspace.AddLateCompetitorAsync(request with { MissingPointsAcknowledged = false }));
        }
        var added = await workspace.AddLateCompetitorAsync(request);
        var entry = Assert.Single(added.Value.Plan.Changes!).LateEntry!;
        Assert.Equal("Synthetic Jury minute 01", entry.JuryReference);
        Assert.Equal(edition == "1327" ? 10m : (decimal?)null, entry.Entrant.Points);
        Assert.Equal(edition == "1227" ? 10m : (decimal?)null, entry.OtherEditionPoints);
        await workspace.AddLateCompetitorAsync(Request(first.Id, added.Revision, 9, 5));
        await workspace.AddLateCompetitorAsync(Request(first.Id, (await workspace.ReadAsync()).Revision, 10, 6));
        await workspace.AddLateCompetitorAsync(Request(first.Id, (await workspace.ReadAsync()).Revision, 11, 7));
        var afterInsertion = await workspace.ReadTimingAsync(first.Id);
        Assert.Equal(beforeInsertion.Audit, afterInsertion.Audit);
        AssertPacketsEqual(beforeInsertion, afterInsertion);
        var expectedOrder = position == 2 ? new[] { 1, 8, 2, 3, 9, 10, 11 } : [1, 2, 3, 8, 9, 10, 11];
        Assert.Equal(expectedOrder, workspace.Timing.Snapshot!.StartOrder);
        var times = new Dictionary<int, int> { [1] = 5100, [2] = 5200, [8] = 5000, [9] = 5300, [10] = 5400 };
        var slot = 1;
        foreach (var bib in expectedOrder.Skip(1).Where(times.ContainsKey))
        {
            await SkiAsync(workspace.Timing, source, bib, slot++, times[bib]);
        }
        await workspace.Timing.CorrectStatusesAsync([3, 11], TimingStatus.DNS, Operator, "Absent");
        await workspace.Timing.StopAsync();
        var rawFirst = await workspace.ReadTimingAsync(first.Id);
        var firstTiming = TimingReplay.Restore(rawFirst, decoders);
        Assert.True(Assert.Single((await workspace.ReadStartListsAsync(first.Plan.CompetitionId)).Revisions,
            x => x.Id == oldSecond.Id).SourceNeedsRebuild);
        var rebuilt = await workspace.SaveStartListAsync(new(FisStartOrder.SecondRun(rawFirst.List, firstTiming.ToRunFinishes()),
            (await workspace.ReadAsync()).Revision, Operator, "Jury-authorized rebuild", At.AddHours(1), TimingReplay.InputVersion(rawFirst)));
        var second = rebuilt.Revisions.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision)!;
        Assert.False(second.SourceNeedsRebuild);
        Assert.Equal([10, 9, 2, 1, 8], second.Plan.Entries.Select(x => x.Bib));
        await workspace.Timing.SelectRunAsync(second.Id);
        source = await StartAsync(workspace.Timing);
        var activeSecond = await workspace.ReadTimingAsync(second.Id);
        Assert.Null(activeSecond.List.StartedAt);
        Assert.Single(activeSecond.Sessions);
        await RejectAsync(workspace, first.Id, 8, "active timing run");
        slot = 0;
        foreach (var bib in new[] { 10, 9, 2, 1, 8 })
        {
            await SkiAsync(workspace.Timing, source, bib, slot++, times[bib]);
        }
        await workspace.Timing.StopAsync();
        await RejectAsync(workspace, first.Id, 7, "later run has started");
        var rawSecond = await workspace.ReadTimingAsync(second.Id);
        Assert.NotNull(rawSecond.List.StartedAt);
        var race = FisRaceResults.Assemble(rawFirst.List, firstTiming, rawSecond.List, TimingReplay.Restore(rawSecond, decoders));
        Assert.Equal([(8, 1, 10000L), (1, 2, 10200L), (2, 3, 10400L), (9, 4, 10600L), (10, 5, 10800L)],
            race.Rows.Where(x => x.Rank.HasValue).OrderBy(x => x.Rank).Select(x => (x.Entry.Bib, x.Rank!.Value, x.TotalHundredths!.Value)));
        var penalty = FisPenalty.Calculate(Discipline.Slalom, race.PenaltyCompetitors, new(0, 300, 0));
        // Five selected racers contribute to A and B. The four non-winners contribute 146.00 to C.
        Assert.Equal(edition == "1327" ? 343m : 498m, penalty.SumA);
        Assert.Equal(penalty.SumA, penalty.SumB);
        Assert.Equal(expectedCalculated, penalty.Calculated);
        Assert.Equal(expectedApplied, penalty.Applied);
        Assert.Equal(edition != "1327", penalty.DoubleMinimum);
        Assert.Equal(165m, penalty.MaximumPoints);
        Assert.Equal(146m, penalty.SumC);
        Assert.Equal([0m, 14.60m, 29.20m, 43.80m, 58.40m],
            race.Rows.Where(x => x.Rank.HasValue).OrderBy(x => x.Rank).Select(x => penalty.RacePoints[x.Entry.Bib]));
        var listed = edition == "1327" ? 10m : 165m;
        Assert.Equal(new[] { (1, 1m), (2, 2m), (8, listed), (9, 165m), (10, 165m) },
            penalty.BestStarted.Select(x => (x.Competitor.Bib, x.UsedPoints)));
        Assert.Equal(edition == "1327"
                ? new[] { (1, 1m, false), (2, 2m, false), (8, 10m, false), (10, 165m, true), (9, 165m, true) }
                : [(1, 1m, false), (2, 2m, false), (10, 165m, true), (9, 165m, true), (8, 165m, true)],
            penalty.BestClassified.Select(x => (x.Competitor.Bib, x.UsedPoints, x.SubstitutedMaximum)));

        var metadata = new FisXmlDetails("FIS", new("Test", "Delegate", "FIN"), new("Test", "Chief", "FIN"),
            [new(42, 40, "12:00", new("Test", "Setter", "FIN")), new(42, 40, "13:00", new("Test", "Setter", "FIN"))],
            CourseChief: new("Test", "Course", "FIN"));
        var series = await workspace.ReadAsync();
        var xml = FisResultXml.Create(race, series.Values, penalty, metadata);
        var document = Parse(xml);
        Assert.Empty(FisResultXmlSpec.Validate(document, "FIN1234.xml"));
        var ranked = document.Descendants("AL_ranked").ToArray();
        Assert.Equal(["8", "1", "2", "9", "10"], ranked.Select(x => (string?)x.Element("Bib")));
        Assert.Equal(position == 2 ? ["2", "1", "3", "5", "6"] : ["4", "1", "2", "5", "6"],
            ranked.Select(x => (string?)x.Element("Order")));
        Assert.Equal("990008", (string?)ranked[0].Element("Competitor")?.Element("Fiscode"));
        Assert.Equal(["0.00", "14.60", "29.20", "43.80", "58.40"], document.Descendants("Racepoints").Select(x => x.Value));
        Assert.Equal(expectedApplied.ToString("0.00", CultureInfo.InvariantCulture), document.Descendants("Appliedpenalty").Single().Value);
        Assert.Equal(expectedCalculated.ToString("0.00", CultureInfo.InvariantCulture), document.Descendants("Calculatedpenalty").Single().Value);
        var absent = document.Descendants("AL_notranked").ToArray();
        Assert.Equal(["3", "11"], absent.Select(x => (string?)x.Element("Bib")));
        Assert.All(absent, x => Assert.Equal("DNS1", (string?)x.Attribute("Status")));
        Assert.Equal("990011", (string?)absent[1].Element("Competitor")?.Element("Fiscode"));

        var competition = first.Plan.CompetitionId;
        var approved = await workspace.ApproveResultAsync(new(competition, first.Id, second.Id,
            ResultSourceFingerprint.Create(rawFirst, rawSecond), series.Revision, "Test TD", "FIN1234.xml", xml,
            penalty.Calculated, penalty.Applied, RaceInformation.Empty(first.Plan.Competition) with { Category = "FIS" }));
        await RejectAsync(workspace, first.Id, 7, "approved results");
        await ReopenBackupAsync(workspace, folder);
        var reopened = Assert.Single(await workspace.ReadApprovedResultsAsync(competition));
        Assert.Equal(approved.Id, reopened.Id);
        Assert.Equal(xml, reopened.Xml);
        await AssertEvidenceAsync(workspace, rawFirst);
        await AssertEvidenceAsync(workspace, rawSecond);
    }

    [Theory]
    [InlineData(1, 8, 2, 1, false)]
    [InlineData(2, 1, 2, 8, true)]
    [InlineData(3, 1, 8, 1, false)]
    public async Task TimingReportSamplesLateEntryAndPreservesApprovedEvidence(int position, int firstBib,
        int lastBib, int bestBib, bool replacement)
    {
        using var folder = new TestFolder();
        var decoders = new AlgeDecoderFactory();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), decoders);
        var list = await CreateRaceAsync(workspace, folder.File("timing.ost"), 1, 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        var source = await StartAsync(timing);
        var originalBibs = new[] { 1, 2 };
        for (var index = 0; index < position - 1; index++)
        {
            await SkiAsync(timing, source, originalBibs[index], index, 5100 + index * 100);
        }
        var added = await workspace.AddLateCompetitorAsync(Request(list.Id, (await workspace.ReadAsync()).Revision, 8, position));
        await SkiAsync(timing, source, 8, position - 1, 5300);
        for (var index = position - 1; index < originalBibs.Length; index++)
        {
            await SkiAsync(timing, source, originalBibs[index], index + 1, 5100 + index * 100);
        }
        const string replacementReason = "Verified backup net time";
        if (replacement)
        {
            var id = Assert.Single(added.Value.Plan.Entries, x => x.Bib == 8).Entrant.CompetitorId;
            await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: id, Hundredths: 4900), Operator, replacementReason);
        }
        await timing.StopAsync();

        var data = await workspace.ReadTimingAsync(list.Id);
        var projected = TimingReportProjection.FromTiming(data, TimingReplay.Restore(data, decoders));
        Assert.Equal((firstBib, lastBib, bestBib), (projected.First.Bib, projected.Last.Bib, projected.BestBib));
        Assert.Equal(replacement ? 4900 : 5100, projected.BestHundredths);
        Assert.Equal(!replacement, projected.AllResultsA);
        if (replacement)
        {
            Assert.Equal(8, Assert.Single(projected.MissedA).Bib);
            var correction = Assert.Single(data.Audit, x => x.After.Kind == DecisionKind.Time);
            Assert.Equal((Operator, replacementReason, 4900L), (correction.Operator, correction.Reason, correction.After.Hundredths!.Value));
            projected = projected with { MissedA = [new(8, replacementReason, "System B")] };
        }
        else
        {
            Assert.Empty(projected.MissedA);
        }

        var draft = ReportDraft(list.Plan.CompetitionId, data, projected);
        var xml = TimingReportXml.Create(draft, "test");
        var times = Assert.Single(Parse(xml).Descendants("Times"));
        Assert.Equal(firstBib, (int?)times.Element("Bibfirst")?.Attribute("no"));
        Assert.Equal(lastBib, (int?)times.Element("Biblast")?.Attribute("no"));
        Assert.Equal(bestBib, (int?)times.Element("BestA")?.Element("Bib"));
        Assert.Equal(replacement ? "0:49.00" : "0:51.00", (string?)times.Element("BestA")?.Element("Time"));
        Assert.Equal("12:00:00.1234567", times.Element("Bibfirst")!.Elements("Start").First().Value);
        var all = times.Element("Allresults")!;
        Assert.Equal(replacement ? "no" : "yes", (string?)all.Attribute("SystemA"));
        if (replacement)
        {
            var missed = Assert.Single(all.Elements("MissedA"));
            Assert.Equal(("8", replacementReason, "System B"), ((string?)missed.Element("Bib"),
                (string?)missed.Element("Reason"), (string?)missed.Element("Timefrom")));
        }
        else
        {
            Assert.Empty(all.Elements("MissedA"));
        }

        var revision = await workspace.SaveTimingReportAsync(draft, (await workspace.ReadAsync()).Revision, Operator, "Reviewed evidence", At);
        var stored = (await workspace.ReadTimingReportAsync(draft.CompetitionId))!;
        var approved = await workspace.ApproveTimingReportAsync(new(draft.CompetitionId, stored.Revision, revision, Operator, At, "test"));
        await RejectAsync(workspace, list.Id, 4, "approved timing report");
        await ReopenBackupAsync(workspace, folder);
        var reopened = Assert.Single(await workspace.ReadApprovedTimingReportsAsync(draft.CompetitionId));
        Assert.Equal(approved.Id, reopened.Id);
        Assert.Equal(xml, reopened.Xml);
        await AssertEvidenceAsync(workspace, data);
    }

    private static TimingReportDraft ReportDraft(Guid competitionId, TimingReplayData data, TimingReportRun run)
    {
        static TimingReportStamp Backup(TimingReportStamp stamp) => stamp with { SourceReference = "manual" };
        static TimingReportStamp Hand(TimingReportStamp stamp) =>
            new(stamp.Ticks - stamp.Ticks % (TimeSpan.TicksPerSecond / 100), 2, "manual");
        static TimingReportBib Samples(TimingReportBib bib) => bib with
        {
            BStart = Backup(bib.AStart!), BFinish = Backup(bib.AFinish!),
            HandStart = Hand(bib.AStart!), HandFinish = Hand(bib.AFinish!)
        };
        run = run with { First = Samples(run.First), Last = Samples(run.Last) };
        var device = new TimingReportDevice("Synthetic", "Test", "SYNTH-1", "TEST.001");
        return new()
        {
            CompetitionId = competitionId,
            Header = new(2027, "1234", "FIN", "DH", "FIS", "W", "Synthetic", "Test", Date) { TimingLevel = 3 },
            TechnicalDelegate = new("Test", "Delegate", "FIN", Number: "123"),
            Defaults = new()
            {
                TimerA = device, TimerB = device, StartDevice = device, FinishCellsA = device, FinishCellsB = device,
                Timekeeper = new("Test", "Keeper", "FIN", "timer@example.com", "000")
            },
            Sync = new(11 * TimeSpan.TicksPerHour, 4), HandSync = new(11 * TimeSpan.TicksPerHour, 2),
            SyncCheckA = new(11 * TimeSpan.TicksPerHour + TimeSpan.TicksPerMinute, 4),
            SyncCheckB = new(11 * TimeSpan.TicksPerHour + TimeSpan.TicksPerMinute, 4),
            Runs = [run],
            Associations = new[] { run.First, run.Last }.SelectMany(bib => new TimingReportAssociation[]
            {
                new(1, bib.Bib!.Value, 0, TimingReportImageRole.B, bib.BStart!),
                new(1, bib.Bib.Value, 1, TimingReportImageRole.B, bib.BFinish!),
                new(1, bib.Bib.Value, 0, TimingReportImageRole.HandStart, bib.HandStart!),
                new(1, bib.Bib.Value, 1, TimingReportImageRole.HandFinish, bib.HandFinish!)
            }).ToArray(),
            SourceFingerprint = TimingReportProjection.Fingerprint([data]),
            Reviewed = true, CertifyFis = true
        };
    }

    private static async Task<StartListRevision> CreateRaceAsync(SeriesWorkspace workspace, string path, int runs, int count)
    {
        var discipline = runs == 2 ? Discipline.Slalom : Discipline.Downhill;
        var competition = new CompetitionValues("Synthetic race", runs == 2 ? "SL" : "DH", Date, discipline, RaceType.Fis,
            runs, 0, "1234", CourseName: "Test Slope", StartAltitudeMeters: 1000, FinishAltitudeMeters: 800,
            HomologationNumber: "12345/01/26");
        var series = await workspace.CreateAsync(path, new("Synthetic", "Test", "Club", Date, Date, "FIN", "2026-27"), [competition]);
        var competitionId = Assert.Single(series.Competitions).Id;
        var entrants = new List<DrawEntrant>();
        var revision = series.Revision;
        for (var bib = 1; bib <= count; bib++)
        {
            var saved = await workspace.SaveDeskRowAsync(null, Athlete(bib), competitionId, true, null, revision);
            entrants.Add(new(saved.Value.Id, saved.Value.Values, bib));
            revision = saved.Revision;
        }
        var plan = FisStartOrder.FirstRun(competitionId, competition, Gender.Female, entrants,
            new("1327", Date, Date), new(FirstGroup: 1), "late-entry-fixture");
        return Assert.Single((await workspace.SaveStartListAsync(new(plan, revision, Operator, "Initial draw", At))).Revisions);
    }

    private static CompetitorValues Athlete(int bib) => new($"Synthetic{bib}", "Racer", 2001,
        (990000 + bib).ToString(CultureInfo.InvariantCulture), "FIN", "Test", Gender.Female);

    private static AddLateCompetitor Request(Guid list, long revision, int bib, int position, string? edition = null)
        => new(list, revision, null, Athlete(bib), "", bib, position, Operator, "Omitted at draw",
            At.AddMinutes(bib), "Synthetic Jury minute 01", edition != "1327",
            edition is null ? null : new(edition, null, null, 10m, null, null),
            edition is null ? null : new(edition, "Synthetic edition", Date, Date));

    private static async Task RejectAsync(SeriesWorkspace workspace, Guid list, int position, string message)
    {
        var revision = (await workspace.ReadAsync()).Revision;
        var error = await Assert.ThrowsAsync<DomainValidationException>(() =>
            workspace.AddLateCompetitorAsync(Request(list, revision, 99, position)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(revision, (await workspace.ReadAsync()).Revision);
    }

    private static async Task<SimulatorTimingSource> StartAsync(TimingWorkspace timing)
    {
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Synthetic", "Test", Date), Operator);
        return source;
    }

    private static async Task SkiAsync(TimingWorkspace timing, SimulatorTimingSource source, int bib, int slot, int hundredths)
    {
        var start = TimeSpan.FromHours(12).Ticks + slot * 2 * TimeSpan.TicksPerMinute + 1234567;
        await timing.ArmAsync(bib, null);
        await source.PulseAsync(0, start);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.OnCourse);
        await timing.ArmAsync(null, bib);
        await source.PulseAsync(1, start + hundredths * TimeSpan.TicksPerMillisecond * 10 + 91);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.Finished);
    }

    private static XDocument Parse(byte[] xml) => XDocument.Load(new MemoryStream(xml));

    private static async Task ReopenBackupAsync(SeriesWorkspace workspace, TestFolder folder)
    {
        var backup = folder.File("backup.ost");
        await workspace.BackupAsync(backup);
        await workspace.CloseAsync();
        await workspace.OpenAsync(backup);
    }

    private static async Task AssertEvidenceAsync(SeriesWorkspace workspace, TimingReplayData original)
    {
        var reopened = await workspace.ReadTimingAsync(original.List.Id);
        Assert.Equal(original.Audit, reopened.Audit);
        AssertPacketsEqual(original, reopened);
        Assert.Equal(ResultSourceFingerprint.Create(original), ResultSourceFingerprint.Create(reopened));
    }

    private static void AssertPacketsEqual(TimingReplayData original, TimingReplayData reopened)
    {
        Assert.Equal(original.Packets.Count, reopened.Packets.Count);
        foreach (var before in original.Packets)
        {
            var after = Assert.Single(reopened.Packets, x => x.SessionId == before.SessionId && x.Sequence == before.Sequence);
            Assert.Equal(before.Bytes, after.Bytes);
        }
    }

    private sealed class TestFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ost-fis-late-");
        public string File(string name) => Path.Combine(_folder.FullName, name);
        public void Dispose() => _folder.Delete(recursive: true);
    }
}
