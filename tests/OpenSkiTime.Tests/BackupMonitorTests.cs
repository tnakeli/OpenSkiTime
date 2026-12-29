using OpenSkiTime.Devices;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class BackupMonitorTests
{
    [Fact]
    public void MidnightKeepsTheDayOfAForFinishAndElapsedWithoutLosingAmbiguityOrClockChanges()
    {
        var list = TimingRulesTests.List(1);
        var capture = TimingRulesTests.Session(list);
        var a = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1,
            "0001* C0 23:59:50.0000\r0001* C1 00:00:20.0000\r"));
        var audit = a.Select((x, i) => new TimingAudit(i + 1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, x.Key), new(DecisionKind.Assignment, x.Key, Bib: 1))).ToArray();
        var timed = TimingEngine.Replay(list, a, audit, 0, 1);
        var finish = Assert.Single(new AlgeAsciiDecoder(capture, "B", "2").Feed(TimingRulesTests.Packet(capture, 2,
            "0001* C1 00:00:20.0000\r")));
        Assert.Equal(a[1].DeviceTicks, finish.DeviceTicks + TimeSpan.TicksPerDay);
        var monitor = new BackupMonitor();
        var policy = new BackupComparisonPolicy();
        var at = TimingRulesTests.At;
        monitor.Update(capture.Id, TimingEngine.Replay(list, [], [], 0, 1), [], at, policy);
        monitor.Update(capture.Id, timed, [], at, policy);
        var later = at.AddSeconds(10);
        var onlyFinish = monitor.Update(capture.Id, timed, [finish], later, policy);
        var match = Assert.Single(onlyFinish.Rows, row => row.Position == "Finish");
        Assert.Equal(0L, match.DifferenceTicks);
        Assert.Equal(a[1].DeviceTicks, match.BTicks);
        Assert.Empty(match.Warning);
        var hand = Assert.Single(HandTimingComparison.Compare(timed, [finish], [1]));
        Assert.Equal(HandTimingState.Matched, hand.State);
        Assert.Equal(a[1].DeviceTicks, hand.HandTicks);

        var bStart = a[0] with { Key = "B start", DeviceTicks = a[0].DeviceTicks + 2 * TimeSpan.TicksPerMillisecond, ClockId = finish.ClockId };
        var bFinish = finish with { DeviceTicks = finish.DeviceTicks + 5 * TimeSpan.TicksPerMillisecond };
        var paired = monitor.Update(capture.Id, timed, [bStart, bFinish], later, policy);
        Assert.Empty(paired.Warnings);
        var elapsed = Assert.Single(paired.Rows, row => row.IsElapsed);
        Assert.Equal(30 * TimeSpan.TicksPerSecond, elapsed.ATicks);
        Assert.Equal(30_003 * TimeSpan.TicksPerMillisecond, elapsed.BTicks);
        Assert.Equal(3 * TimeSpan.TicksPerMillisecond, elapsed.DifferenceTicks);

        var otherDay = bFinish with { Key = "Other day", DeviceTicks = bFinish.DeviceTicks + TimeSpan.TicksPerDay };
        var handRows = HandTimingComparison.Compare(timed, [bFinish, otherDay], [1]);
        Assert.Equal(3, handRows.Count);
        Assert.All(handRows, row => Assert.Equal(HandTimingState.Ambiguous, row.State));
        var ambiguous = monitor.Update(capture.Id, timed, [bStart, bFinish, otherDay], later, policy);
        Assert.Contains("ambiguous", Assert.Single(ambiguous.Warnings), StringComparison.Ordinal);
        Assert.Null(Assert.Single(ambiguous.Rows, x => x.Position == "Finish").BTicks);
        var competitor = timed.Observations[1];
        var extra = competitor with { Observation = a[1] with { Key = "Other assigned finish", DeviceTicks = a[1].DeviceTicks + TimeSpan.TicksPerSecond } };
        var contested = monitor.Update(capture.Id, timed with { Observations = [.. timed.Observations, extra] }, [bStart, bFinish], later, policy);
        Assert.Contains("ambiguous", Assert.Single(contested.Warnings), StringComparison.Ordinal);
        Assert.Null(Assert.Single(contested.Rows, x => x.Position == "Finish").BTicks);
        var changed = monitor.Update(capture.Id, timed, [bStart, bFinish with { ClockId = "new clock" }], later, policy);
        Assert.Contains("continuity", Assert.Single(changed.Warnings), StringComparison.Ordinal);
        Assert.Null(Assert.Single(changed.Rows, row => row.IsElapsed).DifferenceTicks);
        Assert.Equal(3000, Assert.Single(timed.Results).Hundredths);
    }

    [Fact]
    public void MissingSignalsUseExplicitGraceIgnorePriorEventsAndRecoverOnLateB()
    {
        var list = TimingRulesTests.List(1); var capture = TimingRulesTests.Session(list);
        var start = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1, "0001* C0 12:00:00.0000\r"));
        var audit = new TimingAudit(1, list.Id, TimingRulesTests.At, "Operator", "Source", new(DecisionKind.Assignment, start[0].Key),
            new(DecisionKind.Assignment, start[0].Key, Bib: 1));
        var empty = TimingEngine.Replay(list, [], [], 0, 1);
        var timed = TimingEngine.Replay(list, start, [audit], 0, 1);
        var monitor = new BackupMonitor(); var session = Guid.NewGuid(); var policy = new BackupComparisonPolicy();
        monitor.Update(session, empty, [], TimingRulesTests.At, policy);
        Assert.Empty(monitor.Update(session, timed, [], TimingRulesTests.At, policy).Warnings);
        Assert.Empty(monitor.Update(session, timed, [], TimingRulesTests.At.AddSeconds(4), policy).Warnings);
        Assert.Single(monitor.Update(session, timed, [], TimingRulesTests.At.AddSeconds(5), policy).Warnings);
        var b = start[0] with { Key = "B", DeviceTicks = start[0].DeviceTicks + TimeSpan.TicksPerMillisecond };
        Assert.Empty(monitor.Update(session, timed, [b], TimingRulesTests.At.AddSeconds(6), policy).Warnings);
        Assert.Empty(monitor.Update(null, timed, [], TimingRulesTests.At.AddMinutes(1), policy).Warnings);
        Assert.Empty(monitor.Update(Guid.NewGuid(), timed, [], TimingRulesTests.At.AddMinutes(2), policy).Warnings);
        Assert.Empty(monitor.Update(null, timed, [], TimingRulesTests.At.AddMinutes(3), policy).Rows);
    }

    [Theory]
    // Differences of two independent Timy clocks in a race: starts within about 10 ms, finishes within about 25 ms.
    [InlineData(0, 73, false)]
    [InlineData(0, 89, false)]
    [InlineData(1, -224, false)]
    [InlineData(1, 163, false)]
    [InlineData(0, 501, true)]
    [InlineData(1, 1001, true)]
    public void DefaultWarningsAllowOrdinaryDeviceSpread(int channel, int tenthsOfMillisecond, bool warns)
    {
        var warning = new BackupComparisonPolicy().Warning(channel, tenthsOfMillisecond * TimeSpan.TicksPerMillisecond / 10, TimeSpan.Zero);
        Assert.Equal(warns, warning is not null);
    }

    [Fact]
    public void LargeImpulseAndElapsedDifferencesRemainAfterDisplayExpiresWithoutChangingA()
    {
        var list = TimingRulesTests.List(1); var capture = TimingRulesTests.Session(list);
        var a = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1,
            "0001* C0 12:00:00.0000\r0001* C1 12:01:00.0000\r"));
        var audit = a.Select((x, i) => new TimingAudit(i + 1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, x.Key), new(DecisionKind.Assignment, x.Key, Bib: 1))).ToArray();
        var empty = TimingEngine.Replay(list, [], [], 0, 1);
        var timed = TimingEngine.Replay(list, a, audit, 0, 1);
        var b = a.Select((x, i) => x with { Key = "B" + i, DeviceTicks = x.DeviceTicks + (i == 0 ? 60 : 250) * TimeSpan.TicksPerMillisecond }).ToArray();
        var monitor = new BackupMonitor(); var session = Guid.NewGuid(); var policy = new BackupComparisonPolicy();
        monitor.Update(session, empty, [], TimingRulesTests.At, policy);
        var comparison = monitor.Update(session, timed, b, TimingRulesTests.At, policy);
        Assert.Equal(3, comparison.Warnings.Count);
        Assert.Contains(comparison.Rows, x => x.IsElapsed && x.DifferenceTicks == 190 * TimeSpan.TicksPerMillisecond);
        Assert.Equal(3, monitor.Update(session, timed, b, TimingRulesTests.At.AddSeconds(31), policy).Warnings.Count);
        Assert.Equal(6000, Assert.Single(timed.Results).Hundredths);
    }

    [Fact]
    public void AmbiguousAndInvalidBInputCannotLookLikeVerifiedMatch()
    {
        var list = TimingRulesTests.List(1); var capture = TimingRulesTests.Session(list);
        var a = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1, "0001* C0 12:00:00.0000\r"));
        var timed = TimingEngine.Replay(list, a, [new(1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, a[0].Key), new(DecisionKind.Assignment, a[0].Key, Bib: 1))], 0, 1);
        var monitor = new BackupMonitor(); var session = Guid.NewGuid(); var policy = new BackupComparisonPolicy();
        monitor.Update(session, TimingEngine.Replay(list, [], [], 0, 1), [], TimingRulesTests.At, policy);
        monitor.Update(session, timed, [], TimingRulesTests.At, policy);
        var b = new[] { a[0] with { Key = "B1" }, a[0] with { Key = "B2", DeviceTicks = a[0].DeviceTicks + 1000 } };
        var ambiguous = monitor.Update(session, timed, b, TimingRulesTests.At.AddSeconds(5), policy);
        Assert.Contains("ambiguous", Assert.Single(ambiguous.Warnings), StringComparison.Ordinal);
        Assert.Null(Assert.Single(ambiguous.Rows).BTicks);
        var invalid = monitor.Update(session, timed, [b[0] with { Kind = ObservationKind.Invalid }], TimingRulesTests.At.AddSeconds(6), policy);
        Assert.Contains("missing", Assert.Single(invalid.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void ReconnectedBClockCannotProduceApparentlyValidElapsedComparison()
    {
        var list = TimingRulesTests.List(1); var capture = TimingRulesTests.Session(list);
        var a = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1,
            "0001* C0 12:00:00.0000\r0001* C1 12:01:00.0000\r"));
        var audit = a.Select((x, i) => new TimingAudit(i + 1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, x.Key), new(DecisionKind.Assignment, x.Key, Bib: 1))).ToArray();
        var timed = TimingEngine.Replay(list, a, audit, 0, 1);
        var b = a.Select((x, i) => x with { Key = "B" + i, ClockId = "B-clock-epoch-" + i }).ToArray();
        var monitor = new BackupMonitor(); var session = Guid.NewGuid(); var policy = new BackupComparisonPolicy();
        monitor.Update(session, TimingEngine.Replay(list, [], [], 0, 1), [], TimingRulesTests.At, policy);
        var comparison = monitor.Update(session, timed, b, TimingRulesTests.At, policy);
        var elapsed = Assert.Single(comparison.Rows, x => x.IsElapsed);
        Assert.Null(elapsed.BTicks); Assert.Null(elapsed.DifferenceTicks);
        Assert.Contains("continuity", Assert.Single(comparison.Warnings), StringComparison.Ordinal);
        Assert.Equal(6000, Assert.Single(timed.Results).Hundredths);
        // Ignore B warning applies to the continuity warning too, for exactly these impulses.
        monitor.IgnoreCurrentWarnings();
        var ignored = monitor.Update(session, timed, b, TimingRulesTests.At.AddSeconds(1), policy);
        Assert.Empty(ignored.Warnings);
        Assert.Contains("continuity", Assert.Single(ignored.Rows, x => x.IsElapsed).IgnoredWarning, StringComparison.Ordinal);
        // Another B finish for the same bib (for example a new attempt) is a new pair: its warning shows again.
        var again = b.Select((x, i) => i == 1 ? x with { Key = "B9" } : x).ToArray();
        Assert.Contains("continuity", Assert.Single(monitor.Update(session, timed, again, TimingRulesTests.At.AddSeconds(2), policy).Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void ABImpulseWithoutAnyAImpulseWarnsAfterTheGraceAndIgnoredWarningsStayQuietUntilANewOne()
    {
        var list = TimingRulesTests.List(1); var capture = TimingRulesTests.Session(list);
        var start = new AlgeAsciiDecoder(capture, "A", "1").Feed(TimingRulesTests.Packet(capture, 1, "0001* C0 12:00:00.0000\r"));
        var timed = TimingEngine.Replay(list, start, [new(1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, start[0].Key), new(DecisionKind.Assignment, start[0].Key, Bib: 1))], 0, 1);
        var monitor = new BackupMonitor(); var session = Guid.NewGuid(); var policy = new BackupComparisonPolicy();
        monitor.Update(session, TimingEngine.Replay(list, [], [], 0, 1), [], TimingRulesTests.At, policy);
        // B saw the start and a finish 61 s later; A has no finish impulse at all (assigned or not).
        var bStart = start[0] with { Key = "B0", DeviceTicks = start[0].DeviceTicks + TimeSpan.TicksPerMillisecond };
        var bFinish = start[0] with { Key = "B1", Channel = 1, DeviceTicks = start[0].DeviceTicks + 61 * TimeSpan.TicksPerSecond };
        Assert.Empty(monitor.Update(session, timed, [bStart, bFinish], TimingRulesTests.At, policy).Warnings);
        var late = monitor.Update(session, timed, [bStart, bFinish], TimingRulesTests.At.AddSeconds(5), policy);
        Assert.Equal("B only finish: A signal missing (B only)", Assert.Single(late.Warnings));
        var row = Assert.Single(late.Rows, x => x.Bib == 0);
        Assert.Null(row.ATicks); Assert.Equal(bFinish.DeviceTicks, row.BTicks);
        Assert.Equal(BackupClockHealth.MissingSignal, BackupClockStatus.Evaluate(true, true, null, late).Health);

        // Ignored: no warning and an OK status, the row still listed with what was ignored.
        monitor.IgnoreCurrentWarnings();
        var ignored = monitor.Update(session, timed, [bStart, bFinish], TimingRulesTests.At.AddSeconds(6), policy);
        Assert.Empty(ignored.Warnings);
        Assert.Equal("A signal missing (B only)", Assert.Single(ignored.Rows, x => x.Bib == 0).IgnoredWarning);
        Assert.Equal(BackupClockHealth.Ok, BackupClockStatus.Evaluate(true, true, null, ignored).Health);
        // A new B-only impulse warns again.
        var bAgain = bFinish with { Key = "B2", DeviceTicks = bFinish.DeviceTicks + 30 * TimeSpan.TicksPerSecond };
        monitor.Update(session, timed, [bStart, bFinish, bAgain], TimingRulesTests.At.AddSeconds(7), policy);
        Assert.Single(monitor.Update(session, timed, [bStart, bFinish, bAgain], TimingRulesTests.At.AddSeconds(12), policy).Warnings);
        // An A impulse near the B one (even unassigned, for example a test pulse) is no A miss.
        var aFinish = start[0] with { Key = "A1", Channel = 1, DeviceTicks = bAgain.DeviceTicks };
        var withA = TimingEngine.Replay(list, [start[0], aFinish], [new(1, list.Id, TimingRulesTests.At, "Operator", "Source",
            new(DecisionKind.Assignment, start[0].Key), new(DecisionKind.Assignment, start[0].Key, Bib: 1))], 0, 1);
        Assert.Empty(monitor.Update(session, withA, [bStart, bFinish, bAgain], TimingRulesTests.At.AddSeconds(13), policy).Warnings);
    }
}
