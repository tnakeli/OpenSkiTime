using OpenCvSharp;

namespace OpenSkiTime.Recognition.Timy;

/// <summary>
/// Splits the table into a left region ("NNN CxM") and a right region ("HH:MM:SS.hh") and fits lines in each separately.
/// Crumpled paper often kinks exactly between the two blocks; reading them separately and pairing them by order
/// (line numbers are sequential) avoids mixing two physical lines.
/// </summary>
internal sealed class RegionResult
{
    public required FImage Bh;            // black-hat of normalised image
    public required FImage BhLeft, BhRight;
    public required List<TextLine> Left, Right;
    public required double Scale;
    public required Box Box;
    /// <summary>Affine map (2x3, row-major) from input-image pixels to the normalised image.</summary>
    public required double[] Forward;
    public required int ImageWidth, ImageHeight;
}

internal static class Regions
{
    private const double P = Layout.P;

    public static (double[] ys, double[] xb, double[] xr)? FindBoundary(FImage bh, List<double[]> lines, int x0, int x1)
    {
        double thr = Math.Max(20.0, 0.35 * bh.P995);
        var pts = new List<(double y, double xb, double xr)>();
        foreach (var yc in lines)
        {
            var ext = Layout.LineExtent(bh, yc, x0, x1);
            if (ext == null) continue;
            var (xs, xe) = ext.Value;
            if (xe - xs < 6 * P) continue;
            var on = Layout.RowProfile(bh, yc, x0, thr);
            var xt = Layout.TimeBlockStart(on, xs, xe, x0);
            if (xt == null) continue;
            int w = xe - xt.Value;
            if (w > 4.5 * P && w < 9 * P) pts.Add((yc.Average(), xt.Value - 0.35 * P, xe));
        }
        if (pts.Count < 2) return null;
        pts = pts.OrderBy(p => p.y).ThenBy(p => p.xb).ToList();
        var ys = pts.Select(p => p.y).ToArray();
        return (ys, RunningMedian(pts.Select(p => p.xb).ToArray()), RunningMedian(pts.Select(p => p.xr).ToArray()));
    }

    private static double[] RunningMedian(double[] v, int k = 7)
    {
        var r = new double[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            int a = Math.Max(0, i - k / 2), b = Math.Min(v.Length, i + k / 2 + 1);
            r[i] = Stats.Median(v[a..b]);
        }
        return r;
    }

    public static FImage Masked(FImage bh, double[] ys, double[] xb, double[] xr, bool left)
    {
        const double margin = 0.15 * P;
        var o = new FImage(bh.W, bh.H);
        for (int y = 0; y < bh.H; y++)
        {
            double b = Stats.Interp(y, ys, xb), r = Stats.Interp(y, ys, xr);
            double lo, hi;
            if (left) { lo = b - 0.8 * (r - b) - 0.5 * P; hi = b + margin; }
            else { lo = b - margin; hi = r + 0.6 * P; }
            int row = y * bh.W;
            for (int x = 0; x < bh.W; x++)
                if (x > lo && x < hi) o.D[row + x] = bh.D[row + x];
        }
        return o;
    }

