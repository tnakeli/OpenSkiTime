using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

/// <summary>
/// What may be changed while times are received. Every kind of change is really asked from the event file, and the answer
/// must be the one written here: a change of the table is a change of this test.
/// </summary>
public sealed class CapturePermissionTests
{
    private static readonly Dictionary<RaceChange, CaptureRule> s_rules = new()
    {
        [RaceChange.SeriesDetails] = CaptureRule.WhenIdle,
        [RaceChange.Calendar] = CaptureRule.WhenIdle,
        [RaceChange.CompetitionSettings] = CaptureRule.CapturingWindow,
        [RaceChange.CompetitionRemoval] = CaptureRule.WhenIdle,
        [RaceChange.Competitors] = CaptureRule.WhenIdle,
        [RaceChange.CategoryRules] = CaptureRule.WhenIdle,
        [RaceChange.EntryImport] = CaptureRule.WhenIdle,
        [RaceChange.StartList] = CaptureRule.CapturingWindow,
        [RaceChange.RunStart] = CaptureRule.WhenIdle,
        [RaceChange.LateEntry] = CaptureRule.CapturingWindow,
        [RaceChange.TrainingSetAside] = CaptureRule.WhenIdle,
        [RaceChange.RaceInformation] = CaptureRule.CapturingWindow,
        [RaceChange.TimingDecision] = CaptureRule.CapturingWindow,
        [RaceChange.TimingReport] = CaptureRule.CapturingWindow,
        [RaceChange.ResultApproval] = CaptureRule.WhenIdle,
        [RaceChange.Announcement] = CaptureRule.CapturingWindow,
        [RaceChange.LiveLedger] = CaptureRule.CapturingWindow,
        [RaceChange.CustomPdfContent] = CaptureRule.WhenIdle,
        [RaceChange.PdfSettings] = CaptureRule.Always,
        [RaceChange.SkiAlpProImport] = CaptureRule.WhenIdle
    };

    [Fact]
    public void EveryKindOfChangeHasItsRule()
        => Assert.Equal(s_rules, Enum.GetValues<RaceChange>().ToDictionary(x => x, CapturePermissions.Rule));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEventFileAnswersEveryChangeByItsRuleWhileTimesAreReceived(bool supportingClock)
    {
        var folder = Directory.CreateTempSubdirectory("openskitime-permissions-");
        try
        {
            var path = Path.Combine(folder.FullName, "race.ost");
            StartListRevision list;
            await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore())) { list = await TimingStorageTests.SeedAsync(setup, path, 1); }
            await using var capturing = await new SqliteSeriesFileStore().OpenAsync(path);
            await using var other = await new SqliteSeriesFileStore().OpenAsync(path);

            // Nobody receives times: every change gets past the question in both windows.
            foreach (var change in Enum.GetValues<RaceChange>())
            {
                Assert.True(await MayAsync(capturing, list, change), $"{change} was refused although nobody receives times.");
                Assert.True(await MayAsync(other, list, change), $"{change} was refused although nobody receives times.");
            }

            var options = new CaptureOptions("Test", "Synthetic", TimingRulesTests.Date, Simulation: true);
            var end = supportingClock
                ? await BeginSupportingAsync((IAuxiliaryTimingStore)capturing, list.Id, options)
                : await BeginAsync((ITimingStore)capturing, list.Id, options);
            var answers = new Dictionary<RaceChange, CaptureRule>();
            foreach (var change in Enum.GetValues<RaceChange>())
            {
                answers[change] = (await MayAsync(capturing, list, change), await MayAsync(other, list, change)) switch
                {
                    (false, false) => CaptureRule.WhenIdle,
                    (true, false) => CaptureRule.CapturingWindow,
                    (true, true) => CaptureRule.Always,
                    _ => throw new InvalidOperationException($"{change} is allowed only in the window that does not receive times.")
                };
            }
            Assert.Equal(s_rules, answers);

