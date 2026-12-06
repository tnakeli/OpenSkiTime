using System.Globalization;
using System.Text.RegularExpressions;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Recognition;

/// <summary>One complete reading of a printed ALGE receipt record: time of day and, when printed legibly, channel.</summary>
public sealed record AlgeReceiptReading(string? Sequence, int? Channel, string Clock, string Fraction)
{
    public string Time => Clock[..2] + ":" + Clock[2..4] + ":" + Clock[4..6] + "." + Fraction;
}

/// <summary>The decision for one physical row: the text to keep, and the proposed record when there is one.</summary>
public sealed record AlgeReceiptDecision(string Text, AlgeReceiptReading? Proposed);

/// <summary>
/// Turns several independent OCR readings of each physical receipt row into either one proposed
/// record or a review marker. Recognition only proposes; the operator verifies every value.
/// A value is proposed only when its fractional precision matches the receipt, its time keeps the printed
/// (chronological) order, and either at least two OCR readings agree exactly with none disagreeing, or the
/// independent digit reader agrees exactly with OCR readings that outnumber every other OCR value.
/// The digit reader can also veto: if it disagrees with otherwise unanimous OCR readings, the row needs review.
/// </summary>
public static partial class AlgeReceiptRows
{
    public const int MinimumAgreeingReadings = 2;
    private const int MinimumRowsForReceiptPrecision = 3;
    // Thermal printers render ':' and '.' as faint dots. OCR reports them as these characters,
    // as spaces, or drops them. Digits are never inferred: only separators are tolerated.
    private const string Separators = " \t:.,;'`°·/\\-‘’\"";
    [GeneratedRegex(@"(?:^|[ \t])(?<sequence>[0-9]{1,6})[ \t.]*(?<channel>[Cc€][01OoIil]{1,2})[Mm]?(?<rest>(?:[ \t].*)?)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex RecordPrefix();
    [GeneratedRegex(@"(?:^|[^\p{L}\p{N}])[Cc€](?<channel>[01OoIil]{1,2})[Mm]?$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingChannel();
    [GeneratedRegex(@"^[ 	]*[0-9][ 	]+(?<time>[0-9]{2}.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelDigitThenTime();

    /// <summary>
    /// Reads one OCR alternative as a complete ALGE record: sequence, channel, then hour, minute, second and
    /// 1-7 fractional digits. Digit groups that the separators still divide must be exactly those fields
    /// (hour of one or two digits). Only lost separators may join groups, and only at field boundaries of a
    /// two-digit hour: a joined group never splits a field, and an extra or missing digit group is rejected.
    /// </summary>
    public static AlgeReceiptReading? ParseRecord(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var match = RecordPrefix().Match(text.Trim());
        if (!match.Success) { return null; }
        if (ParseTimeAfterChannel(match.Groups["rest"].Value) is not { } time) { return null; }
        return new(match.Groups["sequence"].Value, ChannelOf(match.Groups["channel"].Value[1..]), time.Clock, time.Fraction);
    }

    private static int? ChannelOf(string digits) =>
        digits.All(c => c is '0' or 'O' or 'o') ? 0 : digits.All(c => c is '1' or 'I' or 'i' or 'l') ? 1 : null;

    // The time field after a channel. A single digit may stand between them ("C 3 13:18:04.1177", "CO 3 13:31:06.2664":
    // the channel digit or the M read apart). It is accepted only before a time with a two-digit hour, so the single
    // digit can never be part of the hour; it is not used.
    private static (string Clock, string Fraction)? ParseTimeAfterChannel(string rest) => ParseTime(rest) ?? ParseTimeAfterDetachedDigit(rest);

    // The single digit is never used. The time after it must show its hour boundary and its fraction boundary, so
    // that a time that lost its hour ("1 18:04.1177": minute, second and fraction) is not read as a shifted time.
    private static (string Clock, string Fraction)? ParseTimeAfterDetachedDigit(string rest)
    {
        if (ChannelDigitThenTime().Match(rest) is not { Success: true } split) { return null; }
        var time = split.Groups["time"].Value;
        var groups = time.Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        return groups.Length >= 3 && groups[0].Length == 2 && groups[..^1].Sum(x => x.Length) == 6 ? ParseTime(time) : null;
    }

    private static int FieldGroups(string time) => time.Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries).Length;

    // Reads the time field of a record: digits and separators only, in exactly the field structure described above.
    private static (string Clock, string Fraction)? ParseTime(string rest)
    {
        if (rest.Any(c => !char.IsAsciiDigit(c) && !Separators.Contains(c, StringComparison.Ordinal))) { return null; }
        var groups = rest.Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        string hour, minute, second, fraction;
        if (groups.Length == 4)
        {
            if (groups[0].Length is < 1 or > 2 || groups[1].Length != 2 || groups[2].Length != 2 || groups[3].Length > 7) { return null; }
            (hour, minute, second, fraction) = (groups[0].PadLeft(2, '0'), groups[1], groups[2], groups[3]);
        }
        else if (groups.Length is >= 1 and <= 3)
        {
            // Every group boundary must fall between hour|minute, minute|second or second|fraction.
            var end = 0;
            foreach (var group in groups[..^1])
            {
                end += group.Length;
                if (end is not (2 or 4 or 6)) { return null; }
            }
            var digits = string.Concat(groups);
            if (digits.Length is < 7 or > 13) { return null; }
            (hour, minute, second, fraction) = (digits[..2], digits[2..4], digits[4..6], digits[6..]);
        }
        else { return null; }
        if (!TimingTime.TryTimeOfDay(hour + ":" + minute + ":" + second + "." + fraction, out _, out _)) { return null; }
        return (hour + minute + second, fraction);
    }

    /// <summary>
    /// Reads any alternative into a time-of-day reading: a complete ALGE record, or, when the sequence and channel
    /// are illegible, the time field that ends the text, with the same field structure. A recognizable record whose
    /// time field is damaged gives no reading: its legible part is never read as a shorter or shifted time.
    /// Several timestamps in one alternative are a conflict; timestamp text that is not a complete time field
    /// (for example a damaged record) is a dissent: it gives no reading and stops the row from being proposed.
    /// </summary>
    private static (AlgeReceiptReading? Reading, bool Conflict, bool Damaged, bool Unanchored) Read(string text)
    {
        // A row already marked for review (for example clipped at the image edge) is never read again.
        if (text.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal)) { return (null, false, false, false); }
        var unanchored = false;
        var stamps = TimingEvidenceMatching.ParseLine("row", text, new DateOnly(2000, 1, 1));
        var trimmed = text.Trim();
        var reading = ParseRecord(trimmed);
        if (reading is null && !RecordPrefix().IsMatch(trimmed))
        {
            var start = trimmed.Length;
            while (start > 0 && (char.IsAsciiDigit(trimmed[start - 1]) || Separators.Contains(trimmed[start - 1], StringComparison.Ordinal))) { start--; }
            var run = trimmed[start..];
            // Without a legible record prefix, the text must show its field structure: after a channel letter the
            // channel digit stands apart from the time (the digit is never taken as an hour digit), and otherwise
            // all four time fields are separated, so that dates ("06.12.2026") and codes are never read as times.
            // The time must start a word: a letter touching it may be a misread digit of the hour.
            var time = start > 0 && trimmed[start - 1] is 'C' or 'c' or '€' ? ParseTimeAfterDetachedDigit(run)
                : run.Length > 0 && (start == 0 || char.IsWhiteSpace(run[0])) && FieldGroups(run) == 4 ? ParseTime(run) : null;
            // A legible channel before the time still takes part in the channel check: a channel word, or the
            // channel letter followed by the digit standing apart.
            var channelMatch = TrailingChannel().Match(trimmed[..start]);
            int? channel = channelMatch.Success ? ChannelOf(channelMatch.Groups["channel"].Value)
                : start > 0 && trimmed[start - 1] is 'C' or 'c' or '€' && run.TrimStart() is { Length: > 0 } digit ? ChannelOf(digit[..1]) : null;
            if (time is { } value)
            {
                reading = new(null, channel, value.Clock, value.Fraction);
                // Without a channel letter the time cannot be told from a time that lost its hour and kept the
                // sequence number ("14 28:16.8341"): such a reading is never a vote, only a check (see DecideRows).
                unanchored = channel is null && !(start > 0 && trimmed[start - 1] is 'C' or 'c' or '€');
            }
        }
        if (reading is null) { return stamps.Count > 1 ? (null, true, false, false) : (null, false, stamps.Count == 1, false); }
        // Another timestamp elsewhere in the same text (for example beside the record) is a conflict.
        var own = TimingTime.TryTimeOfDay(reading.Time, out var ticks, out _) ? new DateTime(2000, 1, 1).Ticks + ticks : (long?)null;
        return stamps.Any(x => x.Ticks != own) ? (null, true, false, false) : (reading, false, false, unanchored);
    }

    /// <summary>
    /// Decides every physical row. <paramref name="rows"/> are in printed (top-to-bottom) order; each holds the
    /// OCR alternatives of that row, the first being the segmentation text. Returns one output text per row:
    /// a canonical record, a review marker with all alternatives, or the unchanged first text when no
    /// alternative contains a timestamp.
    /// </summary>
    public static IReadOnlyList<string> Decide(IReadOnlyList<IReadOnlyList<string>> rows) =>
        DecideRows(rows, null).Select(x => x.Text).ToArray();

    /// <summary>
    /// Decides every row; <paramref name="independentDigits"/> optionally gives, per row, the time digits
    /// (HHMMSS followed by the fraction) read by an independent reader such as <see cref="ReceiptGlyphReader"/>.
    /// </summary>
    public static IReadOnlyList<AlgeReceiptDecision> DecideRows(IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<string?>? independentDigits, Func<int, string, bool>? contradicts = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (independentDigits is not null && independentDigits.Count != rows.Count)
        { throw new ArgumentException("Give one independent reading slot per row.", nameof(independentDigits)); }
        var readings = rows.Select(row => row.Select(Read).ToArray()).ToArray();
        // The receipt prints one fixed precision. Learn it from rows whose readings agree, so that a lost
        // or invented fractional digit cannot pass as a different (coarser or finer) precision.
        // Only rows that could be proposed on their own count: no conflict and at least two complete readings that
        // agree on time and channel. A tie between precisions leaves the precision unknown (nothing is filtered).
        var precisions = readings.Where(row => !row.Any(x => x.Conflict || x.Damaged))
            .Select(row => row.Where(x => x.Reading is not null && !x.Unanchored).Select(x => x.Reading!).ToArray())
            .Where(row => row.Length >= MinimumAgreeingReadings && row.Select(x => x.Time).Distinct(StringComparer.Ordinal).Count() == 1
                && row.Where(x => x.Channel is not null).Select(x => x.Channel).Distinct().Count() <= 1)
            .Select(row => row[0].Fraction.Length).ToArray();
        var ranked = precisions.GroupBy(x => x).Select(g => (Digits: g.Key, Rows: g.Count())).OrderByDescending(x => x.Rows).ToArray();
        int? precision = precisions.Length >= MinimumRowsForReceiptPrecision && (ranked.Length == 1 || ranked[0].Rows > ranked[1].Rows)
            ? ranked[0].Digits : null;
        var decisions = new (string Text, AlgeReceiptReading? Accepted)[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var alternatives = rows[i];
            var values = readings[i].Where(x => x.Reading is not null && !x.Unanchored).Select(x => x.Reading!).ToArray();
            var unanchoredValues = readings[i].Where(x => x.Reading is not null && x.Unanchored).Select(x => x.Reading!).ToArray();
            string Review(string reason) => TimingEvidenceMatching.OcrReviewRequiredPrefix + reason + ": "
                + string.Join(" | ", alternatives.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal));
            if (readings[i].Any(x => x.Conflict)) { decisions[i] = (Review("Several timestamps in one row"), null); continue; }
            if (readings[i].Any(x => x.Damaged)) { decisions[i] = (Review("Incomplete or damaged record"), null); continue; }
            if (values.Length == 0 && unanchoredValues.Length > 0) { decisions[i] = (Review("No record prefix"), null); continue; }
            if (values.Length == 0) { decisions[i] = (alternatives.Count > 0 ? alternatives[0] : "", null); continue; }
            // Channels are compared across every complete reading, before any narrowing: the digit reader reads
            // only the time, and a reading's channel stays evidence even when its time is incomplete.
            var channels = values.Where(x => x.Channel is not null).Select(x => x.Channel).Distinct().ToArray();
            if (channels.Length > 1) { decisions[i] = (Review("Readings disagree on channel"), null); continue; }
            // A reading with a different number of fractional digits than the receipt prints has lost or gained
            // a digit. It is structurally incomplete and is not a vote, like text the record format rejects.
            // A reading that lost or gained fractional digits is not a vote, but it is still evidence: the accepted
            // value must agree with what it did read (checked before acceptance below).
            AlgeReceiptReading[] setAside = [];
            if (precision is { } printed && values.Any(x => x.Fraction.Length == printed))
            {
                setAside = values.Where(x => x.Fraction.Length != printed).ToArray();
                values = values.Where(x => x.Fraction.Length == printed).ToArray();
            }
            var independent = independentDigits?[i] is { } read && precision is { } size && read.Length == 6 + size && read.All(char.IsAsciiDigit)
                ? read[..6] + "." + read[6..] : null;
            var distinct = values.Select(x => x.Time).Distinct(StringComparer.Ordinal).ToArray();
            if (independent is not null && (distinct.Length > 1 || values.Length < MinimumAgreeingReadings))
            {
                // The digit reader settles a dispute only together with OCR readings that are not outvoted.
                var supporting = values.Where(x => x.Time.Replace(":", "", StringComparison.Ordinal) == independent).ToArray();
                var strongestOther = values.Where(x => x.Time.Replace(":", "", StringComparison.Ordinal) != independent)
                    .GroupBy(x => x.Time, StringComparer.Ordinal).Select(g => g.Count()).DefaultIfEmpty(0).Max();
                if (supporting.Length == 0 || supporting.Length < strongestOther)
                { decisions[i] = (Review("Readings disagree; digit reader " + Format(independent)), null); continue; }
                values = supporting; distinct = [supporting[0].Time];
            }
            else if (independent is not null && independent != values[0].Time.Replace(":", "", StringComparison.Ordinal))
            { decisions[i] = (Review("Digit reader reads " + Format(independent)), null); continue; }
            if (distinct.Length > 1) { decisions[i] = (Review("Readings disagree"), null); continue; }
            if (values.Length < MinimumAgreeingReadings && independent is null) { decisions[i] = (Review("Only one complete reading"), null); continue; }
            if (setAside.Any(x => !Compatible(x, values[0])) || unanchoredValues.Any(x => x.Time != values[0].Time))
            { decisions[i] = (Review("Readings disagree"), null); continue; }
            if (precision is { } digits && values[0].Fraction.Length != digits)
            { decisions[i] = (Review("Fraction precision differs from the receipt"), null); continue; }
            // An independent digit-shape check can stop, but never make, a proposal.
            if (contradicts?.Invoke(i, values[0].Clock + values[0].Fraction) == true)
            { decisions[i] = (Review("Digit reader reads a digit differently"), null); continue; }
            var sequences = values.Where(x => x.Sequence is not null).Select(x => x.Sequence).Distinct(StringComparer.Ordinal).ToArray();
            var accepted = values[0] with { Sequence = sequences.Length == 1 ? sequences[0] : null, Channel = channels.Length == 1 ? channels[0] : null };
            decisions[i] = (Canonical(accepted), accepted);
        }
        // Records print in impulse order. A misread hour, minute or second that breaks the order is rejected:
        // keep the longest chronological subsequence of proposed rows and send the rest to review.
        var proposed = Enumerable.Range(0, rows.Count).Where(i => decisions[i].Accepted is not null).ToArray();
        var ordered = PrintedOrder(proposed.Select(i => decisions[i].Accepted!).ToArray());
        for (var k = 0; k < proposed.Length; k++)
        {
            if (ordered.Contains(k)) { continue; }
            var i = proposed[k];
            decisions[i] = (TimingEvidenceMatching.OcrReviewRequiredPrefix + "Out of printed time order: " + decisions[i].Text
                + " | " + string.Join(" | ", rows[i].Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal)), null);
        }
        return decisions.Select(x => new AlgeReceiptDecision(x.Text, x.Accepted)).ToArray();
    }

    private static string Format(string digits) => digits[..2] + ":" + digits[2..4] + ":" + digits[4..];

    // The same clock, and fractions that differ only by lost or extra digits (one is a subsequence of the other).
    private static bool Compatible(AlgeReceiptReading partial, AlgeReceiptReading full) => partial.Clock == full.Clock
        && (IsSubsequence(partial.Fraction, full.Fraction) || IsSubsequence(full.Fraction, partial.Fraction));

    private static bool IsSubsequence(string part, string whole)
    {
        var k = 0;
        foreach (var c in whole) { if (k < part.Length && part[k] == c) { k++; } }
        return k == part.Length;
    }

    private static string Canonical(AlgeReceiptReading reading) =>
        (reading.Sequence ?? "?") + (reading.Channel is { } channel ? " C" + channel.ToString(CultureInfo.InvariantCulture) : "") + " " + reading.Time;

    // Rows in printed order may pass midnight once (a session from 23:31 to 01:27). A wrap is accepted only when it
    // keeps strictly more rows in order than no wrap, from at least two evening rows to at least two morning rows,
    // and with every row before it later in the day than every row after it, so that a misread hour cannot pass as
    // the next day on a daytime receipt. Rows kept under every best wrap position are kept.
    private const int MinimumRowsAfterMidnight = 2;
    private const string EarliestRowBeforeMidnight = "180000";
    private const string LatestRowAfterMidnight = "120000";

    private static HashSet<int> PrintedOrder(AlgeReceiptReading[] readings)
    {
        string Key(AlgeReceiptReading x, bool nextDay) => (nextDay ? "1" : "0") + x.Clock + x.Fraction.PadRight(7, '0');
        var plain = LongestNonDecreasing(readings.Select(x => Key(x, false)).ToArray(), out var plainLength);
        HashSet<int>? kept = null; var keptLength = plainLength;
        for (var wrap = 1; wrap < readings.Length; wrap++)
        {
            var keys = readings.Select((x, k) => Key(x, k >= wrap && string.CompareOrdinal(x.Clock, LatestRowAfterMidnight) < 0)).ToArray();
            var chain = LongestNonDecreasing(keys, out var length);
            var before = chain.Where(k => keys[k][0] == '0').ToArray();
            var after = chain.Where(k => keys[k][0] == '1').ToArray();
            // A session is shorter than a day: every row before midnight is later in the day than every row after it.
            if (before.Count(k => string.CompareOrdinal(readings[k].Clock, EarliestRowBeforeMidnight) >= 0) < MinimumRowsAfterMidnight
                || after.Length < MinimumRowsAfterMidnight
                || string.CompareOrdinal(before.Select(k => readings[k].Clock).Order(StringComparer.Ordinal).First(), after.Select(k => readings[k].Clock).Order(StringComparer.Ordinal).Last()) <= 0
                || length < keptLength || length == plainLength) { continue; }
            if (length > keptLength || kept is null) { kept = chain; keptLength = length; }
            else { kept.IntersectWith(chain); }
        }
        return kept ?? plain;
    }

    // Indices of one longest non-decreasing subsequence. Ties between equally long subsequences
    // cannot be resolved from order alone; every element outside all of them goes to review.
    private static HashSet<int> LongestNonDecreasing(string[] keys, out int length)
    {
        var n = keys.Length;
        var forward = new int[n]; var backward = new int[n];
        for (var i = 0; i < n; i++)
        {
            forward[i] = 1;
            for (var j = 0; j < i; j++) { if (string.CompareOrdinal(keys[j], keys[i]) <= 0) { forward[i] = Math.Max(forward[i], forward[j] + 1); } }
        }
        for (var i = n - 1; i >= 0; i--)
        {
            backward[i] = 1;
            for (var j = i + 1; j < n; j++) { if (string.CompareOrdinal(keys[i], keys[j]) <= 0) { backward[i] = Math.Max(backward[i], backward[j] + 1); } }
        }
        var best = n == 0 ? 0 : Enumerable.Range(0, n).Max(i => forward[i] + backward[i] - 1);
        length = best;
        // Keep an element only if it lies on every longest chain's level uniquely: it must belong to some
        // longest chain and no other element of a longest chain may share its position in the chain.
        var onLongest = Enumerable.Range(0, n).Where(i => forward[i] + backward[i] - 1 == best).ToArray();
        return onLongest.GroupBy(i => forward[i]).Where(g => g.Count() == 1).Select(g => g.Single()).ToHashSet();
    }
}