    public static List<TextLine> RegionLines(FImage bhm, Box box, bool right)
    {
        var lines = Layout.FitLines(bhm, box);
        int x0 = box.X0, x1 = box.X1;
        double thr = Math.Max(20.0, 0.35 * bhm.P995NonZero);
        var outp = new List<TextLine>();
        var timing = new List<(TextLine l, int mm, double cp)>();
        foreach (var yc0 in lines)
        {
            var ext = Layout.LineExtent(bhm, yc0, x0, x1);
            if (ext == null) continue;
            var (xs, xe) = ext.Value;
            if (xe - xs < 1.2 * P) continue;
            var yc = Layout.RefineCenter(bhm, yc0, x0, xs, xe);
            var tl = new TextLine { Yc = yc, X0 = x0, Xs = xs, Xe = xe };
            if (right)
            {
                var runs = Layout.InkRuns(Layout.RowProfile(bhm, yc, x0, thr), xs, xe, x0);
                if (runs.Count >= 3)
                {
                    // fixed-pitch font: "HH:MM:SS.hh" -> MM starts 3 cells after the hour tens, SS 3 cells after MM
                    double cp = (runs[^2].a - runs[^3].a) / 3.0;
                    timing.Add((tl, runs[^3].a, cp));
                    // the last group is the fraction: n digits span n cells less one inter-glyph gap
                    double n = (runs[^1].b - runs[^1].a) / cp + 0.35;
                    if (cp > 0.2 * P && n >= 0.6 && n < 4.5 && Math.Abs(n - Math.Round(n)) < 0.3) tl.FractionDigits = (int)Math.Round(n);
                }
            }
            outp.Add(tl);
        }
        if (right) PlaceTimeStart(outp, timing);
        foreach (var l in outp) l.Y = Stats.Mean(l.Yc, l.Xs - l.X0, l.Xe - l.X0);
        return outp.OrderBy(l => l.Y).ToList();
    }

    /// <summary>
    /// The right strip starts half a character cell before where the hour tens digit is (or would be: " 1:27" is space padded).
    /// Starting it at a fixed column boundary either clips a tens digit (13 -> 3) or lets in the 'M' of "C0M" (read as 1).
    /// </summary>
    private static void PlaceTimeStart(List<TextLine> lines, List<(TextLine l, int mm, double cp)> timing)
    {
        if (timing.Count == 0) return;
        double cpMed = Stats.Median(timing.Select(t => t.cp).ToList());
        var good = timing.Where(t => t.cp > 0.8 * cpMed && t.cp < 1.25 * cpMed).ToList();
        if (good.Count == 0) return;
        double tail = Stats.Median(good.Select(t => (double)(t.l.Xe - t.mm)).ToList());   // MM start -> end of ink
        // a row whose runs were split differently (e.g. a gap inside the decimals) puts "MM" elsewhere: use the median
        var byLine = good.Where(t => Math.Abs(t.l.Xe - t.mm - tail) < 0.8 * cpMed).ToDictionary(t => t.l, t => t.mm);
        foreach (var l in lines)
        {
            double mm = byLine.TryGetValue(l, out var v) ? v : l.Xe - tail;
            int clip = (int)Math.Round(mm - 3.5 * cpMed);
            l.ClipLeft = clip;
            l.Xs = Math.Max(l.X0, clip);
        }
    }

