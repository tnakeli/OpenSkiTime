using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Expected values are calculated by hand from the FIS formula P = (Tx / To - 1) x F and
// Calculated = (A + B - C) / 10, rounded half away from zero to two decimals.
public sealed class FisPenaltyRoundingTests
{
    private static readonly PenaltyRuleValues OpenRules = new(0m, 999.99m, 0m);

    private static PenaltyCompetitor Racer(int bib, long hundredths, decimal listedPoints)
        => new(new StartListEntry(bib, bib,
                new DrawEntrant(new Guid(bib, 0, 0, new byte[8]),
                    new("SURNAME" + bib, "Synthetic", 2000, null, "FIN", "Synthetic", Gender.Male), listedPoints),
                ""),
            true, TimingStatus.Finished, hundredths, bib);

    private static PenaltyCompetitor[] Field(long[] times, decimal[] points)
        => times.Select((t, i) => Racer(i + 1, t, points[i])).ToArray();

    // C = 0 + 0.07 + 7.30 + 14.60 + 21.90 = 43.87; A = B = 22.56; A + B - C = 1.25.
    private static PenaltyCompetitor[] CalculatedMidpointField()
        => Field([10000, 10001, 10100, 10200, 10300], [1.00m, 3.50m, 4.06m, 6.00m, 8.00m]);

    [Fact]
    public void RacePointsRoundMidpointsAwayFromZero()
    {
        // (8004 - 8000) x 730 / 8000 = 0.365 exactly, which must round up to 0.37.
        var result = FisPenalty.Calculate(Discipline.Slalom,
            Field([8000, 8004, 8100, 8200, 8300], [10m, 20m, 30m, 40m, 50m]), OpenRules);

        Assert.Equal(0.37m, result.RacePoints[2]);
        Assert.Equal(0m, result.RacePoints[1]);
    }

    [Fact]
    public void CalculatedPenaltyRoundsMidpointAwayFromZero()
    {
        var result = FisPenalty.Calculate(Discipline.Slalom, CalculatedMidpointField(), OpenRules);

        Assert.Equal(22.56m, result.SumA);
        Assert.Equal(22.56m, result.SumB);
        Assert.Equal(43.87m, result.SumC);
        // (22.56 + 22.56 - 43.87) / 10 = 0.125 exactly, which must round up to 0.13.
        Assert.Equal(0.13m, result.Calculated);
    }

    [Fact]
    public void RacePointsAreCappedAtTheDisciplineMaximum()
    {
        // Slowest racer: 2000 x 730 / 8000 = 182.50, above the slalom maximum of 165.
        var result = FisPenalty.Calculate(Discipline.Slalom,
            Field([8000, 8080, 8160, 8400, 10000], [10m, 20m, 30m, 40m, 50m]), OpenRules);

        Assert.Equal(182.50m, result.RacePoints[5]);
        var capped = Assert.Single(result.BestClassified, x => x.Competitor.Bib == 5);
        Assert.Equal(165m, capped.RacePoints);
        // C = 0 + 7.30 + 14.60 + 36.50 + 165 = 223.40; (150 + 150 - 223.40) / 10 = 7.66.
        Assert.Equal(223.40m, result.SumC);
        Assert.Equal(7.66m, result.Calculated);
    }

    [Fact]
    public void NegativeCorrectionAndAdderAreAppliedToTheCalculatedPenalty()
    {
        var rules = new PenaltyRuleValues(0m, 999.99m, 0.25m, -1.50m);

        var result = FisPenalty.Calculate(Discipline.Slalom, CalculatedMidpointField(), rules);

        Assert.Equal(0.13m, result.Calculated);
        // 0.13 - (-1.50) + 0.25 = 1.88
        Assert.Equal(1.88m, result.Applied);
    }
}
