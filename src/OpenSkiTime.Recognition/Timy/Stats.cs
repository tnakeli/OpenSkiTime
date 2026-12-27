namespace OpenSkiTime.Recognition.Timy;

/// <summary>Small numeric helpers mirroring the numpy / OpenCV behaviour the algorithm was tuned with.</summary>
internal static class Stats
{
    /// <summary>Percentile with linear interpolation (numpy default). Histogram based for large arrays.</summary>
    public static double Percentile(float[] data, double q, bool nonZeroOnly)
    {
        float min = float.MaxValue, max = float.MinValue; long n = 0;
        foreach (var v in data)
        {
            if (nonZeroOnly && !(v > 0)) continue;
            if (v < min) min = v;
            if (v > max) max = v;
            n++;
        }
        if (n == 0) return 0;
        if (max <= min) return min;
        if (n <= 200_000)
        {
            var arr = new float[n]; long k = 0;
            foreach (var v in data) if (!nonZeroOnly || v > 0) arr[k++] = v;
            Array.Sort(arr);
            return Interp(arr, q);
        }
        // fine histogram (resolution ~ (max-min)/65536) then linear interpolation inside the bin
        const int B = 65536;
        var hist = new long[B];
        double scale = (B - 1) / (double)(max - min);
        foreach (var v in data)
        {
            if (nonZeroOnly && !(v > 0)) continue;
            hist[(int)((v - min) * scale)]++;
        }
        double pos = q / 100.0 * (n - 1);
        long target = (long)Math.Floor(pos);
        long cum = 0;
        for (int i = 0; i < B; i++)
        {
            if (cum + hist[i] > target)
                return min + (i + Math.Clamp((target - cum + (pos - target)) / Math.Max(1, hist[i]), 0, 1)) / scale;
            cum += hist[i];
        }
        return max;
    }

    private static double Interp(float[] sorted, double q)
    {
        double pos = q / 100.0 * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos); int hi = Math.Min(sorted.Length - 1, lo + 1);
        double f = pos - lo;
        return sorted[lo] * (1 - f) + sorted[hi] * f;
    }

    public static double Median(IReadOnlyList<double> v)
    {
        if (v.Count == 0) return 0;
        var a = v.ToArray(); Array.Sort(a);
        int n = a.Length;
        return n % 2 == 1 ? a[n / 2] : 0.5 * (a[n / 2 - 1] + a[n / 2]);
    }

    public static double Mean(double[] v, int from, int to)
    {
        double s = 0; int n = 0;
        for (int i = Math.Max(0, from); i < Math.Min(v.Length, to); i++) { s += v[i]; n++; }
        return n > 0 ? s / n : 0;
    }

    /// <summary>numpy.interp: piecewise linear, clamped to end values.</summary>
    public static double Interp(double x, double[] xp, double[] fp)
    {
        int n = xp.Length;
        if (n == 0) return 0;
        if (x <= xp[0]) return fp[0];
        if (x >= xp[n - 1]) return fp[n - 1];
        int lo = 0, hi = n - 1;
        while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (xp[mid] <= x) lo = mid; else hi = mid; }
        double t = (x - xp[lo]) / (xp[hi] - xp[lo]);
        return fp[lo] + t * (fp[hi] - fp[lo]);
    }

    /// <summary>OpenCV-compatible 1D Gaussian kernel (ksize derived from sigma like cv::GaussianBlur for float images).</summary>
    public static double[] GaussianKernel(double sigma)
    {
        int ks = (int)Math.Round(sigma * 4 * 2 + 1, MidpointRounding.AwayFromZero) | 1;
        var k = new double[ks];
        double s2 = 2 * sigma * sigma, sum = 0; int c = (ks - 1) / 2;
        for (int i = 0; i < ks; i++) { k[i] = Math.Exp(-(i - c) * (i - c) / s2); sum += k[i]; }
        for (int i = 0; i < ks; i++) k[i] /= sum;
        return k;
    }

    /// <summary>1D Gaussian smoothing with BORDER_REFLECT_101 (OpenCV default).</summary>
    public static double[] Gaussian1D(double[] src, double sigma)
    {
        int n = src.Length;
        var dst = new double[n];
        if (n == 0) return dst;
        if (n == 1) { dst[0] = src[0]; return dst; }
        var k = GaussianKernel(sigma);
        int c = (k.Length - 1) / 2;
        for (int i = 0; i < n; i++)
        {
            double s = 0;
            for (int j = 0; j < k.Length; j++) s += k[j] * src[Reflect101(i + j - c, n)];
            dst[i] = s;
        }
        return dst;
    }

    public static int Reflect101(int p, int n)
    {
        if (n == 1) return 0;
        while (p < 0 || p >= n)
        {
            if (p < 0) p = -p;
            if (p >= n) p = 2 * n - 2 - p;
        }
        return p;
    }

    /// <summary>Local maxima (p[i] &gt;= p[i-1], p[i] &gt; p[i+1], p[i] &gt; thr), greedy non-maximum suppression by distance.</summary>
    public static List<int> FindPeaks(double[] p, int minDist, double thr)
    {
        var idx = new List<int>();
        for (int i = 1; i < p.Length - 1; i++)
            if (p[i] >= p[i - 1] && p[i] > p[i + 1] && p[i] > thr) idx.Add(i);
        idx = idx.OrderByDescending(i => p[i]).ToList();
        var keep = new List<int>();
        foreach (var i in idx)
            if (keep.All(j => Math.Abs(i - j) >= minDist)) keep.Add(i);
        keep.Sort();
        return keep;
    }

    public static double[] Linspace(double a, double b, int n)
    {
        var r = new double[n];
        if (n == 1) { r[0] = a; return r; }
        for (int i = 0; i < n; i++) r[i] = a + (b - a) * i / (n - 1);
        return r;
    }

    /// <summary>numpy.arange(a, b, step) for floats.</summary>
    public static double[] Arange(double a, double b, double step)
    {
        int n = (int)Math.Ceiling((b - a) / step);
        var r = new double[Math.Max(0, n)];
        for (int i = 0; i < r.Length; i++) r[i] = a + i * step;
        return r;
    }
}
