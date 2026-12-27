using System.Runtime.InteropServices;
using OpenCvSharp;

namespace OpenSkiTime.Recognition.Timy;

/// <summary>Options for <see cref="TimyReceiptReader"/>.</summary>
internal sealed class TimyReaderOptions
{
    /// <summary>Path to the PP-OCRv4 recognition model (ch_PP-OCRv4_rec_infer.onnx). Default: models/ next to the executable.</summary>
    public string? ModelPath { get; set; }

    /// <summary>ONNX Runtime intra-op threads (0 = all cores).</summary>
    public int Threads { get; set; }

    /// <summary>
    /// Rows are first read from the centre strip only; a row whose weakest character probability is below this is re-read
    /// with all <see cref="Offsets"/> and the readings fused (as are rows the sequence solver doubts).
    /// 1.0 = always use all offsets (slowest, most thorough).
    /// </summary>
    public double RefineThreshold { get; set; } = 0.98;

    /// <summary>Maximum strips per ONNX call (on CPU small batches are fastest).</summary>
    public int BatchSize { get; set; } = 5;

    /// <summary>Strips whose network input widths differ at most this much (pixels at 48 px height) share a batch; narrower ones are padded with white.</summary>
    public int BatchWidthTolerance { get; set; }

    /// <summary>Vertical offsets (in line pitches) of the strip variants that are read and fused per row.</summary>
    public double[] Offsets { get; set; } = { -0.15, -0.075, 0.0, 0.075, 0.15 };

    /// <summary>Entries whose confidence is below this are flagged <see cref="TimyEntry.NeedsReview"/>.</summary>
    public double ReviewThreshold { get; set; } = 0.7;

    /// <summary>When set, every strip given to the recogniser is saved there as PNG (for diagnosing new receipt types).</summary>
    public string? DebugDirectory { get; set; }

    /// <summary>Optional diagnostics sink.</summary>
    public Action<string>? Log { get; set; }
}

/// <summary>One printed timing line, e.g. "  12 C1M 13:57:14.14".</summary>
internal sealed record TimyEntry
{
    /// <summary>Running line number printed on the receipt (inferred from the sequence when unreadable or not printed).</summary>
    public int LineNumber { get; init; }
    /// <summary>Channel number (C0 = start, C1 = stop, ...); null when the device prints none or it was unreadable.</summary>
    public int? Channel { get; init; }
    /// <summary>Channel as printed, e.g. "C0" or "C1M" ("" when not available).</summary>
    public string ChannelText { get; init; } = "";
    /// <summary>Time of day as printed (with all printed decimals).</summary>
    public TimeSpan Time { get; init; }
    /// <summary>Time as printed, hour zero padded: "HH:MM:SS.hh" (or as many decimals as the printer gives).</summary>
    public string TimeText { get; init; } = "";
    /// <summary>How many midnights have passed since the first entry (times wrapped from 23:xx to 0x:xx).</summary>
    public int DayOffset { get; init; }
    /// <summary>0..1: how clearly the weakest time digit beat its runner-up (and the channel digit's probability). 1 = clean read.</summary>
    public double Confidence { get; init; }
    /// <summary>The printed line number was read and agrees with the inferred one.</summary>
    public bool LineNumberVerified { get; init; }
    /// <summary>The time differs from the raw OCR best guess: chosen to keep the time sequence consistent.</summary>
    public bool TimeCorrectedBySequence { get; init; }
    /// <summary>Worth a human look: low confidence, corrected by the sequence, or the printed line number did not match.</summary>
    public bool NeedsReview { get; init; }
    /// <summary>Why <see cref="NeedsReview"/> is set (null when it is not).</summary>
    public string? ReviewReason { get; init; }
    /// <summary>Bounds of the printed row in the input image (pixels).</summary>
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    // diagnostics (used for calibrating the review rule)
    internal double TimeConf { get; init; }
    internal double ChConf { get; init; }
    internal double TimeMargin { get; init; }
    internal bool FullRight { get; init; }
    internal double RowWeight { get; init; }

    public override string ToString() =>
        $"{LineNumber,3} {ChannelText} {TimeText}  conf={Confidence:0.00}{(NeedsReview ? "  REVIEW" : "")}{(TimeCorrectedBySequence ? "  (seq)" : "")}";
}

internal sealed class TimyReceiptResult
{
    public IReadOnlyList<TimyEntry> Entries { get; init; } = Array.Empty<TimyEntry>();
    /// <summary>Non-null when the receipt could not be analysed.</summary>
    public string? Error { get; init; }
    /// <summary>Non-null when the result is usable but questionable as a whole (e.g. too low resolution).</summary>
    public string? Warning { get; init; }
    /// <summary>Line pitch of the timestamp table in the input image (pixels).</summary>
    public double LinePitchPx { get; init; }
    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Reads the time stamps printed by ALGE Timy style thermal printers ("NNN CxM HH:MM:SS.hh") from a photo.
/// Offline: OpenCV for layout analysis + PaddleOCR PP-OCRv4 recogniser (ONNX) + grammar/sequence constraints.
/// Create once and reuse (loading the model takes a moment). Read keeps no per-call state on the instance, so concurrent
/// calls are safe, but each call already uses all cores.
/// </summary>
internal sealed class TimyReceiptReader : IDisposable
{
    private readonly PaddleRecognizer _rec;
    private readonly TimyReaderOptions _opt;
    private const double P = Layout.P;

    public TimyReceiptReader(TimyReaderOptions? options = null)
    {
        _opt = options ?? new TimyReaderOptions();
        var path = _opt.ModelPath ?? Path.Combine(AppContext.BaseDirectory, "models", "ch_PP-OCRv4_rec_infer.onnx");
        if (!File.Exists(path)) throw new FileNotFoundException("Recognition model not found", path);
        _rec = new PaddleRecognizer(path, _opt.Threads);
    }

