using OpenSkiTime.Recognition.Timy;
using Xunit;

namespace OpenSkiTime.Tests;

// The receipt reader's final checks on the chosen times; no image or native library is needed.
public sealed class ReceiptSequenceTests
{
    private static long T(string text) => TimeSpan.ParseExact(text, @"hh\:mm\:ss\.FFFFFFF", System.Globalization.CultureInfo.InvariantCulture).Ticks;

    private static List<long> Ticks(params string[] times) => times.Select(T).ToList();

    private static (int[] day, bool[] broken) Check(params string[] times) => Sequence.CheckOrder(Ticks(times));

    [Fact]
    public void TimesInPrintedOrderPass()
    {
        var (day, broken) = Check("13:20:50.10", "13:20:58.00", "13:21:59.00", "16:00:00.00");
        Assert.All(broken, b => Assert.False(b));
        Assert.All(day, d => Assert.Equal(0, d));
    }

    [Fact]
    public void ARowEarlierThanTheRowBeforeItFlagsBothSides()
    {
        // printed 13:20:58.50, misread as 13:20:53.50: the row before it may just as well be the misread one
        var (_, broken) = Check("13:20:50.10", "13:20:58.00", "13:20:53.50", "13:20:59.00", "13:20:59.50");
        Assert.Equal([false, true, true, false, false], broken);
    }

    [Fact]
    public void AMisreadEarlyHourIsNotTakenAsMidnight()
    {
        // an afternoon receipt whose last rows lost the leading '1' of the hour
        var (day, broken) = Check("13:20:10.00", "13:21:10.00", "13:22:10.00", "03:23:10.00", "03:24:10.00");
        Assert.All(broken, b => Assert.True(b));
        Assert.All(day, d => Assert.Equal(0, d));
    }

    [Fact]
    public void AMidnightWrapNeedsTwoRowsOnEachSide()
    {
        var (day, broken) = Check("23:31:54.03", "23:32:01.27", "01:27:24.65", "01:27:39.16");
        Assert.Equal([0, 0, 1, 1], day);
        Assert.All(broken, b => Assert.False(b));

        // only one row after midnight: it may be a misread hour
        (day, broken) = Check("23:31:54.03", "23:32:01.27", "01:27:24.65");
        Assert.All(day, d => Assert.Equal(0, d));
        Assert.True(broken[2]);
    }

    [Fact]
    public void AnEveningHourMisreadAsEarlyMorningIsNotAWrap()
    {
        // two rows of an evening receipt read "03" for "23": the later rows return to the evening
        var (day, broken) = Check("23:31:32.14", "23:31:40.03", "03:31:54.03", "03:31:55.03", "23:32:01.27", "23:32:05.27", "23:32:09.27");
        Assert.All(day, d => Assert.Equal(0, d));
        Assert.True(broken[2]);
        Assert.True(broken[3]);
    }

    [Fact]
    public void RowsAlreadyInReviewDoNotAnchorAWrap()
    {
        var (day, broken) = Sequence.CheckOrder(Ticks("21:30:00.00", "21:31:00.00", "01:32:00.00", "01:33:00.00"), [true, true, false, true]);
        Assert.All(day, d => Assert.Equal(0, d));
        Assert.True(broken[3]);
    }

    [Fact]
    public void AWrapIsAnchoredOnTheNearestRowsThatAreProposed()
    {
        // the last evening row needs review; the two before it and the two after midnight carry the wrap
        var (day, broken) = Sequence.CheckOrder(
            Ticks("23:31:32.14", "23:31:54.03", "23:32:01.27", "01:27:24.65", "01:27:39.16"), [true, true, false, true, true]);
        Assert.Equal([0, 0, 0, 1, 1], day);
        Assert.All(broken, b => Assert.False(b));
    }

    [Fact]
    public void ASecondWrapIsNotAccepted()
    {
        var (_, broken) = Check("22:00:00.00", "23:00:00.00", "01:00:00.00", "02:00:00.00", "01:30:00.00");
        Assert.All(broken, b => Assert.True(b));
    }

