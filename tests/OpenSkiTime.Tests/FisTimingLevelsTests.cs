using OpenSkiTime.Application;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class FisTimingLevelsTests
{
    [Theory]
    [InlineData("WC", 0)]
    [InlineData("EC", 1)]
    [InlineData("NC", 2)]
    [InlineData("FIS", 3)]
    [InlineData("njr", 3)]
    [InlineData(" CIT ", 3)]
    [InlineData("ENL", 4)]
    public void CategoryGivesItsTimingLevel(string category, int level) => Assert.Equal(level, FisTimingLevels.ForCategory(category));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("XYZ")]
    public void UnknownCategoryHasNoLevel(string? category) => Assert.Null(FisTimingLevels.ForCategory(category));

    [Fact]
    public void EveryLevelHasOneDescribedChoice()
        => Assert.Equal([0, 1, 2, 3, 4], FisTimingLevels.All.Select(x => x.Level));
}