    public TimyReceiptResult Read(string imagePath)
    {
        using var img = Cv2.ImRead(imagePath, ImreadModes.Grayscale);
        if (img.Empty()) return new TimyReceiptResult { Error = $"cannot read image '{imagePath}'" };
        return Read(img);
    }

    public TimyReceiptResult Read(byte[] encodedImage, CancellationToken ct = default)
    {
        using var img = Cv2.ImDecode(encodedImage, ImreadModes.Grayscale);
        if (img.Empty()) return new TimyReceiptResult { Error = "cannot decode image" };
        return Read(img, ct);
    }

    /// <summary>Reads from an OpenCV Mat (grey or BGR).</summary>
    public TimyReceiptResult Read(Mat image, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var gray = new Mat();
        if (image.Channels() == 3) Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        else if (image.Channels() == 4) Cv2.CvtColor(image, gray, ColorConversionCodes.BGRA2GRAY);
        else image.CopyTo(gray);

        // a candidate that yields (almost) nothing was probably a texture, not the table: try the next one
        TimyReceiptResult? best = null;
        foreach (var reg in Regions.Analyze(gray, _opt.Log, ct))
        {
            _opt.Log?.Invoke($"t layout {sw.ElapsedMilliseconds}ms");
            var res = ReadTable(reg, sw, ct);
            int good = res.Entries.Count(e => !e.TimeCorrectedBySequence);
            if (best == null || good > best.Entries.Count(e => !e.TimeCorrectedBySequence)) best = res;
            if (res.Entries.Count >= 3 && good >= 0.5 * res.Entries.Count) break;
            _opt.Log?.Invoke("table candidate rejected");
        }
        return best ?? new TimyReceiptResult { Error = "timestamp table not found", Elapsed = sw.Elapsed };
    }

