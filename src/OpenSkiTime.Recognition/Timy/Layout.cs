using OpenCvSharp;

namespace OpenSkiTime.Recognition.Timy;

internal readonly record struct Box(int X0, int Y0, int X1, int Y1);

/// <summary>A text line: centre line y(x) sampled for x in [X0, X0 + Yc.Length), text extent [Xs, Xe).</summary>
internal sealed class TextLine
{
    public double[] Yc = Array.Empty<double>();
    public int X0, Xs, Xe;
    /// <summary>Strip pixels left of this are blanked (right region: just before the hour tens position).</summary>
    public int? ClipLeft;
    /// <summary>Strip pixels at or right of this are blanked.</summary>
    public int? ClipRight;
    /// <summary>Right region: fraction digits measured from the width of the last digit group (fixed-pitch font), if measurable.</summary>
    public int? FractionDigits;
    public double Y;
}

internal static class Layout
{
    public const double P = 24.0;   // normalised line pitch in pixels

    /// <summary>Gaussian pre-smoothing (pixels) of the ink map at the normalised scale (pitch 24 px).</summary>
    public const double InkSmooth = 0.7;
    /// <summary>Gaussian pre-smoothing (pixels) at the original scale, used for skew / table detection (small text: keep low).</summary>
    public const double InkSmooth0 = 0.4;

