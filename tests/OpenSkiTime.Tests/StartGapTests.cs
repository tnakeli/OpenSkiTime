using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class StartGapTests
{
    [Fact]
    public void EveryStarterIsComparedWithTheOneBeforeThemInTheStartOrderNotWithTheLeader()
    {
        // Bib 1 leads. The reversed order starts the slowest first, so every later starter is ahead of the one before.
        var run1 = Run((1, 6000), (2, 6050), (3, 6050), (4, 12284));
        Assert.Equal(new Dictionary<int, long> { [3] = -6234, [2] = 0, [1] = -50 }, StartGaps.ToPreceding(Order(4, 3, 2, 1), [run1]));
        Assert.Equal(new Dictionary<int, long> { [2] = 50, [3] = 0, [4] = 6234 }, StartGaps.ToPreceding(Order(1, 2, 3, 4), [run1]));
        // Moving a starter in the run compares the new neighbours.
        Assert.Equal(new Dictionary<int, long> { [1] = -50, [3] = 50, [4] = 6234 }, StartGaps.ToPreceding(Order(2, 1, 3, 4), [run1]));
    }

    [Fact]
    public void TheTotalOfEveryPreviousRunIsCompared()
    {
        var run1 = Run((1, 6000), (2, 6100), (3, 6200));
        var run2 = Run((1, 6000), (2, 5850), (3, 5800));
        Assert.Equal(new Dictionary<int, long> { [2] = -50, [3] = 50 }, StartGaps.ToPreceding(Order(1, 2, 3), [run2, run1]));
    }

    [Fact]
    public void RunOneTheFirstStarterAndAMissingResultHaveNoGap()
    {
        Assert.Empty(StartGaps.ToPreceding(Order(1, 2, 3), []));
        // Bib 2 did not finish Run 1: neither they nor the starter after them have a gap, also when Run 2 has their time.
        var run1 = Run((1, 6000), (2, null), (3, 6200), (4, 6210));
        var run2 = Run((1, 6000), (2, 5900), (3, 6000), (4, 6000));
        Assert.Equal(new Dictionary<int, long> { [4] = 10 }, StartGaps.ToPreceding(Order(1, 2, 3, 4), [run2, run1]));
        // A starter the previous run does not know, such as a late entry.
        Assert.Equal(new Dictionary<int, long> { [4] = 10 }, StartGaps.ToPreceding(Order(1, 5, 3, 4), [run1]));
        // A disqualified competitor's time does not count.
        var disqualified = run1 with { Results = run1.Results.Select(x => x.Bib == 3 ? x with { Status = TimingStatus.DSQ } : x).ToArray() };
        Assert.Empty(StartGaps.ToPreceding(Order(1, 3, 4), [disqualified]));
    }

    private static TimingSnapshot Run(params (int Bib, long? Time)[] results) => new(Guid.NewGuid(), 0, results.Select(x => new TimingResult(Entry(x.Bib),
        x.Time is null ? TimingStatus.DNF : TimingStatus.Finished, x.Time, null, null, null, "")).ToArray(), [], []);
    private static TimingSnapshot Order(params int[] bibs) => new(Guid.NewGuid(), 0,
        bibs.Select(x => new TimingResult(Entry(x), TimingStatus.Ready, null, null, null, null, "")).ToArray(), [], []) { StartOrder = bibs };
    private static StartListEntry Entry(int bib) => new(bib, bib, new(new Guid(bib, 0, 0, new byte[8]),
        new("GAP" + bib, "Athlete", 2000, null, "FIN", "Synthetic", Gender.Female), null), "");
}
