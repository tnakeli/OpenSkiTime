using System.Text.RegularExpressions;

namespace OpenSkiTime.Recognition.Timy;

/// <summary>Fused reading of one row of one region: per grammar slot a class distribution (averaged over strip variants).</summary>
internal sealed class RowReading
{
    public double Y;
    public List<(int slot, double[] dist)> Slots = new();
    public double W;
    /// <summary>Index of the text line in its region.</summary>
    public int Line;
    /// <summary>
    /// Lowest share of strip weight that agrees on whether an optional slot (the hour tens) is printed: 1 when every
    /// strip agrees, 0.5 when they are split evenly.
    /// </summary>
    public double OptionalAgreement = 1;
    /// <summary>
    /// Lowest, over the slots, of the recogniser's own probability for the best allowed digit (before the slot's
    /// distribution is normalised over its allowed digits), averaged over the strips.
    /// </summary>
    public double DigitSupport = 1;
    /// <summary>Lowest, over the slots, of the share of the digit probability that falls on the slot's allowed digits.</summary>
    public double AllowedShare = 1;
}

internal sealed record TimeCand(double? Sec, string? Text, double Lp);

/// <summary>Sequence level reasoning: pairing left/right rows, line-number inference, monotonic time selection.</summary>
internal static partial class Sequence
{
    private const double P = Layout.P;

    [GeneratedRegex(@"^(\d{1,3})C(\d)M?$")] private static partial Regex LeftRx();