    [Fact]
    public void AGapOfMoreThanNineHoursFlagsEveryRow()
    {
        // printed 11:26 .. 11:30, the first three rows lost the hour tens digit: the misread side is the larger one
        var (_, broken) = Check("01:26:00.00", "01:27:00.10", "01:28:00.20", "11:29:00.30", "11:30:00.40");
        Assert.All(broken, b => Assert.True(b));
    }

    [Fact]
    public void RowsTheCheckRejectsDoNotBridgeAGapOrAnchorAWrap()
    {
        var (_, broken) = Check("01:00:00.00", "01:01:00.00", "06:02:00.00", "06:01:00.00", "11:03:00.00", "11:04:00.00");
        Assert.All(broken, b => Assert.True(b));

        // the second row after midnight is out of order, so the first one alone cannot carry the wrap
        (_, broken) = Check("23:31:54.03", "23:32:01.27", "03:33:24.65", "03:34:39.16", "03:34:10.00");
        Assert.All(broken, b => Assert.True(b));

        // every anchor on one side of the wrap is out of order: the rows on the other side need review as well
        (_, broken) = Check("23:31:54.03", "23:31:20.00", "03:33:24.65", "03:34:39.16");
        Assert.All(broken, b => Assert.True(b));
        (_, broken) = Check("23:31:54.03", "23:32:01.27", "03:34:39.16", "03:34:10.00");
        Assert.All(broken, b => Assert.True(b));
    }

    [Fact]
    public void AGapOfUpToNineHoursIsAccepted()
    {
        var (_, broken) = Check("16:58:51.69", "16:59:09.88", "17:07:09.40", "23:39:24.28");
        Assert.All(broken, b => Assert.False(b));
    }

    [Fact]
    public void RowStartsAreNeverPairedWithTheTimeOfAnotherRow()
    {
        // twenty rows; the start of row 17 and the time of row 20 were not found
        const double pitch = Layout.P;
        var left = Enumerable.Range(0, 20).Where(r => r != 16).Select(r => r * pitch + 0.1 * r).ToList();
        var right = Enumerable.Range(0, 19).Select(r => r * pitch).ToList();
        var pairs = Sequence.Pair(left, right);
        Assert.Equal(18, pairs.Count);
        Assert.All(pairs, p => Assert.True(Math.Abs(left[p.l] - right[p.r]) < 0.5 * pitch, $"left {p.l} paired with right {p.r}"));

        // most times not found: the rows that are left still pair only with their own row
        left = Enumerable.Range(0, 9).Select(r => r * pitch).ToList();
        right = Enumerable.Range(0, 4).Select(r => r * pitch).ToList();
        Assert.Equal([(0, 0), (1, 1), (2, 2), (3, 3)], Sequence.Pair(left, right));
    }

    [Fact]
    public void DecimalsAreOpenWhenEveryTimeAlsoReadsWithOneDecimalMore()
    {
        // "12:10:23.45" printed with faint separators is the same digits as "1:21:02.345"
        Assert.True(Sequence.AlternativeFormatFits(["01:21:02.345", "01:21:04.355"], 2));
        Assert.True(Sequence.AlternativeFormatFits(["12:10:23.45", "12:11:25.46"], 3));
        // one row that cannot be read the other way settles it
        Assert.False(Sequence.AlternativeFormatFits(["12:10:23.45", "12:16:25.46"], 3));
        Assert.False(Sequence.AlternativeFormatFits(["13:57:01.48"], 1));
        Assert.False(Sequence.AlternativeFormatFits(["12:44:32.6927"], 5));
        // a leading '0' may be a printed hour tens digit: "0:10:02.634" read as "01:00:26.34"
        Assert.True(Sequence.AlternativeFormatFits(["01:00:26.34", "01:00:36.45"], 3));
    }
}