    /// <summary>Connected components of the region ink; each is assigned to the nearest line; centre lines are then
    /// refined using only their own components (so neighbouring lines do not pull them).</summary>
    public static void RefineWithComponents(List<TextLine> lines, FImage bhm)
    {
        if (lines.Count == 0) return;
        double thr = Math.Max(20.0, 0.35 * bhm.P995NonZero);
        using var bw = new Mat(bhm.H, bhm.W, MatType.CV_8UC1);
        var bytes = new byte[bhm.D.Length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = bhm.D[i] > thr ? (byte)1 : (byte)0;
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bw.Data, bytes.Length);
        using var labels = new Mat(); using var stats = new Mat(); using var cents = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(bw, labels, stats, cents, PixelConnectivity.Connectivity8, MatType.CV_32S);
        var lab = new int[bhm.D.Length];
        System.Runtime.InteropServices.Marshal.Copy(labels.Data, lab, 0, lab.Length);
        var owner = new int[n];
        Array.Fill(owner, -1);
        int x0 = lines[0].X0, len = lines[0].Yc.Length;
        for (int c = 1; c < n; c++)
        {
            int h = stats.At<int>(c, (int)ConnectedComponentsTypes.Height);
            int w = stats.At<int>(c, (int)ConnectedComponentsTypes.Width);
            if (h > 2.0 * P || w > 3 * P) continue;
            double cx = cents.At<double>(c, 0), cy = cents.At<double>(c, 1);
            int xi = Math.Clamp((int)Math.Round(cx) - x0, 0, len - 1);
            int bk = -1; double bd = double.MaxValue;
            for (int k = 0; k < lines.Count; k++)
            {
                double d = Math.Abs(cy - lines[k].Yc[xi]);
                if (d < bd) { bd = d; bk = k; }
            }
            if (bd < 0.6 * P) owner[c] = bk;
        }
        var rows = Stats.Arange(-0.7 * P, 0.7 * P + 1e-6, 1.0);
        for (int k = 0; k < lines.Count; k++)
        {
            var l = lines[k];
            if (!owner.Any(o => o == k)) continue;
            int nn = l.Xe - l.Xs;
            if (nn <= 0) continue;
            var xx = new double[nn];
            for (int i = 0; i < nn; i++) xx[i] = l.Xs + i;
            for (int it = 0; it < 2; it++)
            {
                var cm = new double[nn]; var m = new double[nn];
                for (int i = 0; i < nn; i++)
                {
                    int x = l.Xs + i; double c = l.Yc[l.Xs - l.X0 + i], mm = 0, num = 0;
                    foreach (var r in rows)
                    {
                        int y = Math.Clamp((int)Math.Round(c + r), 0, bhm.H - 1);
                        int idx = y * bhm.W + x;
                        int lb = lab[idx];
                        if (lb <= 0 || owner[lb] != k) continue;
                        double v = bhm.D[idx];
                        mm += v; num += v * r;
                    }
                    m[i] = mm; cm[i] = num / Math.Max(mm, 1e-6) * mm;
                }
                var numS = Stats.Gaussian1D(cm, 1.0 * P);
                var denS = Stats.Gaussian1D(m, 1.0 * P);
                var corr = new double[nn];
                for (int i = 0; i < nn; i++) corr[i] = denS[i] > 1e-3 ? numS[i] / Math.Max(denS[i], 1e-6) : 0;
                for (int t = 0; t < l.Yc.Length; t++)
                    l.Yc[t] += Math.Clamp(Stats.Interp(t + l.X0, xx, corr), -0.3 * P, 0.3 * P);
            }
            l.Y = Stats.Mean(l.Yc, l.Xs - l.X0, l.Xe - l.X0);
        }
    }

    /// <summary>Full layout: table detection, scale normalisation, coarse lines, region split, per-region lines.</summary>
    /// <summary>Skews below this (degrees) are left to the line fitting, which handles about ±5° by itself.</summary>
    private const double MinRotation = 1.0;

    /// <summary>Largest table area, in pixels at the normalised 24 px row pitch, that is analysed (48 MB per working buffer).</summary>
    private const long MaxNormalisedPixels = 12_000_000;

    /// <summary>Layout analysis; yields one result per plausible table candidate (best first), lazily.</summary>
    public static IEnumerable<RegionResult> Analyze(Mat gray, Action<string>? log = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var g0 = new Mat();
        gray.ConvertTo(g0, MatType.CV_32FC1);
        // very large photos: work at most ~2400 px on the long side for table detection
        double pre = Math.Min(1.0, 2400.0 / Math.Max(g0.Cols, g0.Rows));
        foreach (var res in AnalyzeAtScale(g0, pre, log, sw, ct)) yield return res;
    }

