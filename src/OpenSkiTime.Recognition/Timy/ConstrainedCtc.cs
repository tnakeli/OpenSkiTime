namespace OpenSkiTime.Recognition.Timy;

/// <summary>A grammar position: the allowed classes (1..10 digits, 11 'C', 12 'M') and whether it may be skipped.</summary>
internal readonly record struct Slot(int[] Allowed, bool Optional);

internal sealed class CtcLabel
{
    public int Slot, Cls, T0, T1;
    public double Conf;
    public double[] Dist = Array.Empty<double>();
}

/// <summary>
/// Viterbi decoding of a CTC probability matrix restricted to a fixed slot grammar
/// (e.g. "HH MM SS hh" with value ranges). Spaces and punctuation are folded into the blank class.
/// </summary>
internal static class ConstrainedCtc
{
    public const string Chars = "\00123456789CM";   // index -> char (0 unused)

    private static readonly int[] D = Enumerable.Range(1, 10).ToArray();
    private static readonly int[] D05 = Enumerable.Range(1, 6).ToArray();
    private static readonly int[] D02 = Enumerable.Range(1, 3).ToArray();

    /// <summary>
    /// "NNN Cx" or "NNN CxM": 1-3 digit line number, 'C', channel digit (slot 4), trailing 'M' (slot 5):
    /// null = optional (format not known yet), true = printed, false = not printed.
    /// </summary>
    public static Slot[] Left(bool? suffixM)
    {
        var g = new List<Slot> { new(D, false), new(D, true), new(D, true), new(new[] { 11 }, false), new(D, false) };
        if (suffixM != false) g.Add(new(new[] { 12 }, suffixM == null));
        return g.ToArray();
    }

    /// <summary>
    /// "HH:MM:SS.f…": hour tens optional (space padded), range limits on the tens digits, fraction digits from slot 6 on.
    /// decimals: null = 1-4 (format not known yet), otherwise exactly that many.
    /// </summary>
    public static Slot[] Right(int? decimals)
    {
        var g = new List<Slot> { new(D02, true), new(D, false), new(D05, false), new(D, false), new(D05, false), new(D, false) };
        if (decimals is int n) for (int i = 0; i < n; i++) g.Add(new(D, false));
        else { g.Add(new(D, false)); for (int i = 0; i < 3; i++) g.Add(new(D, true)); }
        return g.ToArray();
    }

    public const int FirstFractionSlot = 6;
    public const int ChannelSlot = 4;
    public const int SuffixSlot = 5;

    public static (double score, List<CtcLabel> labels) Decode(double[,] C, Slot[] slots)
    {
        int T = C.GetLength(0), K = slots.Length, NC = C.GetLength(1);
        var L = new double[T, NC];
        for (int t = 0; t < T; t++) for (int c = 0; c < NC; c++) L[t, c] = Math.Log(Math.Clamp(C[t, c], 1e-9, 1));
        const double NEG = -1e18;
        var st = new List<(int k, int c)>();
        for (int k = 0; k < K; k++) foreach (var c in slots[k].Allowed) st.Add((k, c));
        var sid = new Dictionary<(int, int), int>();
        for (int i = 0; i < st.Count; i++) sid[st[i]] = i;
        int S = st.Count, nb = K + 1;
        var pre = new List<int>[K];
        for (int k = 0; k < K; k++)
        {
            var res = new List<int>(); int j = k - 1;
            while (true) { res.Add(j); if (j < 0 || !slots[j].Optional) break; j--; }
            pre[k] = res;
        }
        // sources: (type 0 = emitting state, 1 = blank state, index)
        var srcV = new (int typ, int j)[S][];
        for (int i = 0; i < S; i++)
        {
            var (k, c) = st[i];
            var lst = new List<(int, int)> { (0, i) };
            foreach (var j in pre[k])
            {
                lst.Add((1, j + 1));
                if (j >= 0) foreach (var c2 in slots[j].Allowed) if (c2 != c) lst.Add((0, sid[(j, c2)]));
            }
            srcV[i] = lst.ToArray();
        }
        var srcB = new (int typ, int j)[nb][];
        for (int b = 0; b < nb; b++)
        {
            var lst = new List<(int, int)> { (1, b) };
            if (b > 0) foreach (var c in slots[b - 1].Allowed) lst.Add((0, sid[(b - 1, c)]));
            srcB[b] = lst.ToArray();
        }
        var Vp = new double[S]; Array.Fill(Vp, NEG);
        var Bp = new double[nb]; Array.Fill(Bp, NEG); Bp[0] = 0;
        var bpV = new int[T, S]; var bpB = new int[T, nb];   // encoded: typ * 1_000_000 + index
        var Vn = new double[S]; var Bn = new double[nb];
        for (int t = 0; t < T; t++)
        {
            for (int b = 0; b < nb; b++)
            {
                double best = NEG; int arg = 1_000_000 + b;
                foreach (var (typ, j) in srcB[b])
                {
                    double v = typ == 1 ? Bp[j] : Vp[j];
                    if (v > best) { best = v; arg = typ * 1_000_000 + j; }
                }
                Bn[b] = best + L[t, 0]; bpB[t, b] = arg;
            }
            for (int i = 0; i < S; i++)
            {
                double best = NEG; int arg = i;
                foreach (var (typ, j) in srcV[i])
                {
                    double v = typ == 1 ? Bp[j] : Vp[j];
                    if (v > best) { best = v; arg = typ * 1_000_000 + j; }
                }
                Vn[i] = best + L[t, st[i].c]; bpV[t, i] = arg;
            }
            (Vp, Vn) = (Vn, Vp); (Bp, Bn) = (Bn, Bp);
        }
        // the path may end after any slot from which only optional slots remain
        double bestEnd = Bp[K]; int cur = 1_000_000 + K;
        for (int kk = K - 1; kk >= 0; kk--)
        {
            if (Bp[kk + 1] > bestEnd) { bestEnd = Bp[kk + 1]; cur = 1_000_000 + kk + 1; }
            foreach (var c in slots[kk].Allowed)
            {
                int i = sid[(kk, c)];
                if (Vp[i] > bestEnd) { bestEnd = Vp[i]; cur = i; }
            }
            if (!slots[kk].Optional) break;
        }
        var path = new int[T];
        for (int t = T - 1; t >= 0; t--)
        {
            path[t] = cur;
            cur = cur >= 1_000_000 ? bpB[t, cur - 1_000_000] : bpV[t, cur];
        }
        var labels = new List<CtcLabel>();
        int prev = -1;
        for (int t = 0; t < T; t++)
        {
            int p = path[t];
            if (p < 1_000_000)
            {
                var (k, c) = st[p];
                if (prev != p) labels.Add(new CtcLabel { Slot = k, Cls = c, T0 = t, T1 = t });
                else labels[^1].T1 = t;
            }
            prev = p;
        }
        foreach (var lb in labels)
        {
            lb.Dist = new double[NC];
            for (int c = 0; c < NC; c++)
            {
                double mx = 0;
                for (int t = lb.T0; t <= lb.T1; t++) mx = Math.Max(mx, C[t, c]);
                lb.Dist[c] = mx;
            }
            lb.Conf = lb.Dist[lb.Cls];
        }
        return (bestEnd, labels);
    }
}