    /// <summary>
    /// Ink map: black-hat (closing − image) of a lightly smoothed image, divided by the local paper brightness (the closing)
    /// so shadows / uneven light do not matter, then scaled so the strongest ink (99.5th percentile) is 200.
    /// </summary>
    public static FImage InkMap(Mat gray32f, int k, double smooth)
    {
        using var gs = new Mat();
        if (smooth > 0) Cv2.GaussianBlur(gray32f, gs, new Size(0, 0), smooth); else gray32f.CopyTo(gs);
        using var ker = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(k, k));
        using var close = new Mat();
        Cv2.MorphologyEx(gs, close, MorphTypes.Close, ker);
        using var bhm = new Mat();
        Cv2.Subtract(close, gs, bhm);
        var bh = FImage.FromMat(bhm);
        var bg = FImage.FromMat(close);
        double floor = Math.Max(10, 0.3 * Stats.Percentile(bg.D, 90, nonZeroOnly: false));
        for (int i = 0; i < bh.D.Length; i++) bh.D[i] = (float)(255.0 * bh.D[i] / Math.Max(bg.D[i], floor));
        double p = Stats.Percentile(bh.D, 99.5, nonZeroOnly: false);
        if (p > 1e-3) { float f = (float)(200.0 / p); for (int i = 0; i < bh.D.Length; i++) bh.D[i] *= f; }
        return new FImage(bh.W, bh.H, bh.D);
    }

    /// <summary>
    /// Global text skew in degrees (rows of the strong-ink map are made horizontal by rotating the image by minus this angle
    /// with <see cref="Cv2.GetRotationMatrix2D"/>). Projection profile sharpness over −20..20°.
    /// </summary>
    public static double EstimateSkew(FImage bh)
    {
        // character-sized blobs only: long edges, table borders and big stains do not form rows of characters
        double thr = 0.35 * bh.P995;
        var bytes = new byte[bh.D.Length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = bh.D[i] > thr ? (byte)1 : (byte)0;
        using var bw = new Mat(bh.H, bh.W, MatType.CV_8UC1);
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bw.Data, bytes.Length);
        using var labels = new Mat(); using var stats = new Mat(); using var cents = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(bw, labels, stats, cents, PixelConnectivity.Connectivity8, MatType.CV_32S);
        var xs = new List<double>(); var ys = new List<double>();
        for (int c = 1; c < n; c++)
        {
            int h = stats.At<int>(c, (int)ConnectedComponentsTypes.Height), w = stats.At<int>(c, (int)ConnectedComponentsTypes.Width);
            int area = stats.At<int>(c, (int)ConnectedComponentsTypes.Area);
            if (h < 4 || h > 80 || w > 80 || area < 8 || w > 2.5 * h) continue;
            // anchor at the bottom of the blob: digit baselines line up better than centroids of ':' '.' etc.
            xs.Add(stats.At<int>(c, (int)ConnectedComponentsTypes.Left) + w / 2.0 - bh.W / 2.0);
            ys.Add(stats.At<int>(c, (int)ConnectedComponentsTypes.Top) + h - bh.H / 2.0);
        }
        if (xs.Count < 30) return 0;
        int nb = (int)Math.Sqrt((double)bh.W * bh.W + bh.H * bh.H) + 4;
        var hist = new double[nb];
        double Score(double deg)
        {
            Array.Clear(hist);
            double a = deg * Math.PI / 180, sn = Math.Sin(a), cs = Math.Cos(a);
            for (int i = 0; i < xs.Count; i++)
            {
                double yy = xs[i] * sn + ys[i] * cs + nb / 2.0;
                int b = (int)yy; double f = yy - b;
                if (b < 0 || b + 1 >= nb) continue;
                hist[b] += 1 - f; hist[b + 1] += f;
            }
            // light smoothing so that a 1-2 px baseline jitter still counts as one row
            double e = 0;
            for (int i = 1; i + 1 < nb; i++) { double v = 0.25 * hist[i - 1] + 0.5 * hist[i] + 0.25 * hist[i + 1]; e += v * v; }
            return e;
        }
        double best = 0, bs = double.NegativeInfinity;
        for (double d = -25; d <= 25.001; d += 0.5) { double sc = Score(d); if (sc > bs) { bs = sc; best = d; } }
        double c0 = best;
        for (double d = c0 - 0.5; d <= c0 + 0.501; d += 0.1) { double sc = Score(d); if (sc > bs) { bs = sc; best = d; } }
        return best;
    }

    /// <summary>Rotation by <paramref name="deg"/> (OpenCV convention) about the image centre onto an enlarged canvas that holds the whole image.</summary>
    public static (Mat m, Size canvas) RotationMatrix(Size src, double deg)
    {
        double a = Math.Abs(deg * Math.PI / 180);
        int w = src.Width, h = src.Height;
        int nw = (int)Math.Ceiling(w * Math.Cos(a) + h * Math.Sin(a)), nh = (int)Math.Ceiling(w * Math.Sin(a) + h * Math.Cos(a));
        var R = Cv2.GetRotationMatrix2D(new Point2f(w / 2f, h / 2f), deg, 1.0);
        R.Set(0, 2, R.At<double>(0, 2) + (nw - w) / 2.0);
        R.Set(1, 2, R.At<double>(1, 2) + (nh - h) / 2.0);
        return (R, new Size(nw, nh));
    }

    // ------------------------------------------------------------------ table detection
    /// <summary>
    /// Finds the dominant block of periodic text rows (the timestamp table) by vertical autocorrelation
    /// of tiles of the strong-ink map. Returns the line pitch (pixels) and the bounding box.
    /// </summary>
    /// <summary>Candidate tables (groups of periodic tiles), best first.</summary>
    public static List<(double pitch, Box box)> FindTables(FImage bh, int max)
    {
        const int T = 128, S = 32, maxLag = 64;
        double thr = Math.Max(20.0, 0.35 * bh.P995);
        int W = bh.W, H = bh.H;
        if (W < T || H < T) return new();
        // per-row prefix sums of the strong map
        var pref = new int[H * (W + 1)];
        for (int y = 0; y < H; y++)
        {
            int baseI = y * (W + 1), acc = 0;
            for (int x = 0; x < W; x++) { if (bh.D[y * W + x] > thr) acc++; pref[baseI + x + 1] = acc; }
        }
        int ny = (H - T) / S + 1, nx = (W - T) / S + 1;
        var score = new double[ny, nx]; var lag = new double[ny, nx];
        var p = new double[T]; var ac = new double[maxLag];
        for (int ty = 0; ty < ny; ty++)
        for (int tx = 0; tx < nx; tx++)
        {
            int x0 = tx * S, y0 = ty * S; double sum = 0;
            for (int r = 0; r < T; r++)
            {
                int bi = (y0 + r) * (W + 1);
                p[r] = pref[bi + x0 + T] - pref[bi + x0]; sum += p[r];
            }
            double fr = sum / (T * T);
            if (fr < 0.03 || fr > 0.4) continue;
            double mean = sum / T, d = 0;
            for (int r = 0; r < T; r++) { p[r] -= mean; d += p[r] * p[r]; }
            if (d <= 0) continue;
            for (int l = 1; l < maxLag; l++)
            {
                double s = 0;
                for (int r = 0; r + l < T; r++) s += p[r] * p[r + l];
                ac[l - 1] = s / d;
            }
            double best = double.NegativeInfinity; int bestL = -1;
            for (int l = 6; l < maxLag - 1; l++)
                if (ac[l - 1] > ac[l - 2] && ac[l - 1] >= ac[l] && ac[l - 1] > best) { best = ac[l - 1]; bestL = l; }
            if (bestL < 0) continue;
            // the fundamental, not a multiple: with a non-integer pitch (e.g. 12.5 px) the peak at 2x is often the highest
            int fl = bestL;
            for (int l = 6; l < bestL; l++)
                if (ac[l - 1] > ac[l - 2] && ac[l - 1] >= ac[l] && ac[l - 1] >= 0.85 * best && Math.Abs(bestL / (double)l - Math.Round(bestL / (double)l)) < 0.15) { fl = l; break; }
            // sub-pixel peak position (parabola through the neighbours)
            double y1 = ac[fl - 2], y2 = ac[fl - 1], y3 = ac[fl], den = y1 - 2 * y2 + y3;
            double frac = Math.Abs(den) > 1e-9 ? Math.Clamp(0.5 * (y1 - y3) / den, -0.5, 0.5) : 0;
            score[ty, tx] = best; lag[ty, tx] = fl + frac;
        }
        // largest connected group of good tiles with consistent lag
        var seen = new bool[ny, nx];
        var comps = new List<(double tot, List<(int y, int x)> comp)>();
        for (int sy = 0; sy < ny; sy++)
        for (int sx = 0; sx < nx; sx++)
        {
            if (score[sy, sx] < 0.5 || seen[sy, sx]) continue;
            var stack = new Stack<(int, int)>(); stack.Push((sy, sx)); seen[sy, sx] = true;
            var comp = new List<(int y, int x)>();
            while (stack.Count > 0)
            {
                var (y, x) = stack.Pop(); comp.Add((y, x));
                foreach (var (dy, dx) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    int yy = y + dy, xx = x + dx;
                    if (yy < 0 || yy >= ny || xx < 0 || xx >= nx || score[yy, xx] < 0.5 || seen[yy, xx]) continue;
                    if (Math.Abs(lag[yy, xx] - lag[y, x]) > Math.Max(1.5, 0.08 * lag[y, x])) continue;
                    seen[yy, xx] = true; stack.Push((yy, xx));
                }
            }
            double tot = comp.Sum(c => score[c.y, c.x]);
            comps.Add((tot, comp));
        }
        var result = new List<(double pitch, Box box)>();
        foreach (var (_, bestComp) in comps.OrderByDescending(c => c.tot).Take(max))
        {
            double pitch = Stats.Median(bestComp.Select(c => lag[c.y, c.x]).ToList());
            int cx0 = bestComp.Min(c => c.x), cx1 = bestComp.Max(c => c.x);
            int cy0 = bestComp.Min(c => c.y), cy1 = bestComp.Max(c => c.y);
            // grow vertically while tiles in the same columns still repeat at the same pitch (weaker, e.g. next to
            // handwriting or a stain): the strict threshold above tends to drop the first / last rows of the table
            bool Weak(int ty) => ty >= 0 && ty < ny && Enumerable.Range(cx0, cx1 - cx0 + 1)
                .Any(tx => score[ty, tx] >= 0.25 && Math.Abs(lag[ty, tx] - pitch) <= Math.Max(1.5, 0.1 * pitch));
            while (Weak(cy0 - 1)) cy0--;
            while (Weak(cy1 + 1)) cy1++;
            var box = new Box(cx0 * S, cy0 * S, cx1 * S + T, cy1 * S + T);
            result.Add((pitch, box));
        }
        return result;
    }

    // ------------------------------------------------------------------ line fitting
    private static double[] ShiftedProfile(double[][] cols, int a, int n, double[] xg, double b, double c)
    {
        var outp = new double[n];
        for (int g = 0; g < cols.Length; g++)
        {
            double s = b * xg[g] + c * xg[g] * xg[g];
            var col = cols[g];
            for (int y = 0; y < n; y++)
            {
                double yy = y + s;
                int i0 = (int)Math.Floor(yy);
                if (i0 < 0 || i0 >= n - 1) continue;
                double f = yy - i0;
                outp[y] += col[a + i0] * (1 - f) + col[a + i0 + 1] * f;
            }
        }
        return outp;
    }

    private static double Energy(double[] p) { double e = 0; foreach (var v in p) e += v * v; return e; }

    /// <summary>
    /// Fits text lines inside <paramref name="box"/>: per vertical window a global skew (b) and curvature (c) is searched by
    /// maximising the sharpness of the sheared row profile; profile peaks give the lines.
    /// Returns centre lines sampled over [box.X0, box.X1).
    /// </summary>
    public static List<double[]> FitLines(FImage bh, Box box)
    {
        int x0 = box.X0, y0 = box.Y0, w = box.X1 - box.X0, h = box.Y1 - box.Y0;
        double[][] cols;
        using (var full = bh.ToMat())
        using (var roi = new Mat(full, new Rect(x0, y0, w, h)))
        using (var sub = roi.Clone())
        using (var blur = new Mat())
        {
            Cv2.GaussianBlur(sub, blur, new Size(0, 0), 1.0, 0.06 * P);
            var R = FImage.FromMat(blur);
            const int gw = 8; int G = w / gw;
            cols = new double[G][];
            for (int g = 0; g < G; g++)
            {
                var col = new double[h];
                for (int y = 0; y < h; y++)
                {
                    double s = 0; int bi = y * w + g * gw;
                    for (int x = 0; x < gw; x++) s += R.D[bi + x];
                    col[y] = s;
                }
                cols[g] = col;
            }
        }
        int Gn = cols.Length;
        var xg = new double[Gn];
        for (int g = 0; g < Gn; g++) xg[g] = g * 8 + 4 - w / 2.0;
        double xw = w / 2.0, cmax = 0.6 * P / (xw * xw);
        int win = (int)(6 * P), stp = (int)(2 * P);
        var bGrid = Stats.Linspace(-0.1, 0.1, 41);
        var cGrid = Stats.Linspace(-cmax, cmax, 9);
        var windows = new List<int>();
        for (int wy = 0; wy < Math.Max(1, h - win / 2); wy += stp) windows.Add(wy);
        var perWin = new List<(double y, double b, double c, double s, double dist)>[windows.Count];
        Parallel.For(0, windows.Count, wi =>
        {
            int wy = windows[wi];
            var local = perWin[wi] = new();
            int a = wy, bnd = Math.Min(h, wy + win), n = bnd - a;
            double tot = 0;
            for (int g = 0; g < Gn; g++) for (int y = a; y < bnd; y++) tot += cols[g][y];
            if (tot <= 0) return;
            double bestE = double.NegativeInfinity, bb = 0, bc = 0;
            foreach (var b in bGrid)
            foreach (var c in cGrid)
            {
                double e = Energy(ShiftedProfile(cols, a, n, xg, b, c));
                if (e > bestE) { bestE = e; bb = b; bc = c; }
            }
            double b0 = bb, c0 = bc;
            foreach (var b in Stats.Linspace(b0 - 0.005, b0 + 0.005, 11))
            foreach (var c in Stats.Linspace(c0 - cmax / 8, c0 + cmax / 8, 5))
            {
                double e = Energy(ShiftedProfile(cols, a, n, xg, b, c));
                if (e > bestE) { bestE = e; bb = b; bc = c; }
            }
            var prof = ShiftedProfile(cols, a, n, xg, bb, bc);
            var ps = Stats.Gaussian1D(prof, 0.08 * P);
            var pk = Stats.FindPeaks(ps, (int)(0.6 * P), 0.2 * ps.Max());
            foreach (var q in pk)
                if ((q >= P || a == 0) && (q < n - P || bnd == h))
                    local.Add((a + q, bb, bc, ps[q], Math.Abs((a + q) - (a + bnd) / 2.0)));
        });
        var cands = perWin.SelectMany(x => x).OrderBy(t => t.y).ThenBy(t => t.b).ThenBy(t => t.c).ToList();
        var groups = new List<List<(double y, double b, double c, double s, double dist)>>();
        foreach (var cd in cands)
        {
            if (groups.Count > 0 && cd.y - groups[^1][^1].y < 0.5 * P) groups[^1].Add(cd);
            else groups.Add(new() { cd });
        }
        var lines = new List<double[]>();
        foreach (var grp in groups)
        {
            var best = grp[0];
            foreach (var t in grp) if (t.dist < best.dist) best = t;
            double ym = grp.Average(t => t.y);
            var yc = new double[w];
            for (int x = 0; x < w; x++) { double xx = x - w / 2.0; yc[x] = ym + best.b * xx + best.c * xx * xx + y0; }
            lines.Add(yc);
        }
        return lines;
    }

    /// <summary>Horizontal ink runs along the centre line; returns the longest run (gaps up to gap·P merged).</summary>
    public static (int xs, int xe)? LineExtent(FImage bh, double[] yc, int x0, int x1, double gap = 2.4)
    {
        double thr = Math.Max(20.0, 0.35 * bh.P995);
        int n = x1 - x0;
        var on = new bool[n];
        for (int i = 0; i < n; i++) on[i] = InkCount(bh, yc[i], x0 + i, thr) >= 2;
        var runs = new List<int[]>();
        int k = 0;
        while (k < n)
        {
            if (on[k])
            {
                int j = k; while (j < n && on[j]) j++;
                if (runs.Count > 0 && k - runs[^1][1] <= gap * P) runs[^1][1] = j; else runs.Add(new[] { k, j });
                k = j;
            }
            else k++;
        }
        if (runs.Count == 0) return null;
        var r = runs[0];
        foreach (var rr in runs) if (rr[1] - rr[0] > r[1] - r[0]) r = rr;
        return (x0 + r[0], x0 + r[1]);
    }

    public static int InkCount(FImage bh, double y, int x, double thr)
    {
        int a = (int)Math.Max(0, y - 0.3 * P), b = (int)Math.Min(bh.H, y + 0.3 * P + 1);
        int cnt = 0;
        for (int yy = a; yy < b; yy++) if (bh.D[yy * bh.W + x] > thr) cnt++;
        return cnt;
    }

    public static bool[] RowProfile(FImage bh, double[] yc, int x0, double thr)
    {
        var on = new bool[yc.Length];
        for (int i = 0; i < yc.Length; i++) on[i] = InkCount(bh, yc[i], x0 + i, thr) >= 2;
        return on;
    }

    /// <summary>Ink runs split by gaps ≥ 0.3P, tiny runs (':' '.') dropped; the 4th run from the right is the hour.</summary>
    public static int? TimeBlockStart(bool[] on, int xs, int xe, int x0)
    {
        var runs = InkRuns(on, xs, xe, x0);
        if (runs.Count < 5) return null;
        return runs[^4].a;
    }

    /// <summary>Ink runs along a row (absolute x), split by gaps ≥ 0.3P; runs narrower than 0.3P (':' '.') are dropped.
    /// On a time "HH:MM:SS.hh" the last runs are the digit pairs.</summary>
    public static List<(int a, int b)> InkRuns(bool[] on, int xs, int xe, int x0)
    {
        int off = xs - x0, n = xe - xs;
        var runs = new List<(int a, int b)>();
        int i = 0;
        while (i < n)
        {
            if (on[off + i])
            {
                int j = i, gap = 0, k = i;
                while (k < n && gap < 0.3 * P)
                {
                    if (on[off + k]) { j = k + 1; gap = 0; } else gap++;
                    k++;
                }
                runs.Add((i, j)); i = k;
            }
            else i++;
        }
        return runs.Where(r => r.b - r.a >= 0.3 * P).Select(r => (xs + r.a, xs + r.b)).ToList();
    }

    /// <summary>Shifts the centre line towards the (gaussian weighted) ink centre of mass, heavily smoothed along x.</summary>
    public static double[] RefineCenter(FImage bh, double[] ycIn, int x0, int xs, int xe, int iters = 3)
    {
        var yc = (double[])ycIn.Clone();
        var rows = Stats.Arange(-0.6 * P, 0.6 * P + 1e-6, 1.0);
        var wy = rows.Select(r => Math.Exp(-0.5 * Math.Pow(r / (0.35 * P), 2))).ToArray();
        int n = xe - xs;
        if (n <= 0) return yc;
        var xx = new double[n];
        for (int i = 0; i < n; i++) xx[i] = xs + i;
        for (int it = 0; it < iters; it++)
        {
            var cm = new double[n]; var m = new double[n];
            for (int i = 0; i < n; i++)
            {
                int x = xs + i; double c = yc[xs - x0 + i], mm = 0, num = 0;
                for (int r = 0; r < rows.Length; r++)
                {
                    int y = Math.Clamp((int)Math.Round(c + rows[r]), 0, bh.H - 1);
                    double v = bh.D[y * bh.W + x] * wy[r];
                    mm += v; num += v * rows[r];
                }
                m[i] = mm; cm[i] = num / Math.Max(mm, 1e-6) * mm;
            }
            var numS = Stats.Gaussian1D(cm, 1.5 * P);
            var denS = Stats.Gaussian1D(m, 1.5 * P);
            var corr = new double[n];
            for (int i = 0; i < n; i++) corr[i] = numS[i] / Math.Max(denS[i], 1e-6);
            for (int t = 0; t < yc.Length; t++)
                yc[t] += Math.Clamp(Stats.Interp(t + x0, xx, corr), -0.3 * P, 0.3 * P);
        }
        return yc;
    }
}