    private TimyReceiptResult ReadTable(RegionResult reg, System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        double thr = reg.Bh.P995;
        // right strips come from the unmasked ink map: each row is clipped at its own hour position instead
        using var right = new RegionState(reg.Bh, reg.Right, thr, isLeft: false) { Cancel = ct };
        using var left = new RegionState(reg.BhLeft, reg.Left, thr, isLeft: true) { Cancel = ct };
        if (_opt.DebugDirectory is string dbgDir)
        {
            // the cleaned image the strips are cut from (normalised to 24 px line pitch, deskewed, shadows removed)
            Directory.CreateDirectory(dbgDir);
            using var clean8 = new Mat();
            right.Img.ConvertTo(clean8, MatType.CV_8UC1);
            Cv2.ImWrite(Path.Combine(dbgDir, "clean.png"), clean8);
            var b = reg.Box;
            using var crop = new Mat(clean8, new Rect(b.X0, b.Y0, b.X1 - b.X0, b.Y1 - b.Y0));
            Cv2.ImWrite(Path.Combine(dbgDir, "clean_table.png"), crop);
        }
        // the time stamps are what every device prints: they decide whether this is the table at all
        if (!ReadInitial(right)) return new TimyReceiptResult { Error = "no timestamp rows found", Elapsed = sw.Elapsed };
        // a left column rejected on the first pass gives no channels at all
        bool leftUsed = ReadInitial(left);
        var sol = Solve(left, right, leftUsed);
        // safety net: whatever the sequence solver had to fix (and its neighbours) is re-read with all strip offsets
        for (int iter = 0; iter < 2; iter++)
        {
            var (susL, susR) = Suspicious(sol, left, right);
            if (susL.Count + susR.Count == 0) break;
            _opt.Log?.Invoke($"suspicious rows re-read: left {susL.Count}, right {susR.Count}");
            ReadFull(left, susL); ReadFull(right, susR);
            sol = Solve(left, right, leftUsed);
        }
        if (sol.LeftAvailable) ReadOrphanLeft(sol, left, right, reg.Bh, thr);
        _opt.Log?.Invoke($"t recognition+sequence {sw.ElapsedMilliseconds}ms; fully read rows: left {left.Full.Count(f => f)}/{left.Lines.Count}, right {right.Full.Count(f => f)}/{right.Lines.Count}; line numbers {(sol.LeftAvailable ? "read" : "not available")}");

        bool suffixM = left.Grammar.Length > ConstrainedCtc.SuffixSlot;
        // digits only ~4-5 px tall: the recogniser is guessing, whatever its confidence says
        double pitchPx = P / reg.Scale;
        bool lowRes = pitchPx < MinReliablePitchPx;
        var entries = new List<TimyEntry>();
        // the left part of a row sits at the same height as its time (up to the curl of the paper, so compared with
        // the nearby pairs): a pair a row apart joins two different rows
        var paired = Enumerable.Range(0, sol.Rp.Count).Where(i => sol.LeftOf[i] >= 0).ToList();
        double PairDy(int i) => sol.L[sol.LeftOf[i]].Y - sol.Rp[i].Y;
        bool Shifted(int i)
        {
            int at = paired.IndexOf(i);
            var near = paired.Skip(Math.Max(0, at - 4)).Take(9).Select(PairDy).ToList();
            return Math.Abs(PairDy(i) - Stats.Median(near)) > 0.5 * P;
        }
        for (int i = 0; i < sol.Rp.Count; i++)
        {
            var t = sol.Chosen[i];
            if (t?.Text == null) continue;
            var digits = t.Text.Replace(":", "").Replace(".", "");
            // a left column that does not look like 'NNN Cx' on most rows gives no channel
            var rd = sol.LeftAvailable ? sol.Reads[i] : null;
            double tConf = DigitConfidence(sol.Rp[i], digits);
            double margin = DigitMargin(sol.Rp[i], digits);
            // a clean read is 1.0: margin of the weakest time digit, agreement on whether the hour has two digits,
            // probability of the channel digit (the digit floor undone)
            double conf = Math.Min(margin, 2 * sol.Rp[i].OptionalAgreement - 1);
            if (rd != null) conf = Math.Min(conf, rd.Value.chConf * (1 + 10 * DigitFloor) - DigitFloor);
            conf = Math.Clamp(conf, 0, 1);
            bool corrected = sol.IsCorrected(i);
            bool lnOk = rd != null && rd.Value.ln == sol.Lns[i];
            var rl = right.Lines[sol.Rp[i].Line];
            sol.Orphans.TryGetValue(i, out var orphan);
            int xn0 = sol.LeftOf[i] >= 0 ? Math.Min(rl.Xs, left.Lines[sol.L[sol.LeftOf[i]].Line].Xs)
                : orphan.Row != null ? Math.Min(rl.Xs, orphan.Xs) : rl.Xs;
            var (bx, by, bw, bhgt, edge) = ToImage(reg, xn0, rl.Xe, rl.Y - 0.35 * P, rl.Y + 0.35 * P);
            // the analysed area may cut a row inside the photograph as well
            bool cut = rl.Xe >= reg.Box.X1 - 0.8 * P || xn0 <= reg.Box.X0 + 0.8 * P;
            var leftRow = sol.LeftOf[i] >= 0 ? sol.L[sol.LeftOf[i]] : orphan.Row;
            string? reason = lowRes ? "Resolution too low; photograph the receipt closer"
                : edge ? "Row touches the image boundary"
                : cut ? "Row reaches the edge of the analysed receipt area"
                : corrected ? "Time differs from the raw reading; chosen from the neighbouring rows"
                : sol.LeftAvailable && !lnOk ? "Printed row number does not match the sequence"
                : rd != null && sol.LeftOf[i] >= 0 && Shifted(i)
                    ? "Row number and time may come from different rows"
                : conf < _opt.ReviewThreshold || WeakSupport(sol.Rp[i]) || (rd != null && leftRow != null && WeakSupport(leftRow)) ? "Uncertain digits"
                : rd is { ch: > 1 } ? "Channel is not start (C0) or finish (C1)" : null;
            entries.Add(new TimyEntry
            {
                TimeConf = tConf, ChConf = rd?.chConf ?? 0, TimeMargin = margin,
                FullRight = right.Full[sol.Rp[i].Line], RowWeight = sol.Rp[i].W,
                LineNumber = sol.Lns[i],
                Channel = rd?.ch,
                ChannelText = rd == null ? "" : $"C{rd.Value.ch}" + (suffixM ? "M" : ""),
                Time = ToTimeSpan(t.Text),
                TimeText = t.Text,
                Confidence = conf,
                LineNumberVerified = lnOk,
                TimeCorrectedBySequence = corrected,
                // calibrated on degraded copies of the test receipts: these catch ~3/4 of the wrong entries
                NeedsReview = reason != null,
                ReviewReason = reason,
                X = bx, Y = by, Width = bw, Height = bhgt,
            });
        }
        // the sequence decoder may still have kept a row that breaks the printed order, or the receipt's decimals may
        // be open: "12:10:23.45" and "1:21:02.345" are the same digits when the separators are not seen
        var (days, broken) = Sequence.CheckOrder(entries.Select(e => e.Time.Ticks).ToList(), entries.Select(e => !e.NeedsReview).ToList());
        int decimals = right.Grammar.Length - ConstrainedCtc.FirstFractionSlot;
        // rows already sent to review may be garbled: they neither settle the decimals nor anchor a midnight wrap
        var texts = entries.Where((e, i) => !e.NeedsReview && !broken[i]).Select(e => e.TimeText).ToList();
        bool formatOpen = !right.DecimalsMeasured
            && (Sequence.AlternativeFormatFits(texts, decimals - 1) || Sequence.AlternativeFormatFits(texts, decimals + 1));
        for (int i = 0; i < entries.Count; i++)
        {
            string? reason = entries[i].ReviewReason
                ?? (broken[i] ? "Time breaks the printed order" : formatOpen ? "Number of decimals could not be verified" : null);
            entries[i] = entries[i] with { DayOffset = days[i], ReviewReason = reason, NeedsReview = reason != null };
        }
        return new TimyReceiptResult
        {
            Entries = entries, Elapsed = sw.Elapsed, LinePitchPx = pitchPx,
            Warning = lowRes ? $"resolution too low (line pitch {pitchPx:F1} px, need >= {MinReliablePitchPx}): photograph the receipt closer" : null,
        };
    }

