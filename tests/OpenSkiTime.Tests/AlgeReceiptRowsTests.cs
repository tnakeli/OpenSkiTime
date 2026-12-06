using OpenSkiTime.Recognition;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class AlgeReceiptRowsTests
{
    private static readonly DateOnly Date = new(2026, 12, 1);

    [Theory]
    [InlineData("139 Co 13:2816 8341", "139", 0, "13:28:16.8341")]
    [InlineData("210 C1 14-52/46 3841", "210", 1, "14:52:46.3841")]
    [InlineData("228 CO 14:51°38/2804", "228", 0, "14:51:38.2804")]
    [InlineData("124CO  12:45:10.5570", "124", 0, "12:45:10.5570")]
    [InlineData("133.C1 13 33 20.9188", "133", 1, "13:33:20.9188")]
    [InlineData("1 C0 12:20:00.12", "1", 0, "12:20:00.12")]
    [InlineData("1 C0 1:12:04.1234", "1", 0, "01:12:04.1234")] // a one-digit hour is read only with its separators
    public void ReadsCompleteRecordsDespiteDamagedSeparators(string text, string sequence, int channel, string time)
    {
        var reading = AlgeReceiptRows.ParseRecord(text);
        Assert.NotNull(reading);
        Assert.Equal(sequence, reading.Sequence);
        Assert.Equal(channel, reading.Channel);
        Assert.Equal(time, reading.Time);
    }

    [Theory]
    [InlineData("119 C1 13 3a 43 0845")] // a letter inside the time is never read as a digit
    [InlineData("210 C1 14-52/46 384)")] // a damaged final digit
    [InlineData("146 C1 13/47 8 6235")] // a lost digit shifts the fields into an impossible time
    [InlineData("180 CO 14:08 16 2145 x")]
    [InlineData("181 C1 14:61:38 7958")] // impossible minute
    [InlineData("13:28:16.8341")] // no sequence and channel
    [InlineData("Wi-Fi 6 HDMI 2.1")]
    [InlineData("81 C0M 09:42:16.37 99")] // an extra digit group is not a finer fraction
    [InlineData("81 C0M 12:09:42:16.37")] // nor is an extra clock component
    [InlineData("146 C1 13:47:2.3456")] // a lost seconds digit does not borrow from the fraction
    [InlineData("146 C1 13:47:2.3456 1")]
    [InlineData("118 C1 1322102. 4895")] // a separator read as 1 joins groups across a field
    [InlineData("1 C0 1:1204.1234")] // a one-digit hour with a lost separator is ambiguous
    public void RejectsIncompleteOrDamagedRecords(string text) => Assert.Null(AlgeReceiptRows.ParseRecord(text));

    [Fact]
    public void ProposesAgreedRowsAsCanonicalRecordsTheEvidenceParserReads()
    {
        var texts = AlgeReceiptRows.Decide(
        [
            ["139 Co 13 28:16 8341", "139 CO 13:2816 8341", "139 CO 13:28:16.8341"],
            ["140 C0 13:28:57.9887", "140 CO 13 28 57 9887"],
            ["141 CO 13:29:37 0540", "141 Co 13.29.37 0540"],
        ]);
        Assert.Equal(["139 C0 13:28:16.8341", "140 C0 13:28:57.9887", "141 C0 13:29:37.0540"], texts);
        var stamp = Assert.Single(TimingEvidenceMatching.ParseLine("row", texts[0], Date));
        Assert.Equal(4, stamp.Precision);
        Assert.Equal(0, stamp.Channel);
        Assert.Equal(new DateTime(2026, 12, 1, 13, 28, 16).Ticks + 8341 * 1000L, stamp.Ticks);
    }

    [Fact]
    public void NeverProposesASingleOrDisputedReading()
    {
        var texts = AlgeReceiptRows.Decide(
        [
            ["139 Co 13 28:16 6341", "139 CO 13:2816 8341"],
            ["140 C0 13:28:57.9887", "garbled"],
            ["141 CO 13:29:37 0540", "141 C1 13:29:37 0540"],
        ]);
        Assert.All(texts, text =>
        {
            Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, text, StringComparison.Ordinal);
            Assert.Empty(TimingEvidenceMatching.ParseLine("row", text, Date));
        });
        Assert.Contains("Readings disagree", texts[0], StringComparison.Ordinal);
        Assert.Contains("6341", texts[0], StringComparison.Ordinal);
        Assert.Contains("8341", texts[0], StringComparison.Ordinal);
        Assert.Contains("Only one complete reading", texts[1], StringComparison.Ordinal);
        Assert.Contains("channel", texts[2], StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAgreedReadingsThatBreakPrintedTimeOrder()
    {
        // Two passes agree on 13:48:43, but the receipt printed 13:18:43 between its neighbours.
        var texts = AlgeReceiptRows.Decide(
        [
            ["114 C1 12:43:42.0875", "114 C1 12:43:42 0875"],
            ["115 C1 13:48:43.3260", "115 C1 13-48:43 3260"],
            ["116 C1 13:20:43.6262", "116 C1 13:20:43 6262"],
            ["117 C1 13:21:23.7124", "117 C1 13:21:23 7124"],
        ]);
        Assert.Equal("114 C1 12:43:42.0875", texts[0]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Out of printed time order", texts[1], StringComparison.Ordinal);
        Assert.Empty(TimingEvidenceMatching.ParseLine("row", texts[1], Date));
        Assert.Equal("116 C1 13:20:43.6262", texts[2]);
        Assert.Equal("117 C1 13:21:23.7124", texts[3]);
    }

    [Fact]
    public void SendsEveryRowOfAnAmbiguousOrderToReview()
    {
        // 13:30 and 13:20 cannot both be right; order alone cannot tell which one is wrong.
        var texts = AlgeReceiptRows.Decide(
        [
            ["1 C1 13:10:00.1000", "1 C1 13:10:00.1000"],
            ["2 C1 13:30:00.2000", "2 C1 13:30:00.2000"],
            ["3 C1 13:20:00.3000", "3 C1 13:20:00.3000"],
            ["4 C1 13:40:00.4000", "4 C1 13:40:00.4000"],
        ]);
        Assert.False(texts[0].StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal));
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, texts[1], StringComparison.Ordinal);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, texts[2], StringComparison.Ordinal);
        Assert.False(texts[3].StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void LearnsReceiptPrecisionAndIgnoresReadingsThatLostOrGainedADigit()
    {
        var texts = AlgeReceiptRows.Decide(
        [
            ["1 C0 12:20:00.12", "1 C0 12:20:00.12"],
            ["2 C1 12:20:00.34", "2 C1 12:20:00.34"],
            ["3 C0 12:21:00.12", "3 C0 12:21:060.12", "3 C0 12:21:00.12"],
            ["4 C1 12:21:00.341", "4 C1 12:21:00.341"],
        ]);
        Assert.Equal("3 C0 12:21:00.12", texts[2]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Fraction precision differs", texts[3], StringComparison.Ordinal);
    }

    [Fact]
    public void IndependentDigitReaderSettlesOnlyDisputesItCanSupportAndVetoesUnanimousMisreads()
    {
        string[][] agreed = [["1 C0 13:00:00.1000", "1 C0 13:00:00.1000"], ["2 C0 13:01:00.2000", "2 C0 13:01:00.2000"],
            ["3 C0 13:02:00.3000", "3 C0 13:02:00.3000"]];
        IReadOnlyList<IReadOnlyList<string>> rows =
        [
            .. agreed,
            ["4 C0 13:03:16 6341", "4 C0 13:03:16 8341", "4 C0 13:0316 8341"], // settled: reader agrees with a reading
            ["5 C0 13:04:20.5555", "5 C0 13:04:20.5555"],                       // veto: unanimous OCR, reader differs
            ["6 C0 13:05:10.1111", "6 C0 13:05:10.7777", "6 C0 13:05:10.7777"], // outvoted: reader sides with one reading
            ["7 C0 13:06:30.9000", "7 C0 13:06:30.9000"],                       // reader not confident: unchanged rules
            ["8 C0 13:07:03.2735", "8 C0 13 7:03.2735", "8 C0 13 7:03.2735"],   // damaged readings are not votes
        ];
        var decisions = AlgeReceiptRows.DecideRows(rows, [null, null, null, "1303168341", "1304205556", "1305101111", null, "1307032735"]);
        Assert.Equal("4 C0 13:03:16.8341", decisions[3].Text);
        Assert.Equal("13:03:16.8341", decisions[3].Proposed!.Time);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Digit reader reads 13:04:20.5556", decisions[4].Text, StringComparison.Ordinal);
        Assert.Null(decisions[4].Proposed);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Readings disagree", decisions[5].Text, StringComparison.Ordinal);
        Assert.Equal("7 C0 13:06:30.9000", decisions[6].Text);
        Assert.Equal("8 C0 13:07:03.2735", decisions[7].Text);
    }

    [Fact]
    public void LearnsPrecisionOnlyFromAgreedRowsAndNeverTruncatesOnATie()
    {
        // Two agreed rows print 1/10 000 s; two unresolved single readings lost a digit. The single readings
        // must not decide the precision, and a truncated reading must never win over the full one.
        var decisions = AlgeReceiptRows.DecideRows(
        [
            ["1 C0 12:20:00.1234", "1 C0 12:20:00.1234"],
            ["2 C0 12:21:00.5678", "2 C0 12:21:00.5678"],
            ["3 C0 12:22:00.111", "garbled"],
            ["4 C0 12:23:00.222", "garbled"],
            ["5 C0 12:24:00.890", "5 C0 12:24:00.890", "5 C0 12:24:00.8901"],
            ["6 C0 12:25:00.333", "6 C0 12:25:00.333"],
            ["7 C0 12:26:00.444", "7 C0 12:26:00.444"],
        ], null);
        Assert.Equal("1 C0 12:20:00.1234", decisions[0].Text);
        Assert.Equal("2 C0 12:21:00.5678", decisions[1].Text);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, decisions[4].Text, StringComparison.Ordinal);
        Assert.Null(decisions[4].Proposed);
    }

    [Fact]
    public void LearnsPrecisionOnlyFromRowsThatAgreeOnTheTime()
    {
        // Three unresolved rows lost the fourth digit and disagree; they must not make the precision 3.
        var decisions = AlgeReceiptRows.DecideRows(
        [
            ["1 C0 12:20:00.1234", "1 C0 12:20:00.1234"],
            ["2 C0 12:21:00.5678", "2 C0 12:21:00.5678"],
            ["3 C0 12:22:00.111", "3 C0 12:22:00.119"],
            ["4 C0 12:23:00.222", "4 C0 12:23:00.228"],
            ["5 C0 12:24:00.333", "5 C0 12:24:00.337"],
            ["6 C0 12:25:00.890", "6 C0 12:25:00.890", "6 C0 12:25:00.8901"],
            ["7 C0 12:26:00.4444", "7 C0 12:26:00.4444"],
        ], null);
        Assert.Equal("1 C0 12:20:00.1234", decisions[0].Text);
        Assert.Equal("7 C0 12:26:00.4444", decisions[6].Text);
        // Only one full reading remains: the row stays in review instead of proposing the truncated .890.
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Only one complete reading", decisions[5].Text, StringComparison.Ordinal);
        Assert.Null(decisions[5].Proposed);
    }

    [Theory]
    // Lost a trailing digit, but its tenths contradict the two agreeing full readings.
    [InlineData(new[] { "139 C0 13:28:16.834", "139 C0 13:28:16.6341", "139 C0 13:28:16.6341" }, null)]
    // A different second in a shorter reading also contradicts.
    [InlineData(new[] { "139 C0 13:28:17.634", "139 C0 13:28:16.6341", "139 C0 13:28:16.6341" }, null)]
    // Two contradicting shorter readings outweigh the digit reader and one full reading.
    [InlineData(new[] { "139 C0 13:28:16.834", "139 C0 13:28:16.834", "139 C0 13:28:16.6341" }, "1328166341")]
    public void ReadingsThatLostADigitStillVetoAContradictedTime(string[] alternatives, string? independent)
    {
        string[][] agreed = [["1 C0 13:00:00.1000", "1 C0 13:00:00.1000"], ["2 C0 13:01:00.2000", "2 C0 13:01:00.2000"],
            ["3 C0 13:02:00.3000", "3 C0 13:02:00.3000"]];
        var decisions = AlgeReceiptRows.DecideRows([.. agreed, alternatives], [null, null, null, independent]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Readings disagree", decisions[3].Text, StringComparison.Ordinal);
        Assert.Null(decisions[3].Proposed);
    }

    [Fact]
    public void ReadingsThatOnlyLostOrGainedDigitsDoNotBlockAgreement()
    {
        string[][] agreed = [["1 C0 13:00:00.1000", "1 C0 13:00:00.1000"], ["2 C0 13:01:00.2000", "2 C0 13:01:00.2000"],
            ["3 C0 13:02:00.3000", "3 C0 13:02:00.3000"]];
        var decisions = AlgeReceiptRows.DecideRows([.. agreed,
            ["181 C1 14:24:38 7958", "181 C1 14:24:38 73958", "181 C1 14:24:38.7958"],
            ["203 C1 14:48:02 5025", "203 C1 14:48:02 025", "203 C1 14:48:02.5025"]], null);
        Assert.Equal("14:24:38.7958", decisions[3].Proposed?.Time);
        Assert.Equal("14:48:02.5025", decisions[4].Proposed?.Time);
    }

    [Theory]
    // A damaged record is not read as a shorter or shifted time through a looser timestamp pattern.
    [InlineData("81 C0M 09:42:16.37 99")]
    [InlineData("210 C1 14:52:46.384)")]
    [InlineData("138 C0 1 3:27:00.1000")]
    [InlineData("fee 1 3:27:00.1000")]
    [InlineData("13:28:16.8341 printed")]
    public void DamagedRecordsGiveNoReading(string text)
    {
        var decisions = AlgeReceiptRows.DecideRows([[text, text]], null);
        Assert.Null(decisions[0].Proposed);
    }

    [Fact]
    public void ASplitFractionIsNotSetAsideAsALostDigit()
    {
        string[][] agreed = [["1 C0 13:00:00.1000", "1 C0 13:00:00.1000"], ["2 C0 13:01:00.2000", "2 C0 13:01:00.2000"],
            ["3 C0 13:02:00.3000", "3 C0 13:02:00.3000"]];
        // The first reading is damaged (13:28:16.83 41), so only the two .8399 readings count; they agree, and
        // the damaged one is not evidence for them either. The row stays proposable only through agreement.
        var decisions = AlgeReceiptRows.DecideRows([.. agreed, ["139 C0 13:28:16.83 41", "139 C0 13:28:16.8341", "139 C0 13:28:16.8399"]], null);
        Assert.Null(decisions[3].Proposed);
    }

    [Fact]
    public void ATimeWithoutRecordPrefixOnlyChecksOtherReadings()
    {
        // Without sequence and channel, a time cannot be told from one that lost its hour and kept the sequence.
        var decisions = AlgeReceiptRows.DecideRows([["Pmedr 13°57 02,41", "fee 13:57:02.41"]], null);
        Assert.Null(decisions[0].Proposed);
        decisions = AlgeReceiptRows.DecideRows([["14 28:16.8341", "14 28:16.8341"]], null);
        Assert.Null(decisions[0].Proposed);
        decisions = AlgeReceiptRows.DecideRows([["126 G 1 18:04.1177", "fee 1 18:04.1177"]], null);
        Assert.Null(decisions[0].Proposed);
        // Beside complete records it is a check: it must agree, and it does not count as a vote.
        decisions = AlgeReceiptRows.DecideRows([["fee 13:57:02.41", "2 C1M 13:57:02.41", "2 C1M 13:57:02.41"]], null);
        Assert.Equal("13:57:02.41", decisions[0].Proposed?.Time);
        decisions = AlgeReceiptRows.DecideRows([["fee 13:57:02.47", "2 C1M 13:57:02.41", "2 C1M 13:57:02.41"]], null);
        Assert.Null(decisions[0].Proposed);
        decisions = AlgeReceiptRows.DecideRows([["fee 13:57:02.41", "2 C1M 13:57:02.41"]], null);
        Assert.Null(decisions[0].Proposed);
    }

    [Fact]
    public void ALowercaseMStillLeavesTheChannelInTheChannelCheck()
    {
        var decisions = AlgeReceiptRows.DecideRows([["139 C0m 13:28:16.8341", "139 C1M 13:28:16.8341", "139 C1M 13:28:16.8341"]], null);
        Assert.Null(decisions[0].Proposed);
    }

    [Theory]
    // The channel digit, or the M, read apart from its C before a complete time with a two-digit hour.
    [InlineData("126 C 3 13:18:04.1177", "13:18:04.1177")]
    [InlineData("134 CO 3 13:31:06.2664", "13:31:06.2664")]
    // A split hour is never read through this rule.
    [InlineData("126 C 1 3:18:04.1177", null)]
    [InlineData("134 CO 1 3:31:06.2664", null)]
    public void ReadsATimeAfterADetachedChannelDigit(string text, string? expected)
    {
        var decisions = AlgeReceiptRows.DecideRows([[text, text]], null);
        Assert.Equal(expected, decisions[0].Proposed?.Time);
    }

    [Fact]
    public void AcceptsOneMidnightWrapWithAtLeastTwoMorningRows()
    {
        var decisions = AlgeReceiptRows.DecideRows(
        [
            ["116 C0M 23:31:32.14", "116 C0M 23:31:32.14"],
            ["117 C1M 23:31:54.03", "117 C1M 23:31:54.03"],
            ["118 C1M 23:32:01.27", "118 C1M 23:32:01.27"],
            ["119 C1M  1:27:24.65", "119 C1M 01:27:24.65"],
            ["120 C1M  1:27:39.16", "120 C1M 01:27:39.16"],
        ], null);
        Assert.All(decisions, x => Assert.NotNull(x.Proposed));
        Assert.Equal("01:27:24.65", decisions[3].Proposed?.Time);
    }

    [Theory]
    // A single early row after late rows could be a misread hour: it is not accepted as the next day.
    [InlineData(new[] { "23:31:32.14", "23:31:54.03", "23:32:01.27", "03:27:24.65" }, 3)]
    // A misread hour between late rows breaks the order whatever the wrap.
    [InlineData(new[] { "23:31:32.14", "23:31:40.03", "03:31:54.03", "23:32:01.27", "23:32:05.27", "23:32:09.27" }, 2)]
    // Two early rows between late rows: a wrap would keep fewer rows in order than no wrap.
    [InlineData(new[] { "23:31:32.14", "23:31:40.03", "03:31:54.03", "03:31:55.03", "23:32:01.27", "23:32:05.27", "23:32:09.27" }, 3)]
    public void KeepsMisreadEarlyHoursOutOfOrder(string[] times, int firstRejected)
    {
        var decisions = AlgeReceiptRows.DecideRows(times.Select((t, i) => (IReadOnlyList<string>)[$"{i + 1} C0M {t}", $"{i + 1} C0M {t}"]).ToArray(), null);
        Assert.Null(decisions[firstRejected].Proposed);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Out of printed time order", decisions[firstRejected].Text, StringComparison.Ordinal);
    }

    [Theory]
    // A misread minute on a morning receipt is not a midnight wrap.
    [InlineData(new[] { "09:30:00.10", "09:31:00.20", "09:32:00.30", "09:13:00.40", "09:34:00.50" }, 3, 4)]
    [InlineData(new[] { "09:30:00.10", "09:31:00.20", "09:52:00.30", "09:33:00.40", "09:34:00.50" }, 2, 4)]
    // Two misread early hours after afternoon rows are not the next day either.
    [InlineData(new[] { "13:20:00.10", "13:21:00.20", "13:22:00.30", "03:23:00.40", "03:24:00.50" }, 3, 3)]
    // A misread evening hour on a morning receipt.
    [InlineData(new[] { "09:30:00.10", "09:31:00.20", "19:32:00.30", "09:33:00.40", "09:34:00.50" }, 2, 4)]
    public void AMidnightWrapNeedsAnEveningRowBeforeIt(string[] times, int rejected, int proposed)
    {
        ArgumentNullException.ThrowIfNull(times);
        var decisions = AlgeReceiptRows.DecideRows(times.Select((t, i) => (IReadOnlyList<string>)[$"{i + 1} C0M {t}", $"{i + 1} C0M {t}"]).ToArray(), null);
        Assert.Null(decisions[rejected].Proposed);
        Assert.Equal(proposed, decisions.Count(x => x.Proposed is not null));
    }

    [Theory]
    // The channel digit joined to a one-digit hour, or standing before a time that lost its hour.
    [InlineData("139 C19:01:12.3456")]
    [InlineData("119 C11:27:24.65")]
    [InlineData("126 C 1 18:04.1177")]
    // Dates and codes without a record prefix.
    [InlineData("DATE 06.12.2026")]
    [InlineData("12/03/2026")]
    [InlineData("2026-12-06")]
    [InlineData("SN 1203456789")]
    // A misread letter touching the hour, or a misread channel letter joined to the hour.
    [InlineData("Pmedr I8:01:00.10")]
    [InlineData("119 G11:27:24.65")]
    [InlineData("119 O11:27:24.65")]
    public void NeverReadsAChannelDigitDateOrCodeAsATime(string text)
    {
        var decisions = AlgeReceiptRows.DecideRows([[text, text, text]], null);
        Assert.Null(decisions[0].Proposed);
    }

    [Fact]
    public void AChannelAfterAnIllegibleSequenceStillTakesPartInTheChannelCheck()
    {
        var decisions = AlgeReceiptRows.DecideRows([["I39 C0 13:28:16.8341", "139 C1 13:28:16.8341", "139 C1 13:28:16.8341"]], null);
        Assert.Null(decisions[0].Proposed);
        decisions = AlgeReceiptRows.DecideRows([["I39 C1M 13:28:16.8341", "139 C1 13:28:16.8341"]], null);
        Assert.Equal(1, decisions[0].Proposed?.Channel);
    }

    [Fact]
    public void ALowercaseChannelStillTakesPartInTheChannelCheck()
    {
        var decisions = AlgeReceiptRows.DecideRows([["139 c0 13:28:16.8341", "139 C1 13:28:16.8341", "139 C1 13:28:16.8341"]], null);
        Assert.Null(decisions[0].Proposed);
    }

    [Fact]
    public void ADigitShapeVetoStopsAnAgreedProposal()
    {
        var decisions = AlgeReceiptRows.DecideRows([["1 C0 13:00:00.10", "1 C0 13:00:00.10"], ["2 C0 13:00:01.20", "2 C0 13:00:01.20"]], null,
            (row, digits) => row == 1 && digits == "13000120");
        Assert.NotNull(decisions[0].Proposed);
        Assert.Null(decisions[1].Proposed);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Digit reader reads a digit differently", decisions[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void DigitReaderNeverSettlesAChannelDispute()
    {
        string[][] agreed = [["1 C0 13:00:00.1000", "1 C0 13:00:00.1000"], ["2 C1 13:01:00.2000", "2 C1 13:01:00.2000"],
            ["3 C0 13:02:00.3000", "3 C0 13:02:00.3000"]];
        var decisions = AlgeReceiptRows.DecideRows([.. agreed, ["4 C1 13:03:16.8341", "4 C0 13:03:16.6341"]],
            [null, null, null, "1303168341"]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Readings disagree on channel", decisions[3].Text, StringComparison.Ordinal);
        Assert.Null(decisions[3].Proposed);
    }

    [Fact]
    public void ATimestampBesideARecordMakesTheRowAConflict()
    {
        var texts = AlgeReceiptRows.Decide([["13:28:15.1234 139 C0 13:28:16.8341", "13:28:15.1234 139 C0 13:28:16.8341"]]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Several timestamps", texts[0], StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsReviewMarkersAndRejectsRowsWithSeveralTimestamps()
    {
        var clipped = TimingEvidenceMatching.OcrReviewRequiredPrefix + "Text touches the image boundary: 12 C1 12:11:23.45";
        var texts = AlgeReceiptRows.Decide([[clipped], ["12:00:00.10 12:00:01.20", "12:00:00.10 12:00:01.20"], ["no timestamp here"]]);
        Assert.Equal(clipped, texts[0]);
        Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Several timestamps", texts[1], StringComparison.Ordinal);
        Assert.Equal("no timestamp here", texts[2]);
    }
}
