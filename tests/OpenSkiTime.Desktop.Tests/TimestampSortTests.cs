using System.ComponentModel;
using OpenSkiTime.Desktop;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class TimestampSortTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(21, 1)]
    public void FullDeviceTicksOrderRowsEvenWhenTheDisplayedTimeRepeats(int cellIndex, int channel)
    {
        TimingTimestampRow Row(string key, long? ticks)
        {
            var cells = new TimingTimestampCell?[22];
            if (ticks is { } value)
            {
                var observation = new TimingObservation(key, Guid.Empty, 0, "Test", key, ObservationKind.Impulse,
                    channel, value, 7, null, false, "Test clock", "");
                cells[cellIndex] = new(Guid.Empty, new(observation, null, false, null, "Unassigned"), new(DecisionKind.Assignment, key));
            }
            return new(key, null, key, cells);
        }

        var first = Row("z-first", 1);
        var nextTick = Row("a-next-tick", 2);
        var nextDay = Row("a-next-day", TimeSpan.TicksPerDay + 1);
        var missing = Row("missing", null);
        Assert.Equal(first.Cells[cellIndex]!.Time, nextDay.Cells[cellIndex]!.Time);
        var rows = new[] { nextDay, nextTick, missing, first };
        Assert.Equal([first, nextTick, nextDay, missing], TimingTimestampRow.SortByTime(rows, cellIndex, ListSortDirection.Ascending));
        Assert.Equal([nextDay, nextTick, first, missing], TimingTimestampRow.SortByTime(rows, cellIndex, ListSortDirection.Descending));
    }
}