    private static IEnumerable<RegionResult> AnalyzeAtScale(Mat g0, double pre, Action<string>? log, System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        using var gd = new Mat();
        if (pre < 1.0) Cv2.Resize(g0, gd, new Size(0, 0), pre, pre, InterpolationFlags.Area); else g0.CopyTo(gd);
        var bh0 = Layout.InkMap(gd, 15, Layout.InkSmooth0);
        // global skew: rows are made horizontal before anything else (line fitting itself copes with about ±5°)
        double ang = Layout.EstimateSkew(bh0);
        bool rotate = Math.Abs(ang) >= MinRotation;
        log?.Invoke($"skew {ang:F1} deg{(rotate ? " (rotating)" : "")}");
        Mat? rotM = null;   // 2x3 affine: work-scale coordinates -> rotated work-scale canvas
        Size canvas = gd.Size();
        if (rotate)
        {
            (rotM, canvas) = Layout.RotationMatrix(gd.Size(), -ang);
            using var gdr = new Mat();
            Cv2.WarpAffine(gd, gdr, rotM, canvas, InterpolationFlags.Cubic, BorderTypes.Replicate);
            bh0 = Layout.InkMap(gdr, 15, Layout.InkSmooth0);
        }
        using var rotMd = rotM;
        var tables = Layout.FindTables(bh0, 3);
        log?.Invoke($"t table {sw.ElapsedMilliseconds}ms");
        if (tables.Count == 0) { log?.Invoke("table not found"); yield break; }
        // a periodic texture (fabric, wood grain) can also look like a table: try candidates until one has a time column
        foreach (var (pitch, box) in tables)
        {
            log?.Invoke($"pitch {pitch:F1}px (work scale {pre:F2}), box {box}");
            ct.ThrowIfCancellationRequested();
            var res = AnalyzeTable(g0, pre, rotate ? rotM : null, canvas, pitch, box, log, sw, ct);
            if (res != null) yield return res;
        }
    }

