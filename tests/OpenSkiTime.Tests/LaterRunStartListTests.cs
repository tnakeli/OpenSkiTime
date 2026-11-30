using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class LaterRunStartListTests
{
    [Fact]
    public void QueueAndDeviceCheckTrafficDoNotCountAsTiming()
    {
        var list = TimingRulesTests.List();
        var session = TimingRulesTests.Session(list);
        var queue = new TimingDecision(DecisionKind.StartOrder);
        var audit = new TimingAudit(1, list.Id, TimingRulesTests.At, "Operator", "Queue move", queue, queue with { StartOrder = "2,1,3" });
        var data = new TimingReplayData(list, [session], [TimingRulesTests.Packet(session, 1, "12:00:00.0000\r")], [audit]);
        var decoders = new AlgeDecoderFactory();
        Assert.False(LaterRunStartList.TimingHasBegun(data, decoders));
        Assert.Null(LaterRunStartList.RestoreSource(data, decoders));
        Assert.True(LaterRunStartList.TimingHasBegun(data with { List = list with { StartedAt = TimingRulesTests.At } }, decoders));
        Assert.True(LaterRunStartList.TimingHasBegun(data with
        {
            Packets = [.. data.Packets, TimingRulesTests.Packet(session, 2, "0001 C0 12:01:00.0000\r")],
        }, decoders));
    }

    [Fact]
    public void UndecodedPacketsRequireTimingSupportUnlessTimingHasAlreadyBegun()
    {
        var list = TimingRulesTests.List();
        var session = TimingRulesTests.Session(list);
        var packet = TimingRulesTests.Packet(session, 1, "0001 C0 12:01:00.0000\r");
        var data = new TimingReplayData(list, [session], [packet], []);

        var error = Assert.Throws<DomainValidationException>(() => LaterRunStartList.TimingHasBegun(data, null));
        Assert.Contains("The timing decoder is unavailable", error.Message);
        Assert.False(LaterRunStartList.TimingHasBegun(data with
        {
            Packets = [packet with { Protocol = "transport-status" }],
        }, null));
        Assert.True(LaterRunStartList.TimingHasBegun(data with { List = list with { StartedAt = TimingRulesTests.At } }, null));
    }

    [Fact]
    public void ClubRunThreeUsesRunTwoAndReplaysOnlyApplicableChanges()
    {
        var first = TimingRulesTests.List(3);
        var setup = new StartOrderSetup([new("All", ["Open"], new(),
            new(LaterRunKind.ReverseResults, null, NonFinishers.DoNotStart), "Test")]);
        var second = first with
        {
            Plan = first.Plan with
            {
                RunNumber = 2,
                Competition = first.Plan.Competition with { RunCount = 3, RaceType = RaceType.Club },
                Entries = first.Plan.Entries.Select(e => e with { Entrant = e.Entrant with { Class = "Open" } }).ToArray(),
                Setup = setup,
            },
        };
        var results = second.Plan.Entries.Select(e => new TimingResult(e, TimingStatus.Finished, 5200 + e.Bib * 10,
            null, null, null, "")).ToArray();
        var snapshot = new TimingSnapshot(second.Id, 0, results, [], []);
        var third = FlexStartOrder.LaterRun(second, snapshot.ToRunFinishes(), setup);
        Assert.Equal([3, 2, 1], third.Entries.Select(x => x.Bib));
        third = FisStartOrder.Apply(third, new(StartListChangeKind.Move, "Penalty", results[2].CompetitorId, 3));
        third = FisStartOrder.Apply(third, new(StartListChangeKind.Move, "Another penalty", results[0].CompetitorId, 1));
        Assert.Equal([1, 2, 3], third.Entries.Select(x => x.Bib));
        Assert.Null(LaterRunStartList.Validate(third, second, snapshot));

        // The raw reversal changes from 3,2,1 to 2,3,1. The recorded moves still produce 1,2,3.
        var stillEquivalent = snapshot with { Results = [results[0], results[1] with { Hundredths = 5240 }, results[2]] };
        Assert.Null(LaterRunStartList.Validate(third, second, stillEquivalent));

        var incomplete = snapshot with { Results = [results[0], results[1] with { Status = TimingStatus.Ready, Hundredths = null }, results[2]] };
        Assert.Equal("Run 2 is incomplete. Finish or classify these bibs in Timing: 2.",
            LaterRunStartList.Validate(third, second, incomplete));
        var disqualified = snapshot with { Results = [results[0], results[1], results[2] with { Status = TimingStatus.DSQ, Hundredths = null }] };
        Assert.Equal("Run 2 timing changed and the Run 3 start order no longer matches. Bib 3 0:52.30 → DSQ. Recreate the Run 3 start list in Start lists.",
            LaterRunStartList.Validate(third, second, disqualified));
        var recreated = FlexStartOrder.LaterRun(second, disqualified.ToRunFinishes(), setup);
        var (replayed, unreplayed) = LaterRunStartList.ReplayChanges(recreated, third);
        Assert.Equal([1, 2], replayed.Entries.Select(x => x.Bib));
        Assert.Equal(third.Changes![1], Assert.Single(replayed.Changes!));
        Assert.Contains("Move bib 3 to position 3", Assert.Single(unreplayed), StringComparison.Ordinal);

        var byStartOrder = new StartOrderSetup([setup.Blocks[0] with { LaterRun = new(LaterRunKind.SameOrder) }]);
        var independent = FlexStartOrder.LaterRun(second, [], byStartOrder);
        Assert.Equal([1, 2, 3], independent.Entries.Select(x => x.Bib));
        Assert.Null(LaterRunStartList.Validate(independent, second, incomplete));
        Assert.Null(LaterRunStartList.Validate(third, second, null)); // External results.
    }
}