            await end();
            Assert.True(await MayAsync(other, list, RaceChange.Competitors));
        }
        finally { folder.Delete(true); }
    }

    private static async Task<Func<Task>> BeginAsync(ITimingStore store, Guid listId, CaptureOptions options)
    {
        var session = await store.BeginCaptureAsync(listId, options, "Operator", TimingRulesTests.At);
        return () => store.EndCaptureAsync(session.Id, TimingRulesTests.At);
    }

    private static async Task<Func<Task>> BeginSupportingAsync(IAuxiliaryTimingStore store, Guid listId, CaptureOptions options)
    {
        var session = await store.BeginAuxiliaryCaptureAsync(listId, AuxiliaryTimingRole.B, options, "Operator", TimingRulesTests.At, false);
        return () => store.EndAuxiliaryCaptureAsync(session.Capture.Id, TimingRulesTests.At);
    }

    /// <summary>
    /// Asks for a change that is refused in any case, because it is based on a revision that never was or on something the
    /// file does not hold. What is told apart is the reason: received times, or the change itself.
    /// </summary>
    private static async Task<bool> MayAsync(ISeriesFileSession file, StartListRevision list, RaceChange change)
    {
        var refused = await Record.ExceptionAsync(() => AskAsync(file, list, change));
        if (refused is SeriesFileException && (refused.Message.StartsWith("Timing is receiving.", StringComparison.Ordinal)
            || refused.Message.StartsWith("Another instance is capturing timing", StringComparison.Ordinal)
            || refused.Message.StartsWith("Timing is being captured in this event file.", StringComparison.Ordinal)))
        { return false; }
        // Only the Live ledger and the print settings have nothing in them to refuse: they are saved.
        Assert.True(change switch
        {
            RaceChange.LiveLedger or RaceChange.PdfSettings => refused is null,
            RaceChange.Announcement => refused?.Message.StartsWith("That announcement is no longer active.", StringComparison.Ordinal) == true,
            _ => refused is SeriesConflictException or DomainValidationException
        }, $"{change}: {refused?.ToString() ?? "it was saved"}");
        return true;
    }

    private static Task AskAsync(ISeriesFileSession file, StartListRevision list, RaceChange change)
    {
        const long Never = -1;
        var at = TimingRulesTests.At;
        var race = list.Plan.CompetitionId;
        var athlete = list.Plan.Entries[0].Entrant.Athlete;
        var series = new SeriesValues("Series", "Place", "Club", TimingRulesTests.Date, TimingRulesTests.Date, "FIN", "2026/27");
        return change switch
        {
            RaceChange.SeriesDetails => file.SaveSeriesAsync(series, Never),
            RaceChange.Calendar => file.ApplyCalendarAsync(series, [list.Plan.Competition with
                { Calendar = new(2027, "Place", "FIN", "FIS", "W") }], Never),
            RaceChange.CompetitionSettings => file.SaveCompetitionAsync(race, list.Plan.Competition, Never),
            RaceChange.CompetitionRemoval => file.RemoveCompetitionAsync(race, Never),
            RaceChange.Competitors => file.RemoveCompetitorAsync(Guid.NewGuid(), Never),
            RaceChange.CategoryRules => file.RemoveCategoryRuleAsync(Guid.NewGuid(), Never),
            RaceChange.EntryImport => file.ApplyImportAsync(new(Guid.NewGuid(), Never, "none", [])),
            RaceChange.StartList => file.SaveStartListAsync(new(list.Plan, Never, "Operator", "Test", at)),
            RaceChange.RunStart => file.MarkRunStartedAsync(list.Id, Never, "Operator", at),
            RaceChange.LateEntry => ((ILateEntryStore)file).AddLateCompetitorAsync(
                new(list.Id, Never, null, athlete, "FIS", 99, 99, "Operator", "Test", at, null, true), null),
            RaceChange.TrainingSetAside => ((ITimingStore)file).SetTrainingAsideAsync(list.Id, Never, "Operator", at),
            RaceChange.RaceInformation => ((IRaceInformationStore)file).SaveRaceInformationAsync(race, RaceInformation.Empty(list.Plan.Competition), Never, at),
            RaceChange.TimingDecision => ((ITimingStore)file).AppendTimingAuditBatchAsync(list.Id, Never, [], "Operator", "Test", at),
            RaceChange.TimingReport => ((ITimingReportStore)file).SaveTimingReportSubmissionAsync(new(Guid.NewGuid(), Guid.NewGuid(), "sent", "", at), Never),
            RaceChange.ResultApproval => ((IResultStore)file).ApproveResultAsync(new(race, list.Id, null, "none", Never, "Operator", "results.xml",
                Encoding.UTF8.GetBytes("<Fisresults><AL_race><AL_classified/></AL_race><Appliedpenalty>0.00</Appliedpenalty></Fisresults>"), 0, 0)),
            RaceChange.Announcement => ((IAnnouncementStore)file).ChangeAnnouncementsAsync(race, new(AnnouncementAction.Clear, "Operator", at, Id: 999), default),
            RaceChange.LiveLedger => ((ILiveLedgerStore)file).UpdateLiveLedgerAsync(new(race, Guid.NewGuid(), true, LiveLedgerAction.Read), default),
            RaceChange.CustomPdfContent => ((IPdfFactoryStore)file).ReplaceCustomPdfAsync(Guid.NewGuid(), "new.pdf", Encoding.ASCII.GetBytes("%PDF-1.7\n"), at),
            RaceChange.PdfSettings => ((IPdfFactoryStore)file).SetPdfLiveAsync("start-list", false),
            RaceChange.SkiAlpProImport => ((ISkiAlpProImportStore)file).ApplySkiAlpProImportAsync(new(Guid.NewGuid(), Never, race, false,
                list.Plan.Competition, [new(Guid.NewGuid(), true, athlete, null, true, 1)], null, [], [], "Operator", "Test", at)),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, "Ask for this change here.")
        };
    }
}