    /// <summary>
    /// Time rows whose "NNN Cx" was not found as a line of its own: read it along the time row's own centre line,
    /// continued to the left and cut just before the hour.
    /// </summary>
    private void ReadOrphanLeft(Solution sol, RegionState left, RegionState right, FImage bh, double thr)
    {
        var orphans = Enumerable.Range(0, sol.Rp.Count).Where(i => sol.Reads[i] == null).ToList();
        if (orphans.Count == 0 || left.Lines.Count == 0) return;
        int xsL = (int)Stats.Median(left.Lines.Select(l => (double)l.Xs).ToList());
        var lines = orphans.Select(i =>
        {
            var r = right.Lines[sol.Rp[i].Line];
            int end = r.ClipLeft ?? r.Xs;
            return new TextLine { Yc = r.Yc, X0 = r.X0, Xs = Math.Max(r.X0, Math.Min(xsL, end - (int)(2 * P))), Xe = end, ClipRight = end, Y = r.Y };
        }).ToList();
        using var extra = new RegionState(bh, lines, thr, isLeft: true) { Grammar = left.Grammar, Cancel = left.Cancel };
        var all = Enumerable.Range(0, lines.Count).ToList();
        Recognize(extra, all, _opt.Offsets);
        int found = 0;
        for (int k = 0; k < lines.Count; k++)
        {
            var row = Fuse(extra.Probs[k], extra.Grammar, lines[k].Y, k);
            if (row == null || row.W <= 0.2 || Sequence.ReadLeft(row) is not { } rd) continue;
            sol.Reads[orphans[k]] = rd; sol.Orphans[orphans[k]] = (row, lines[k].Xs); found++;
        }
        if (found > 0) sol.Lns = Sequence.InferLineNumbers(sol.Reads.Select(r => (r?.ln, r?.conf ?? 0)).ToList());
        _opt.Log?.Invoke($"left part read along the time row: {found}/{orphans.Count}");
    }