    public static (int ln, int ch, double conf, double chConf)? ReadLeft(RowReading row)
    {
        var s = string.Concat(row.Slots.Select(x => ConstrainedCtc.Chars[ArgMax(x.dist)]));
        var m = LeftRx().Match(s);
        if (!m.Success) return null;
        double conf = 1; foreach (var x in row.Slots) conf *= x.dist.Max();
        var chd = row.Slots.First(x => x.slot == ConstrainedCtc.ChannelSlot).dist;
        return (int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), conf, chd.Max());
    }

    private static int ArgMax(double[] d) { int b = 0; for (int i = 1; i < d.Length; i++) if (d[i] > d[b]) b = i; return b; }

    public static List<TimeCand> CandidatesTime(RowReading row, int K = 20)
    {
        var opts = new List<List<(char ch, double lp)>>();
        foreach (var (_, d) in row.Slots)
        {
            var top = Enumerable.Range(0, d.Length).OrderByDescending(i => d[i]).Take(3).ToList();
            var o = top.Where(c => d[c] > 0.05).Select(c => (ConstrainedCtc.Chars[c], Math.Log(Math.Max(d[c], 1e-6)))).ToList();
            if (o.Count == 0) o.Add((ConstrainedCtc.Chars[top[0]], Math.Log(Math.Max(d[top[0]], 1e-6))));
            opts.Add(o);
        }
        var beams = new List<(string s, double lp)> { ("", 0.0) };
        foreach (var o in opts)
        {
            var nb = new List<(string s, double lp)>();
            foreach (var (s, lp) in beams) foreach (var (c, l) in o) nb.Add((s + c, lp + l));
            beams = nb.OrderByDescending(b => b.lp).Take(K).ToList();   // stable, like Python's sorted
        }
        int nf = row.Slots.Count(x => x.slot >= ConstrainedCtc.FirstFractionSlot);
        var outp = new List<TimeCand>();
        foreach (var (s, lp) in beams)
            if (ParseTime(s, nf) is (double sec, string text)) outp.Add(new TimeCand(sec, text, lp));
        return outp;
    }

    /// <summary>Digits "HMMSSf…" or "HHMMSSf…" with <paramref name="nf"/> fraction digits -> seconds and "HH:MM:SS.f…".</summary>
    public static (double sec, string text)? ParseTime(string s, int nf)
    {
        int hl = s.Length - 4 - nf;
        if (nf < 1 || hl < 1 || hl > 2 || !s.All(char.IsAsciiDigit)) return null;
        int h = int.Parse(s[..hl], System.Globalization.CultureInfo.InvariantCulture), mm = int.Parse(s.AsSpan(hl, 2), System.Globalization.CultureInfo.InvariantCulture), ss = int.Parse(s.AsSpan(hl + 2, 2), System.Globalization.CultureInfo.InvariantCulture);
        if (h > 23 || mm > 59 || ss > 59) return null;
        string fr = s[(hl + 4)..];
        return (h * 3600 + mm * 60 + ss + int.Parse(fr, System.Globalization.CultureInfo.InvariantCulture) / Math.Pow(10, nf), $"{h:00}:{s.Substring(hl, 2)}:{s.Substring(hl + 2, 2)}.{fr}");
    }

    private static readonly double LogFloor = Math.Log(1e-3);

    private static double DigitLp(double[] d, char ch) => Math.Max(Math.Log(Math.Max(d[ConstrainedCtc.Chars.IndexOf(ch)], 1e-9)), LogFloor);

    /// <summary>Log-probability of a digit string under the row's slot distributions (with a floor for unseen digits).</summary>
    public static double? ScoreTime(RowReading row, string s)
    {
        var sl = row.Slots;
        bool hasTens = sl.Any(x => x.slot == 0);
        if (s.Length == sl.Count) return sl.Zip(s).Sum(p => DigitLp(p.First.dist, p.Second));
        if (s.Length == sl.Count + 1 && !hasTens)
            return sl.Zip(s[1..]).Sum(p => DigitLp(p.First.dist, p.Second)) + (s[0] != '0' ? LogFloor : -1.0);
        if (s.Length + 1 == sl.Count && hasTens)
            return sl.Skip(1).Zip(s).Sum(p => DigitLp(p.First.dist, p.Second)) - 1.0;
        return null;
    }

    /// <summary>Adds candidates that reuse a neighbour's HH:MM with this row's own SS.hh (times on a receipt share prefixes).</summary>
    public static List<List<TimeCand>> ExpandCandidates(List<RowReading> rows, List<List<TimeCand>> baseC)
    {
        var outp = new List<List<TimeCand>>();
        for (int i = 0; i < rows.Count; i++)
        {
            var cands = new Dictionary<string, TimeCand>();
            foreach (var c in baseC[i]) cands.TryAdd(c.Text!, c);
            // neighbour's "HH:MM:" + own "SS.hh", and neighbour's "HH:" + own "MM:SS.hh"
            // (the hour is what gets clipped / smudged most often at the start of the time block)
            var ownTail = baseC[i].Take(3).Select(c => c.Text![6..]).Distinct().ToList();
            var ownTail2 = baseC[i].Take(3).Select(c => c.Text![3..]).Distinct().ToList();
            foreach (var j in new[] { i - 2, i - 1, i + 1, i + 2 })
            {
                if (j < 0 || j >= rows.Count) continue;
                foreach (var c in baseC[j].Take(2))
                foreach (var t in ownTail.Select(tl => c.Text![..6] + tl).Concat(ownTail2.Select(tl => c.Text![..3] + tl)))
                {
                    if (cands.ContainsKey(t)) continue;
                    var lp = ScoreTime(rows[i], t.Replace(":", "").Replace(".", ""));
                    if (lp == null) continue;
                    var parts = t.Split(':');
                    cands[t] = new TimeCand(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) * 3600 + int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) * 60 +
                                            double.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture), t, lp.Value);
                }
            }
            outp.Add(cands.Values.OrderByDescending(c => c.Lp).ToList());
        }
        return outp;
    }

    /// <summary>One candidate per row: times non-decreasing (a midnight wrap is allowed with a penalty), mild small-gap prior.</summary>
    /// <summary>Weight of the log-uniform prior on the time between consecutive rows (1.0 = density ∝ 1/(gap + 1 min)).</summary>
    private const double GapWeight = 1.0;

    public static List<TimeCand?> TimeDp(List<List<TimeCand>> candsList, double wrapPen = 10.0)
    {
        int n = candsList.Count;
        var states = new List<List<(double score, int prev, TimeCand c)>>();
        List<(double score, int prev, TimeCand c)>? prev = null;
        foreach (var cands in candsList)
        {
            var cl = cands.Count > 0 ? cands : new List<TimeCand> { new(null, null, -20.0) };
            var cur = new List<(double, int, TimeCand)>();
            foreach (var c in cl)
            {
                double best = -1e18; int bj = -1;
                if (prev == null) { best = c.Lp; }
                else
                {
                    for (int j = 0; j < prev.Count; j++)
                    {
                        var (ps, _, pc) = prev[j];
                        double s;
                        if (c.Sec == null || pc.Sec == null) s = ps + c.Lp;
                        else
                        {
                            double gap = c.Sec.Value - pc.Sec.Value, pen = 0;
                            if (gap < 0)
                            {
                                if (gap < -6 * 3600) { gap += 86400; pen = wrapPen; }
                                else continue;
                            }
                            s = ps + c.Lp - pen - GapWeight * Math.Log(1 + gap / 60.0);
                        }
                        if (s > best) { best = s; bj = j; }
                    }
                }
                if (best > -1e17) cur.Add((best, bj, c));
            }
            if (cur.Count == 0 && prev != null)
            {
                int am = 0; for (int j = 1; j < prev.Count; j++) if (prev[j].score > prev[am].score) am = j;
                foreach (var c in cl) cur.Add((prev[am].score + c.Lp - 10, am, c));
            }
            states.Add(cur); prev = cur;
        }
        var outp = new TimeCand?[n];
        if (n == 0) return outp.ToList();
        int k = 0; var last = states[^1];
        for (int j = 1; j < last.Count; j++) if (last[j].score > last[k].score) k = j;
        for (int i = n - 1; i >= 0; i--)
        {
            outp[i] = states[i][k].c.Text == null ? null : states[i][k].c;
            k = states[i][k].prev;
        }
        return outp.ToList();
    }

    /// <summary>
    /// Final check of the chosen times in printed order (ticks within the day). Records print in impulse order; one
    /// midnight wrap is accepted only from two evening rows (18:00 or later) to two rows before 06:00. Every row on
    /// either side of a backward step is flagged (which side was misread is unknown); a forward gap of more than nine
    /// hours (a misread hour tens digit) flags every row. Rows this check rejects are left out and the check repeated.
    /// </summary>
    public static (int[] day, bool[] broken) CheckOrder(IReadOnlyList<long> ticks, IReadOnlyList<bool>? trusted = null)
    {
        // A row this check rejects must not anchor a wrap or bridge a gap either: repeat until nothing new is rejected.
        var use = Enumerable.Range(0, ticks.Count).Select(i => trusted is null || trusted[i]).ToArray();
        var rejected = new bool[ticks.Count];
        while (true)
        {
            var (day, broken) = CheckOrderOnce(ticks, use);
            bool more = false;
            for (int i = 0; i < ticks.Count; i++)
            {
                if (!broken[i]) continue;
                rejected[i] = true;
                if (use[i]) { use[i] = false; more = true; }
            }
            if (!more) return (day, rejected);
        }
    }

    private static (int[] day, bool[] broken) CheckOrderOnce(IReadOnlyList<long> ticks, bool[] trusted)
    {
        const long H = TimeSpan.TicksPerHour, Day = TimeSpan.TicksPerDay;
        int n = ticks.Count;
        var day = new int[n];
        bool[] broken;
        // Only rows that would be proposed take part: a row already sent to review may be garbled, so it neither
        // sends other rows to review nor anchors a midnight wrap.
        var idx = Enumerable.Range(0, n).Where(i => trusted[i]).ToList();
        int m = idx.Count;
        var wraps = Enumerable.Range(1, Math.Max(0, m - 1)).Where(j => ticks[idx[j]] < ticks[idx[j - 1]] - 6 * H).ToList();
        int wrapAt = -1;
        if (wraps.Count == 1)
        {
            int w = wraps[0];
            // two evening rows before, two rows before 06:00 after, and every later row earlier in the day than the
            // last evening row (a receipt spans less than a day)
            bool evening = w >= 2 && ticks[idx[w - 1]] >= 18 * H && ticks[idx[w - 2]] >= 18 * H;
            bool morning = w + 1 < m && ticks[idx[w]] < 6 * H && ticks[idx[w + 1]] < 6 * H;
            bool withinDay = Enumerable.Range(w, m - w).All(j => ticks[idx[j]] < ticks[idx[w - 1]]);
            if (evening && morning && withinDay) wrapAt = w;
        }
        bool[] Flag(int wrap)
        {
            var b = new bool[n];
            var t = new long[m];
            for (int j = 0; j < m; j++) t[j] = ticks[idx[j]] + (wrap >= 0 && j >= wrap ? Day : 0);
            for (int j = 1; j < m; j++)
            {
                if (t[j] < t[j - 1])
                {
                    for (int k = 0; k < j; k++) if (t[k] > t[j]) b[idx[k]] = true;
                    for (int l = j; l < m; l++) if (t[l] < t[j - 1]) b[idx[l]] = true;
                }
                else if (t[j] - t[j - 1] > 9 * H)
                {
                    // a lost or extra hour tens digit makes a step of about ten hours; either side may be the misread one
                    for (int k = 0; k < m; k++) b[idx[k]] = true;
                }
            }
            return b;
        }
        broken = Flag(wrapAt);
        // a wrap whose anchor rows are themselves out of order is no wrap: check again with a plain backward step
        if (wrapAt >= 0 && new[] { wrapAt - 2, wrapAt - 1, wrapAt, wrapAt + 1 }.Any(j => broken[idx[j]]))
        {
            wrapAt = -1;
            broken = Flag(wrapAt);
        }
        if (wrapAt >= 0)
        {
            // rows in review after the wrap belong to the next day as well (those between the last evening row and the
            // first morning row when they are early in the day)
            for (int i = idx[wrapAt - 1] + 1; i < n; i++)
                if (i >= idx[wrapAt] || ticks[i] < ticks[idx[wrapAt - 1]] - 6 * H) day[i] = 1;
        }
        return (day, broken);
    }

    /// <summary>
    /// The recogniser hardly sees the separators, so "12:10:23.45" and "1:21:02.345" fit the same digits. True when
    /// every time also reads as a valid time with <paramref name="alternative"/> decimals instead.
    /// </summary>
    public static bool AlternativeFormatFits(IReadOnlyList<string> times, int alternative)
    {
        if (times.Count == 0 || alternative is < 1 or > 4) return false;
        foreach (var text in times)
        {
            var digits = text.Replace(":", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal);
            // a leading '0' may be the padding of a one-digit hour or a printed hour tens digit: either may hold
            if (ParseTime(digits, alternative) is null && (!digits.StartsWith('0') || ParseTime(digits[1..], alternative) is null)) return false;
        }
        return true;
    }

    /// <summary>Needleman-Wunsch alignment of left and right rows by y (local column offset removed, at most half a row apart).</summary>
    public static List<(int l, int r)> Pair(List<RowReading> L, List<RowReading> R)
    {
        var outp = new List<(int, int)>();
        if (L.Count == 0 || R.Count == 0) return outp;
        // offset between the columns, followed along the receipt (the paper may curl): median of the nearest-row
        // offsets of the neighbouring left rows
        var near = L.Select(a => R.MinBy(b => Math.Abs(b.Y - a.Y))!.Y - a.Y).ToList();
        var dyAt = Enumerable.Range(0, L.Count).Select(i => Stats.Median(near.Skip(Math.Max(0, Math.Min(i - 4, L.Count - 9))).Take(9).ToList())).ToArray();
        int n = L.Count, m = R.Count;
        var Dm = new double[n + 1, m + 1]; var bt = new int[n + 1, m + 1];
        for (int j = 0; j <= m; j++) Dm[0, j] = j;
        for (int i = 0; i <= n; i++) Dm[i, 0] = i;
        for (int i = 1; i <= n; i++)
        for (int j = 1; j <= m; j++)
        {
            double c = Math.Abs(R[j - 1].Y - L[i - 1].Y - dyAt[i - 1]) / P;
            // rows of one record are at the same height: a pair half a row apart or more joins two different rows
            double mc = c < 0.5 ? 0.3 * c : 5.0;
            double o0 = Dm[i - 1, j - 1] + mc, o1 = Dm[i - 1, j] + 1.0, o2 = Dm[i, j - 1] + 1.0;
            int k = 0; double v = o0;
            if (o1 < v) { v = o1; k = 1; }
            if (o2 < v) { v = o2; k = 2; }
            Dm[i, j] = v; bt[i, j] = k;
        }
        int ii = n, jj = m;
        while (ii > 0 && jj > 0)
        {
            int k = bt[ii, jj];
            if (k == 0) { outp.Add((ii - 1, jj - 1)); ii--; jj--; }
            else if (k == 1) ii--; else jj--;
        }
        outp.Reverse();
        return outp;
    }

    /// <summary>Line numbers are sequential: Viterbi over the offset c (LN_i = i + c, c non-decreasing) against the read numbers.</summary>
    public static int[] InferLineNumbers(List<(int? ln, double conf)> reads)
    {
        int n = reads.Count;
        var obs = new List<int>();
        for (int i = 0; i < n; i++) if (reads[i].ln != null) obs.Add(reads[i].ln!.Value - i);
        if (obs.Count == 0) return Enumerable.Range(1, n).ToArray();
        int lo = obs.Min(), hi = obs.Max();
        int R = hi - lo + 1;
        var V = new double[R];
        var bp = new int[n, R];
        for (int i = 0; i < n; i++)
        {
            var (r, cf) = reads[i];
            var nv = new double[R];
            for (int ci = 0; ci < R; ci++)
            {
                int c = lo + ci;
                double em = r != null && r == i + c ? 0.0 : (r != null ? 1.0 + 2 * cf : 0.5);
                double best = double.MaxValue; int bpi = 0;
                for (int pi = 0; pi <= ci; pi++)
                {
                    double v = V[pi] + (pi == ci ? 0 : 1.5 + 0.2 * (ci - pi));
                    if (v < best) { best = v; bpi = pi; }
                }
                nv[ci] = best + em; bp[i, ci] = bpi;
            }
            V = nv;
        }
        int cc = 0; for (int ci = 1; ci < R; ci++) if (V[ci] < V[cc]) cc = ci;
        var outp = new int[n];
        for (int i = n - 1; i >= 0; i--) { outp[i] = i + lo + cc; cc = bp[i, cc]; }
        return outp;
    }
}
