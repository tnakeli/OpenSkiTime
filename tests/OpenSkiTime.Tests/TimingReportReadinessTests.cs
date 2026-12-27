using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class TimingReportReadinessTests
{
    private static readonly long Noon = TimeSpan.FromHours(12).Ticks;
    private const string Headline = "Resolve all A timing and classifications before approving the report.";

    private static TimingResult Result(int position, int bib, TimingStatus status, params TimingSplit[] splits)
        => new(new StartListEntry(position, bib, new DrawEntrant(Guid.NewGuid(), new CompetitorValues("SECRETSURNAME", "Hidden", 2000, null, "FIN", null, Gender.Male), null), ""),
            status, null, null, null, null, "") { Splits = splits };

    private static ObservationReview Review(string key, string state, int? channel, long? ticks, int precision = 7,
        ObservationKind kind = ObservationKind.Impulse, int? physical = null)
        => new(new TimingObservation(key, Guid.Empty, 1, "device", key, kind, channel, ticks, precision, null, false, "clock", "RAW-PAYLOAD operator=Jane Doe") { PhysicalChannel = physical },
            null, false, null, state);

    private static TimingSnapshot Snapshot(IReadOnlyList<TimingResult> results, params ObservationReview[] observations)
        => new(Guid.Empty, 0, results, observations, []);

    [Fact]
    public void CompleteRunWithoutUnresolvedObservationsIsReady()
    {
        var snapshot = Snapshot([Result(1, 5, TimingStatus.Finished), Result(2, 6, TimingStatus.DNS)],
            Review("a", "Assigned", 0, Noon), Review("b", "Ignored", 1, Noon), Review("c", "Duplicate", 1, Noon));
        var readiness = TimingReportReadiness.Evaluate([(1, snapshot)]);
        Assert.True(readiness.IsReady);
        Assert.True(snapshot.Complete && snapshot.Unresolved == 0);
        readiness.ThrowIfBlocked();
    }

    [Fact]
    public void IncompleteBibsAreListedPerRunInRunOrderAndWithoutNames()
    {
        var run1 = Snapshot([Result(1, 30, TimingStatus.Ready), Result(2, 12, TimingStatus.Finished), Result(3, 7, TimingStatus.OnCourse), Result(4, 9, TimingStatus.Review)]);
        var run2 = Snapshot([Result(1, 3, TimingStatus.Finished)]);
        var run3 = Snapshot([Result(1, 41, TimingStatus.Ready)]);
        var readiness = TimingReportReadiness.Evaluate([(3, run3), (2, run2), (1, run1)]);
        Assert.Equal([1, 3], readiness.Runs.Select(x => x.Run));
        Assert.Equal([30, 7, 9], readiness.Runs[0].IncompleteBibs);
        Assert.Equal([41], readiness.Runs[1].IncompleteBibs);
        Assert.Equal(Headline + "\nRun 1 · Incomplete bibs (3): 30, 7, 9\nRun 3 · Incomplete bibs (1): 41", readiness.Describe());
        Assert.DoesNotContain("SECRETSURNAME", readiness.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunsWithoutUsableCaptureAreListedWithBlockersOfTheOtherRuns()
    {
        var run1 = Snapshot([Result(1, 5, TimingStatus.Finished)], Review("u", "Review", 0, Noon, kind: ObservationKind.Invalid));
        var readiness = TimingReportReadiness.Evaluate([(1, run1)],
            [(3, TimingReportCaptureIssue.Interrupted, 4), (2, TimingReportCaptureIssue.NotStarted, 0)]);
        Assert.Equal([1, 2, 3], readiness.Runs.Select(x => x.Run));
        Assert.Equal(Headline + "\nRun 1 · Review · Start · 12:00:00.0000000 · Invalid or unreadable device input"
            + "\nRun 2 · No timing capture was started for this run.\nRun 2 · No starters in the start list.", readiness.Describe().Split("\nRun 3")[0]);
        Assert.EndsWith("\nRun 3 · Timing capture was interrupted; resolve it in Timing.", readiness.Describe(), StringComparison.Ordinal);
        Assert.Equal(TimingReportApprovalFailureKind.Blockers, TimingReportApprovalFailure.KindOf(Assert.Throws<DomainValidationException>(readiness.ThrowIfBlocked)));
        Assert.Equal(TimingReportApprovalFailureKind.Other, TimingReportApprovalFailure.KindOf(new DomainValidationException("x")));
    }

    [Fact]
    public void RunWithoutStartersIsReportedAsBlocked()
    {
        var readiness = TimingReportReadiness.Evaluate([(2, Snapshot([]))]);
        var run = Assert.Single(readiness.Runs);
        Assert.True(run.HasNoStarters); Assert.Empty(run.IncompleteBibs);
        Assert.Equal(Headline + "\nRun 2 · No starters in the start list.", readiness.Describe());
    }

    [Fact]
    public void UnassignedImpulsesAreInformationOnlyAndNeverBlock()
    {
        // Test pulses or course-crew passages nobody owns: a complete run is ready without ignoring them.
        var snapshot = Snapshot([Result(1, 1, TimingStatus.Finished)],
            Review("u1", "Unassigned", 1, Noon + 41 * TimeSpan.TicksPerSecond + 2_345_000, precision: 4),
            Review("u2", "Unassigned", 0, Noon + TimeSpan.TicksPerSecond + 2_000_000, precision: 2),
            Review("u3", "Unassigned", 3, Noon, precision: 0));
        Assert.True(TimingReportReadiness.Evaluate([(2, snapshot)]).IsReady);
        // A starter who misses an impulse still blocks as an incomplete bib, and the unassigned impulse is not listed.
        var incomplete = Snapshot([Result(1, 1, TimingStatus.OnCourse)], Review("u", "Unassigned", 1, Noon));
        Assert.Equal(Headline + "\nRun 1 · Incomplete bibs (1): 1", TimingReportReadiness.Evaluate([(1, incomplete)]).Describe());
    }

    [Fact]
    public void ReviewObservationReportsRunChannelAndSourcePrecisionTime()
    {
        var snapshot = Snapshot([Result(1, 1, TimingStatus.Finished)],
            Review("u1", "Review", 1, Noon + 41 * TimeSpan.TicksPerSecond + 2_345_000, precision: 4, kind: ObservationKind.Invalid),
            Review("u2", "Review", 0, Noon + TimeSpan.TicksPerSecond + 2_000_000, precision: 2, kind: ObservationKind.Invalid),
            Review("u3", "Review", 3, Noon, precision: 0, kind: ObservationKind.Invalid));
        var blockers = TimingReportReadiness.Evaluate([(2, snapshot)]).Runs.Single().Observations;
        Assert.Equal(["Run 2 · Review · I2 · 12:00:00 · Invalid or unreadable device input",
            "Run 2 · Review · Start · 12:00:01.20 · Invalid or unreadable device input",
            "Run 2 · Review · Finish · 12:00:41.2345 · Invalid or unreadable device input"], blockers.Select(x => x.Describe()));
        Assert.All(blockers, x => Assert.Equal(TimingReportBlockerKind.Review, x.Kind));
    }

    [Fact]
    public void ReviewObservationsGiveStructuredReasonsWithoutRawPayloadOrNames()
    {
        const string splitKey = "split";
        var snapshot = Snapshot([Result(1, 1, TimingStatus.Finished, new TimingSplit(1, splitKey, null, "Review intermediate impulses / clock continuity"))],
            Review("corr", "Review", 1, Noon + 1, kind: ObservationKind.DeviceCorrection),
            Review("bad", "Review", null, null, kind: ObservationKind.Invalid),
            Review("nochannel", "Review", null, Noon + 2, physical: 6),
            Review("far", "Review", 30, Noon + 3),
            Review("notime", "Review", 1, null),
            Review(splitKey, "Review", 2, Noon + 4));
        var readiness = TimingReportReadiness.Evaluate([(1, snapshot)]);
        Assert.Equal(["Run 1 · Review · Finish · 12:00:00.0000001 · Device changed an impulse already received",
            "Run 1 · Review · Unmapped (C6) · 12:00:00.0000002 · Channel is not mapped to a timing position",
            "Run 1 · Review · Unmapped · 12:00:00.0000003 · Channel is not mapped to a timing position",
            "Run 1 · Review · I1 · 12:00:00.0000004 · Invalid intermediate split",
            "Run 1 · Review · Unmapped · no time · Invalid or unreadable device input",
            "Run 1 · Review · Finish · no time · Input without a usable time"],
            readiness.Runs.Single().Observations.Select(x => x.Describe()));
        var text = readiness.Describe();
        Assert.DoesNotContain("RAW-PAYLOAD", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Jane", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETSURNAME", text, StringComparison.Ordinal);
    }

    [Fact]
    public void MultipleRunsListIncompleteBibsSeparatelyFromObservations()
    {
        var run1 = Snapshot([Result(1, 8, TimingStatus.OnCourse)], Review("x", "Review", 1, Noon, kind: ObservationKind.Invalid));
        var run2 = Snapshot([Result(1, 8, TimingStatus.Finished)], Review("y", "Review", 0, Noon + 1, kind: ObservationKind.Invalid));
        var lines = TimingReportReadiness.Evaluate([(2, run2), (1, run1)]).Describe().Split('\n');
        Assert.Equal([Headline,
            "Run 1 · Incomplete bibs (1): 8",
            "Run 1 · Review · Finish · 12:00:00.0000000 · Invalid or unreadable device input",
            "Run 2 · Review · Start · 12:00:00.0000001 · Invalid or unreadable device input"], lines);
    }

    [Fact]
    public void LongListsAreCompleteDeterministicAndKeepLaterRunsReachable()
    {
        var observations = Enumerable.Range(0, 250).Select(i => Review($"k{i:000}", "Review", 1, Noon + i * TimeSpan.TicksPerSecond, 3, kind: ObservationKind.Invalid)).ToArray();
        var results = new[] { Result(1, 1, TimingStatus.Finished) };
        var run2 = Snapshot([Result(1, 5, TimingStatus.Ready)], []);
        var readiness = TimingReportReadiness.Evaluate([(2, run2), (1, Snapshot(results, observations))]);
        Assert.Equal(250, readiness.Runs[0].Observations.Count);
        var lines = readiness.Describe().Split('\n');
        Assert.Equal(1 + 250 + 1, lines.Length);
        Assert.Equal("Run 1 · Review · Finish · 12:00:00.000 · Invalid or unreadable device input", lines[1]);
        Assert.Equal("Run 1 · Review · Finish · 12:04:09.000 · Invalid or unreadable device input", lines[250]);
        Assert.Equal("Run 2 · Incomplete bibs (1): 5", lines[^1]);
        Assert.DoesNotContain(lines, x => x.Contains("more.", StringComparison.Ordinal));
        Assert.Equal(readiness.Describe(), TimingReportReadiness.Evaluate([(1, Snapshot(results, observations.Reverse().ToArray())), (2, run2)]).Describe());
    }

    [Fact]
    public void ThrowIfBlockedRaisesTheApprovalErrorWithTheExplanation()
    {
        var snapshot = Snapshot([Result(1, 2, TimingStatus.Ready)]);
        var failure = Assert.Throws<DomainValidationException>(() => TimingReportReadiness.Evaluate([(1, snapshot)]).ThrowIfBlocked());
        Assert.Equal(Headline + "\nRun 1 · Incomplete bibs (1): 2", failure.Message);
    }
}