    /// <summary>Maps a box of the normalised image back to the input image; also tells whether it reaches the image edge.</summary>
    private static (int x, int y, int w, int h, bool edge) ToImage(RegionResult reg, double x0, double x1, double y0, double y1)
    {
        var f = reg.Forward;
        double det = f[0] * f[4] - f[1] * f[3];
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (xn, yn) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
        {
            double dx = xn - f[2], dy = yn - f[5];
            double x = (f[4] * dx - f[1] * dy) / det, y = (-f[3] * dx + f[0] * dy) / det;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        // A photograph may cut a row between two characters, leaving a shorter row that still decodes as a time
        // ("12:10:23." read as "0:12:10.23"): ink ending within about 1.5 character cells of the left or right edge,
        // or half a row of the top or bottom edge, may continue outside the image.
        double side = 0.8 * P / reg.Scale, end = 0.3 * P / reg.Scale;
        bool edge = minX <= side || maxX >= reg.ImageWidth - side || minY <= end || maxY >= reg.ImageHeight - end;
        int ix = (int)Math.Clamp(Math.Floor(minX), 0, reg.ImageWidth - 1), iy = (int)Math.Clamp(Math.Floor(minY), 0, reg.ImageHeight - 1);
        int iw = (int)Math.Clamp(Math.Ceiling(maxX), ix + 1, reg.ImageWidth) - ix, ih = (int)Math.Clamp(Math.Ceiling(maxY), iy + 1, reg.ImageHeight) - iy;
        return (ix, iy, iw, ih, edge);
    }

    /// <summary>
    /// The fused distributions are normalised over each slot's allowed digits, which hides a digit the recogniser
    /// hardly saw (blank or another character dominates) or one it read as a digit the slot does not allow (an '8' in
    /// a minute tens position). On the real test receipts every correctly proposed row but one stays above these.
    /// </summary>
    private const double MinDigitSupport = 0.3, MinAllowedShare = 0.5;

    private static bool WeakSupport(RowReading row) => row.DigitSupport < MinDigitSupport || row.AllowedShare < MinAllowedShare;

    /// <summary>Below this line pitch (pixels in the input image) every entry is flagged for review.</summary>
    public const double MinReliablePitchPx = 10;

    private sealed class Solution
    {
        public List<RowReading> L = new(), R = new();
        /// <summary>Per entry: the time row, the index of its left row in L (-1 = none) and what that left row says.</summary>
        public List<RowReading> Rp = new();
        public List<int> LeftOf = new();
        public List<(int ln, int ch, double conf, double chConf)?> Reads = new();
        /// <summary>Left parts read along the time row (no left line of their own): the reading and where it starts.</summary>
        public Dictionary<int, (RowReading? Row, int Xs)> Orphans = new();
        public bool LeftAvailable;
        public int[] Lns = Array.Empty<int>();
        public List<List<TimeCand>> BaseC = new();
        public List<TimeCand?> Chosen = new();
        public bool IsCorrected(int i) => Chosen[i]?.Text == null || BaseC[i].Count == 0 || BaseC[i][0].Text != Chosen[i]!.Text;
    }

    /// <summary>
    /// Entries are the time rows. Line number / channel come from the left row paired with each (when the device prints
    /// them). Without a partner a time row is kept if it lies inside the table or continues it at the line pitch,
    /// so header lines ("SYNC-TIME ...") do not turn into entries.
    /// </summary>
    /// <summary>Height of a row's fitted centre line at column <paramref name="x"/> (normalised image).</summary>
    private static double YAt(TextLine line, int x) => line.Yc.Length == 0 ? line.Y : line.Yc[Math.Clamp(x - line.X0, 0, line.Yc.Length - 1)];

    private static Solution Solve(RegionState left, RegionState right, bool leftUsed)
    {
        var s = new Solution();
        s.L = !leftUsed ? new() : left.Rows.Where(x => x != null && x.W > 0.2 && Sequence.ReadLeft(x) != null).Select(x => x!).ToList();
        s.R = right.Rows.Where(x => x != null && x.W > 0.2 && Sequence.CandidatesTime(x).Count > 0).Select(x => x!).ToList();
        var pairs = Sequence.Pair(s.L.Select(x => YAt(left.Lines[x.Line], left.Lines[x.Line].Xe)).ToList(),
                                  s.R.Select(x => YAt(right.Lines[x.Line], right.Lines[x.Line].ClipLeft ?? right.Lines[x.Line].Xs)).ToList());
        var leftOf = Enumerable.Repeat(-1, s.R.Count).ToArray();
        foreach (var (l, r) in pairs) leftOf[r] = l;
        s.LeftAvailable = s.L.Count >= 3 && pairs.Count >= 0.5 * s.R.Count;
        var keep = new bool[s.R.Count];
        if (!s.LeftAvailable || pairs.Count == 0) Array.Fill(keep, true);
        else
        {
            int first = pairs.Min(p => p.r), last = pairs.Max(p => p.r);
            for (int r = first; r <= last; r++) keep[r] = true;
            for (int r = first - 1; r >= 0 && s.R[r + 1].Y - s.R[r].Y < 1.5 * P; r--) keep[r] = true;
            for (int r = last + 1; r < s.R.Count && s.R[r].Y - s.R[r - 1].Y < 1.5 * P; r++) keep[r] = true;
        }
        for (int r = 0; r < s.R.Count; r++)
        {
            if (!keep[r]) continue;
            s.Rp.Add(s.R[r]); s.LeftOf.Add(leftOf[r]);
            s.Reads.Add(leftOf[r] >= 0 ? Sequence.ReadLeft(s.L[leftOf[r]]) : null);
        }
        s.Lns = Sequence.InferLineNumbers(s.Reads.Select(r => (r?.ln, r?.conf ?? 0)).ToList());
        s.BaseC = s.Rp.Select(x => Sequence.CandidatesTime(x, 20)).ToList();
        s.Chosen = Sequence.TimeDp(Sequence.ExpandCandidates(s.Rp, s.BaseC));
        return s;
    }

    /// <summary>Rows (line indices per region) not yet read with all offsets that the solution casts doubt on.</summary>
    private static (List<int> l, List<int> r) Suspicious(Solution s, RegionState left, RegionState right)
    {
        var sl = new HashSet<int>(); var sr = new HashSet<int>();
        int n = s.Rp.Count;
        for (int i = 0; i < n; i++)
        {
            const double weak = 0.5;
            bool timeBad = s.IsCorrected(i) || DigitConfidence(s.Rp[i], s.Chosen[i]?.Text?.Replace(":", "").Replace(".", "") ?? "") < weak;
            if (timeBad)
                for (int j = Math.Max(0, i - 1); j <= Math.Min(n - 1, i + 1); j++) sr.Add(s.Rp[j].Line);
            if (!s.LeftAvailable) continue;
            var rd = s.Reads[i];
            if (rd == null) sr.Add(s.Rp[i].Line);
            else if (rd.Value.ln != s.Lns[i] || rd.Value.chConf < weak) { sl.Add(s.L[s.LeftOf[i]].Line); sr.Add(s.Rp[i].Line); }
        }
        if (s.LeftAvailable)
        {
            // left rows that found no partner
            var used = s.LeftOf.Where(x => x >= 0).ToHashSet();
            for (int i = 0; i < s.L.Count; i++) if (!used.Contains(i)) sl.Add(s.L[i].Line);
        }
        return (sl.Where(k => !left.Full[k]).Order().ToList(), sr.Where(k => !right.Full[k]).Order().ToList());
    }

    private static TimeSpan ToTimeSpan(string text)
    {
        // "HH:MM:SS.f…" -> exact ticks (no floating point rounding)
        var p = text.Split(':', '.');
        long ticks = (int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture) * 3600L + int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) * 60L + int.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture)) * TimeSpan.TicksPerSecond;
        // fraction digits padded to the 100 ns tick scale: integer arithmetic only
        if (p.Length > 3) ticks += long.Parse(p[3].PadRight(7, '0')[..7], System.Globalization.CultureInfo.InvariantCulture);
        return new TimeSpan(ticks);
    }

    /// <summary>Smallest gap between the chosen digit's probability and the best other digit, over the time digits.</summary>
    private static double DigitMargin(RowReading row, string digits)
    {
        var sl = row.Slots;
        IEnumerable<(double[] d, char c)> pairs;
        if (digits.Length == sl.Count) pairs = sl.Select(s => s.dist).Zip(digits);
        else if (digits.Length == sl.Count + 1) pairs = sl.Select(s => s.dist).Zip(digits[1..]);
        else if (digits.Length + 1 == sl.Count) pairs = sl.Skip(1).Select(s => s.dist).Zip(digits);
        else return -1;
        double mn = 1;
        foreach (var (d, c) in pairs)
        {
            int ci = ConstrainedCtc.Chars.IndexOf(c);
            double other = 0; int nd = 0;
            for (int k = 1; k <= 10; k++) { if (d[k] > 0) nd++; if (k != ci) other = Math.Max(other, d[k]); }
            // undo the digit floor over this slot's allowed digits (3 for the hour tens, 6 for minute/second tens)
            mn = Math.Min(mn, (d[ci] - other) * (1 + nd * DigitFloor));
        }
        return mn;
    }

    private static double DigitConfidence(RowReading row, string digits)
    {
        var sl = row.Slots;
        IEnumerable<(double[] d, char c)> pairs;
        if (digits.Length == sl.Count) pairs = sl.Select(s => s.dist).Zip(digits);
        else if (digits.Length == sl.Count + 1) pairs = sl.Select(s => s.dist).Zip(digits[1..]);
        else if (digits.Length + 1 == sl.Count) pairs = sl.Skip(1).Select(s => s.dist).Zip(digits);
        else return 0;
        double mn = 1;
        foreach (var (d, c) in pairs) mn = Math.Min(mn, d[ConstrainedCtc.Chars.IndexOf(c)]);
        return mn;
    }

    /// <summary>Per-region reading state: strip geometry, raw recogniser outputs per row, fused readings.</summary>
    private sealed class RegionState : IDisposable
    {
        public readonly List<TextLine> Lines;
        public readonly bool IsLeft;
        /// <summary>Starts flexible; fixed to the receipt's format after the first pass.</summary>
        public Slot[] Grammar;
        public readonly Mat Img;
        public readonly double[][] Ups, Dns;
        public readonly List<double[,]>[] Probs;
        public readonly RowReading?[] Rows;
        public readonly bool[] Full;
        /// <summary>The number of decimals was confirmed by the printed width of the last digit group.</summary>
        public bool DecimalsMeasured;
        public CancellationToken Cancel { get; init; }

        public RegionState(FImage bhm, List<TextLine> lines, double thr, bool isLeft)
        {
            Lines = lines; IsLeft = isLeft;
            Grammar = isLeft ? ConstrainedCtc.Left(null) : ConstrainedCtc.Right(null);
            // white background, black ink
            var img = new FImage(bhm.W, bhm.H);
            double sc = 255.0 / Math.Max(1, 0.8 * thr);
            for (int i = 0; i < img.D.Length; i++) img.D[i] = (float)(255 - Math.Clamp(bhm.D[i] * sc, 0, 255));
            Img = img.ToMat();
            // neighbour midlines: ink beyond them belongs to the adjacent row and is masked out
            Ups = new double[lines.Count][]; Dns = new double[lines.Count][];
            var ups = Ups; var dns = Dns;
            Parallel.For(0, lines.Count, k =>
            {
                var yc = lines[k].Yc; int n = yc.Length;
                var up = ups[k] = new double[n]; var dn = dns[k] = new double[n];
                bool hasUp = k > 0 && Stats.Median(yc.Select((v, i) => v - lines[k - 1].Yc[i]).ToList()) < 1.6 * P;
                bool hasDn = k + 1 < lines.Count && Stats.Median(yc.Select((v, i) => lines[k + 1].Yc[i] - v).ToList()) < 1.6 * P;
                for (int i = 0; i < n; i++)
                {
                    up[i] = hasUp ? (lines[k - 1].Yc[i] + yc[i]) / 2 : yc[i] - 0.75 * P;
                    dn[i] = hasDn ? (lines[k + 1].Yc[i] + yc[i]) / 2 : yc[i] + 0.75 * P;
                }
            });
            Probs = new List<double[,]>[lines.Count];
            for (int k = 0; k < lines.Count; k++) Probs[k] = new();
            Rows = new RowReading?[lines.Count];
            Full = new bool[lines.Count];
            W = bhm.W; H = bhm.H;
            (Lab, Owner) = AssignComponents(bhm, lines);
        }

        public readonly int W, H;
        /// <summary>Connected component label per pixel of the ink map, and the text line each component belongs to (-1 = none).</summary>
        public readonly int[] Lab;
        public readonly int[] Owner;

        private static (int[] lab, int[] owner) AssignComponents(FImage bhm, List<TextLine> lines)
        {
            double thr = Math.Max(20.0, 0.35 * bhm.P995NonZero);
            var bytes = new byte[bhm.D.Length];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = bhm.D[i] > thr ? (byte)1 : (byte)0;
            using var bw = new Mat(bhm.H, bhm.W, MatType.CV_8UC1);
            Marshal.Copy(bytes, 0, bw.Data, bytes.Length);
            using var labels = new Mat(); using var stats = new Mat(); using var cents = new Mat();
            int n = Cv2.ConnectedComponentsWithStats(bw, labels, stats, cents, PixelConnectivity.Connectivity8, MatType.CV_32S);
            var lab = new int[bhm.D.Length];
            Marshal.Copy(labels.Data, lab, 0, lab.Length);
            var owner = new int[n];
            Array.Fill(owner, -1);
            if (lines.Count == 0) return (lab, owner);
            int x0 = lines[0].X0, len = lines[0].Yc.Length;
            for (int c = 1; c < n; c++)
            {
                int h = stats.At<int>(c, (int)ConnectedComponentsTypes.Height), w = stats.At<int>(c, (int)ConnectedComponentsTypes.Width);
                if (h > 1.3 * P || w > 3 * P) continue;   // merged across rows or not a character: leave to the midline rule
                double cx = cents.At<double>(c, 0), cy = cents.At<double>(c, 1);
                int xi = Math.Clamp((int)Math.Round(cx) - x0, 0, len - 1);
                int bk = -1; double bd = double.MaxValue, second = double.MaxValue;
                for (int k = 0; k < lines.Count; k++)
                {
                    double d = Math.Abs(cy - lines[k].Yc[xi]);
                    if (d < bd) { second = bd; bd = d; bk = k; } else if (d < second) second = d;
                }
                // only clear-cut assignments
                if (bd < 0.6 * P && second - bd > 0.25 * P) owner[c] = bk;
            }
            return (lab, owner);
        }

        public void Dispose() => Img.Dispose();
    }


    private double PrimaryOffset => _opt.Offsets.OrderBy(Math.Abs).First();

    /// <summary>Pass 1: centre strip of every row; rows that are not clearly readable get all offsets right away.</summary>
    /// <returns>false when hardly any row fits the grammar (no times: probably a texture; no 'NNN Cx': device prints none).</returns>
    private bool ReadInitial(RegionState st)
    {
        var all = Enumerable.Range(0, st.Lines.Count).ToList();
        Recognize(st, all, new[] { PrimaryOffset });
        Parallel.For(0, st.Lines.Count, k => st.Rows[k] = Fuse(st.Probs[k], st.Grammar, st.Lines[k].Y, k));
        var readable = st.Rows.Where(r => r != null && r.W > 0.2).Select(r => r!).ToList();
        bool plausible = true;
        if (st.IsLeft)
        {
            int ok = readable.Count(r => Sequence.ReadLeft(r) != null);
            plausible = ok >= Math.Max(3, 0.25 * st.Lines.Count);
            // printer format: is there an 'M' after the channel? (majority of rows)
            bool m = readable.Count(r => r.Slots.Any(x => x.slot == ConstrainedCtc.SuffixSlot)) * 2 > readable.Count;
            st.Grammar = ConstrainedCtc.Left(m);
            _opt.Log?.Invoke(plausible ? $"format: channel {(m ? "CxM" : "Cx")}" : $"left column: only {ok}/{st.Lines.Count} rows look like 'NNN Cx', not used");
        }
        else
        {
            // printer format: number of decimals (majority of rows)
            var counts = readable.Select(r => r.Slots.Count(x => x.slot >= ConstrainedCtc.FirstFractionSlot)).Where(c => c > 0).ToList();
            int n = counts.Count > 0 ? counts.GroupBy(c => c).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key : 2;
            // The recogniser hardly sees the small separators, so "12:10:23.45" and "1:21:02.345" decode equally well.
            // The printed width of the last digit group decides when most rows agree on it.
            var measured = st.Lines.Where(l => l.FractionDigits != null).GroupBy(l => l.FractionDigits!.Value)
                .Select(g => (digits: g.Key, rows: g.Count())).OrderByDescending(g => g.rows).ToList();
            if (measured.Count > 0 && measured[0].digits != n && measured[0].rows >= 0.5 * st.Lines.Count
                && (measured.Count == 1 || measured[0].rows >= 3 * measured[1].rows))
            {
                _opt.Log?.Invoke($"format: {n} decimals read, {measured[0].digits} printed");
                n = measured[0].digits;
            }
            st.DecimalsMeasured = measured.Count > 0 && measured[0].digits == n && measured[0].rows >= 0.5 * st.Lines.Count
                && (measured.Count == 1 || measured[0].rows >= 3 * measured[1].rows);
            st.Grammar = ConstrainedCtc.Right(n);
            _opt.Log?.Invoke($"format: {n} decimals{(st.DecimalsMeasured ? " (printed width)" : "")}");
        }
        Parallel.For(0, st.Lines.Count, k => st.Rows[k] = Fuse(st.Probs[k], st.Grammar, st.Lines[k].Y, k));
        if (!st.IsLeft)
        {
            int ok = st.Rows.Count(r => r != null && r.W > 0.2 && Sequence.CandidatesTime(r).Count > 0);
            plausible = ok >= Math.Max(3, 0.25 * st.Lines.Count);
            if (!plausible) { _opt.Log?.Invoke($"only {ok}/{st.Lines.Count} rows look like a time"); return false; }
        }
        else if (!plausible) return false;
        if (_opt.Offsets.Length == 1) { Array.Fill(st.Full, true); return true; }
        var weak = all.Where(k => !IsConfident(st.Rows[k], st.Grammar)).ToList();
        _opt.Log?.Invoke($"rows {st.Lines.Count}, uncertain after centre strip: {weak.Count}");
        ReadFull(st, weak);
        return true;
    }

    /// <summary>Reads the remaining offsets of the given rows and re-fuses them.</summary>
    private void ReadFull(RegionState st, List<int> rows)
    {
        rows = rows.Where(k => !st.Full[k]).ToList();
        if (rows.Count == 0) return;
        var rest = _opt.Offsets.Where(o => o != PrimaryOffset).ToArray();
        Recognize(st, rows, rest);
        Parallel.ForEach(rows, k => { st.Rows[k] = Fuse(st.Probs[k], st.Grammar, st.Lines[k].Y, k); st.Full[k] = true; });
    }

    /// <summary>A row is clear when every grammar slot is present and every character's probability (digit floor removed) ≥ RefineThreshold.</summary>
    private bool IsConfident(RowReading? row, Slot[] grammar)
    {
        if (row == null || row.W <= 0.2) return false;
        if (row.Slots.Count(x => !grammar[x.slot].Optional) < grammar.Count(g => !g.Optional)) return false;
        foreach (var (slot, dist) in row.Slots)
        {
            int nd = grammar[slot].Allowed.Count(c => c >= 1 && c <= 10);
            if (nd <= 1) continue;
            double raw = dist.Max() * (1 + nd * DigitFloor) - DigitFloor;
            if (raw < _opt.RefineThreshold) return false;
        }
        return true;
    }

    private void Recognize(RegionState st, List<int> rows, double[] offsets)
    {
        st.Cancel.ThrowIfCancellationRequested();
        int nOff = offsets.Length;
        var strips = new StripImage?[rows.Count * nOff];
        Parallel.For(0, rows.Count, r =>
        {
            int k = rows[r];
            for (int o = 0; o < nOff; o++)
            {
                var (px, w, h) = MaskedStrip(st, k, offsets[o]);
                if (w > 0) strips[r * nOff + o] = new StripImage(px, w, h);
            }
        });
        if (_opt.DebugDirectory is string dumpDir)
        {
            Directory.CreateDirectory(dumpDir);
            for (int i = 0; i < strips.Length; i++)
            {
                if (strips[i] is not StripImage si) continue;
                using var mm = new Mat(si.H, si.W, MatType.CV_8UC1);
                Marshal.Copy(si.Px, 0, mm.Data, si.Px.Length);
                Cv2.ImWrite(Path.Combine(dumpDir, $"{(st.IsLeft ? "L" : "R")}{rows[i / nOff]:000}_{offsets[i % nOff]:+0.000;-0.000}.png"), mm);
            }
        }
        var idx = Enumerable.Range(0, strips.Length).Where(i => strips[i] != null).ToList();
        var res = _rec.RecognizeBatched(idx.Select(i => strips[i]!).ToList(), _opt.BatchSize, _opt.BatchWidthTolerance, st.Cancel);
        for (int j = 0; j < idx.Count; j++) st.Probs[rows[idx[j] / nOff]].Add(res[j]);
    }

    /// <summary>
    /// Samples a strip along the row's centre line. Ink of neighbouring rows is blanked: pixels of components that belong to
    /// another row always, other pixels beyond the midline to the neighbour row, except pixels of this row's own components.
    /// </summary>
    private static (byte[] px, int w, int h) MaskedStrip(RegionState st, int k, double off, double half = 0.62, double pad = 0.6)
    {
        var img = st.Img; var l = st.Lines[k]; var up = st.Ups[k]; var dn = st.Dns[k];
        int a = (int)Math.Max(l.X0, l.Xs - pad * P), b = (int)Math.Min(l.X0 + l.Yc.Length, l.Xe + pad * P);
        int w = b - a;
        if (w <= 0) return (Array.Empty<byte>(), 0, 0);
        int Hs = (int)Math.Round(2 * half * P);
        var rows = Stats.Linspace(-half * P, half * P, Hs);
        using var mapx = new Mat(Hs, w, MatType.CV_32FC1);
        using var mapy = new Mat(Hs, w, MatType.CV_32FC1);
        var mx = new float[Hs * w]; var my = new float[Hs * w];
        for (int r = 0; r < Hs; r++)
        for (int i = 0; i < w; i++)
        {
            mx[r * w + i] = a + i;
            my[r * w + i] = (float)(l.Yc[a - l.X0 + i] + off * P + rows[r]);
        }
        Marshal.Copy(mx, 0, mapx.Data, mx.Length);
        Marshal.Copy(my, 0, mapy.Data, my.Length);
        using var rm = new Mat();
        Cv2.Remap(img, rm, mapx, mapy, InterpolationFlags.Linear, BorderTypes.Replicate);
        var v = new float[Hs * w];
        Marshal.Copy(rm.Data, v, 0, v.Length);
        var px = new byte[Hs * w];
        for (int r = 0; r < Hs; r++)
        for (int i = 0; i < w; i++)
        {
            float yy = my[r * w + i];
            bool outside = yy < up[a - l.X0 + i] || yy > dn[a - l.X0 + i];
            int px0 = a + i, py0 = (int)Math.Round(yy);
            if (py0 >= 0 && py0 < st.H)
            {
                int ow = st.Owner[st.Lab[py0 * st.W + px0]];
                if (ow == k) outside = false; else if (ow >= 0) outside = true;
            }
            if (l.ClipLeft is int cl && a + i < cl) outside = true;
            if (l.ClipRight is int cr && a + i >= cr) outside = true;
            float val = outside ? 255f : v[r * w + i];
            px[r * w + i] = (byte)Math.Clamp(val, 0f, 255f);
        }
        return (px, w, Hs);
    }

    /// <summary>Probability mass (relative to the digit total) that every digit gets, so no digit is ever impossible.</summary>
    private const double DigitFloor = 0.02;

    private static RowReading? Fuse(List<double[,]> probs, Slot[] G, double y, int line)
    {
        const double eps = DigitFloor;
        var acc = new Dictionary<int, (double[] dist, double w)>();
        var support = new Dictionary<int, (double top, double share)>();
        double wsum = 0;
        foreach (var C0 in probs)
        {
            int T = C0.GetLength(0);
            var C = (double[,])C0.Clone();
            for (int t = 0; t < T; t++)
            {
                double s = 0; for (int d = 1; d <= 10; d++) s += C[t, d];
                for (int d = 1; d <= 10; d++) C[t, d] += eps * s;
            }
            var (score, labels) = ConstrainedCtc.Decode(C, G);
            if (score / T < -0.8) continue;
            double lsum = 0; foreach (var lb in labels) lsum += Math.Log(Math.Clamp(lb.Conf, 1e-4, 1));
            double w = Math.Exp(lsum / Math.Max(1, labels.Count));
            wsum += w;
            foreach (var lb in labels)
            {
                var allowed = G[lb.Slot].Allowed;
                var d = new double[13]; double ds = 0;
                foreach (var c in allowed) { d[c] = lb.Dist[c]; ds += d[c]; }
                double top = allowed.Max(c => lb.Dist[c]), all = 0;
                for (int c = 1; c <= 10; c++) all += lb.Dist[c];
                double share = allowed.All(c => c is >= 1 and <= 10) && all > 0 ? Math.Min(1, ds / all) : 1;
                support.TryGetValue(lb.Slot, out var sp);
                support[lb.Slot] = (sp.top + w * top, sp.share + w * share);
                ds = Math.Max(ds, 1e-9);
                if (!acc.TryGetValue(lb.Slot, out var a)) a = (new double[13], 0);
                for (int c = 0; c < 13; c++) a.dist[c] += w * d[c] / ds;
                acc[lb.Slot] = (a.dist, a.w + w);
            }
        }
        if (wsum <= 0) return null;
        var row = new RowReading { Y = y, W = wsum / probs.Count, Line = line };
        for (int k = 0; k < G.Length; k++)
        {
            if (!acc.TryGetValue(k, out var a)) { if (!G[k].Optional) return null; continue; }
            if (G[k].Optional) row.OptionalAgreement = Math.Min(row.OptionalAgreement, Math.Max(a.w / wsum, 1 - a.w / wsum));
            if (G[k].Optional && a.w / wsum < 0.5) continue;
            row.Slots.Add((k, a.dist.Select(v => v / a.w).ToArray()));
            row.DigitSupport = Math.Min(row.DigitSupport, support[k].top / a.w);
            row.AllowedShare = Math.Min(row.AllowedShare, support[k].share / a.w);
        }
        return row;
    }

    public void Dispose() => _rec.Dispose();
}
