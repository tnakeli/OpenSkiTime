using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class RecentOutcomesTests
{
    private static readonly Guid ListId = Guid.NewGuid();

    private static TimingResult Result(int bib, TimingStatus status, string? finish = null) =>
        new(new StartListEntry(bib, bib, new DrawEntrant(Guid.NewGuid(), new CompetitorValues("SURNAME", "First", null, null, "FIN", null, null), null), ""),
            status, null, null, null, finish, "");

    [Fact]
    public void OpeningARunListsFinishesLatestFirstThenClassifications()
    {
        var outcomes = new RecentOutcomes();
        var order = outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.DNF), Result(3, TimingStatus.Finished, "f3"), Result(4, TimingStatus.Ready)], [3, 1]);
        Assert.Equal([3, 1, 2], order);
    }

    [Fact]
    public void ClassificationSetAfterAFinishIsListedFirst()
    {
        var outcomes = new RecentOutcomes();
        outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.OnCourse)], [1]);
        Assert.Equal([2, 1], outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.DNF)], [1]));
        // A later finish goes ahead of the DNF; clearing the DNF removes it.
        Assert.Equal([3, 2, 1], outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.DNF), Result(3, TimingStatus.Finished, "f3")], [3, 1]));
        Assert.Equal([3, 1], outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.OnCourse), Result(3, TimingStatus.Finished, "f3")], [3, 1]));
    }

    [Fact]
    public void DisqualifyingAFinisherMovesThemFirst()
    {
        var outcomes = new RecentOutcomes();
        outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.Finished, "f2")], [2, 1]);
        Assert.Equal([1, 2], outcomes.Update(ListId, [Result(1, TimingStatus.DSQ, "f1"), Result(2, TimingStatus.Finished, "f2")], [2, 1]));
    }

    [Fact]
    public void ARestoredOlderFinishGoesBackAmongTheFinishesByImpulse()
    {
        var outcomes = new RecentOutcomes();
        outcomes.Update(ListId, [Result(1, TimingStatus.DSQ, "f1"), Result(2, TimingStatus.Finished, "f2"), Result(3, TimingStatus.Finished, "f3")], [3, 2, 1]);
        // Clearing the DSQ of bib 1 restores its oldest finish: it goes after the later finishes, not first.
        Assert.Equal([3, 2, 1], outcomes.Update(ListId, [Result(1, TimingStatus.Finished, "f1"), Result(2, TimingStatus.Finished, "f2"), Result(3, TimingStatus.Finished, "f3")], [3, 2, 1]));
    }

    [Fact]
    public void AnotherRunStartsAfresh()
    {
        var outcomes = new RecentOutcomes();
        outcomes.Update(ListId, [Result(1, TimingStatus.DNF)], []);
        Assert.Equal([5], outcomes.Update(Guid.NewGuid(), [Result(5, TimingStatus.Finished, "f5")], [5]));
    }
}