    private static RegionResult? AnalyzeTable(Mat g0, double pre, Mat? rotM, Size canvas, double pitch, Box box,
                                              Action<string>? log, System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        bool rotate = rotM != null;
        double s = P / pitch * pre;
        double sb = P / pitch;
        // Only the table and a margin around it are normalised: small rows in a large photograph would otherwise
        // enlarge the whole photograph many times over.
        double fullW = rotate ? canvas.Width * sb : g0.Cols * s, fullH = rotate ? canvas.Height * sb : g0.Rows * s;
        int crop = (int)(7 * P);
        int ox = Math.Max(0, (int)(box.X0 * sb) - crop), oy = Math.Max(0, (int)(box.Y0 * sb) - crop);
        int ex = (int)Math.Min(Math.Round(fullW), (int)(box.X1 * sb) + crop), ey = (int)Math.Min(Math.Round(fullH), (int)(box.Y1 * sb) + crop);
        if (ex - ox < 2 * P || ey - oy < 2 * P) { log?.Invoke("table too small"); return null; }
        if ((long)(ex - ox) * (ey - oy) > MaxNormalisedPixels) { log?.Invoke("table too large at the normalised scale"); return null; }
        var outSize = new Size(ex - ox, ey - oy);
        using var g = new Mat();
        if (!rotate)
        {
            if (s > 1)
            {
                // the same pixel-centre convention as resize: x_norm = s * x + (s - 1) / 2
                using var M = new Mat(2, 3, MatType.CV_64FC1);
                M.Set(0, 0, s); M.Set(0, 1, 0.0); M.Set(0, 2, 0.5 * (s - 1) - ox);
                M.Set(1, 0, 0.0); M.Set(1, 1, s); M.Set(1, 2, 0.5 * (s - 1) - oy);
                Cv2.WarpAffine(g0, g, M, outSize, InterpolationFlags.Cubic, BorderTypes.Replicate);
            }
            else
            {
                using var small = new Mat();
                Cv2.Resize(g0, small, new Size(0, 0), s, s, InterpolationFlags.Area);
                var r = new Rect(ox, oy, Math.Min(outSize.Width, small.Cols - ox), Math.Min(outSize.Height, small.Rows - oy));
                using var roi = new Mat(small, r);
                roi.CopyTo(g);
            }
        }
        else
        {
            // one interpolation from the original: x_norm = sb * (A * (pre * x) + t)  (pixel-centre convention like resize)
            double a00 = rotM!.At<double>(0, 0), a01 = rotM.At<double>(0, 1), a02 = rotM.At<double>(0, 2);
            double a10 = rotM.At<double>(1, 0), a11 = rotM.At<double>(1, 1), a12 = rotM.At<double>(1, 2);
            if (s >= 1)
            {
                double k = sb * pre, c = 0.5 * (k - 1);
                using var M = new Mat(2, 3, MatType.CV_64FC1);
                M.Set(0, 0, k * a00); M.Set(0, 1, k * a01); M.Set(0, 2, sb * a02 + c * (a00 + a01) - ox);
                M.Set(1, 0, k * a10); M.Set(1, 1, k * a11); M.Set(1, 2, sb * a12 + c * (a10 + a11) - oy);
                Cv2.WarpAffine(g0, g, M, outSize, InterpolationFlags.Cubic, BorderTypes.Replicate);
            }
            else
            {
                // big photo: shrink with area averaging first, then rotate at the normalised scale
                using var g1 = new Mat();
                Cv2.Resize(g0, g1, new Size(0, 0), s, s, InterpolationFlags.Area);
                using var M = new Mat(2, 3, MatType.CV_64FC1);
                M.Set(0, 0, a00); M.Set(0, 1, a01); M.Set(0, 2, sb * a02 - ox);
                M.Set(1, 0, a10); M.Set(1, 1, a11); M.Set(1, 2, sb * a12 - oy);
                Cv2.WarpAffine(g1, g, M, outSize, InterpolationFlags.Cubic, BorderTypes.Replicate);
            }
        }
        int m = (int)(3 * P);
        var nbox = new Box(Math.Max(0, (int)(box.X0 * sb) - m - ox), Math.Max(0, (int)(box.Y0 * sb) - m - oy),
                           Math.Min(g.Cols, (int)(box.X1 * sb) + m - ox), Math.Min(g.Rows, (int)(box.Y1 * sb) + m - oy));
        ct.ThrowIfCancellationRequested();
        var bh = Layout.InkMap(g, 9, Layout.InkSmooth);
        log?.Invoke($"t normalise {sw.ElapsedMilliseconds}ms");
        ct.ThrowIfCancellationRequested();
        var coarse = Layout.FitLines(bh, nbox);
        ct.ThrowIfCancellationRequested();
        log?.Invoke($"t coarse {sw.ElapsedMilliseconds}ms");
        var bnd = FindBoundary(bh, coarse, nbox.X0, nbox.X1);
        if (bnd == null) { log?.Invoke("column boundary not found"); return null; }
        var (ys, xb, xr) = bnd.Value;
        var bl = Masked(bh, ys, xb, xr, left: true);
        var br = Masked(bh, ys, xb, xr, left: false);
        var L = RegionLines(bl, nbox, right: false);
        var R = RegionLines(br, nbox, right: true);
        log?.Invoke($"t regions {sw.ElapsedMilliseconds}ms");
        RefineWithComponents(L, bl);
        RefineWithComponents(R, br);
        log?.Invoke($"coarse lines {coarse.Count}, left rows {L.Count}, right rows {R.Count}");
        var forward = rotM == null ? new[] { s, 0, -ox, 0, s, -oy } : new[]
        {
            sb * pre * rotM.At<double>(0, 0), sb * pre * rotM.At<double>(0, 1), sb * rotM.At<double>(0, 2) - ox,
            sb * pre * rotM.At<double>(1, 0), sb * pre * rotM.At<double>(1, 1), sb * rotM.At<double>(1, 2) - oy,
        };
        return new RegionResult { Bh = bh, BhLeft = bl, BhRight = br, Left = L, Right = R, Scale = s, Box = nbox,
            Forward = forward, ImageWidth = g0.Cols, ImageHeight = g0.Rows };
    }
}
