using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Desktop.Tests;

public sealed class JuryReferenceRowTests
{
    private static TimingResult Result(string? jury)
    {
        var athlete = new DrawEntrant(Guid.NewGuid(), new("TEST1", "Athlete", 2000, "100001", "FIN", "Synthetic", Gender.Female), 1);
        return new TimingResult(new StartListEntry(1, 7, athlete, "Draw"), TimingStatus.Ready, null, null, null, null, "") { JuryReference = jury };
    }

    [Fact]
    public void TimingGridShowsTheJuryReferenceOfAMovedStarterAndNothingOtherwise()
    {
        Assert.Equal("Jury decision 4/2026", new TimingGridRow(Result("Jury decision 4/2026"), null, null).JuryReference);
        Assert.Equal("", new TimingGridRow(Result(null), null, null).JuryReference);
    }
}
