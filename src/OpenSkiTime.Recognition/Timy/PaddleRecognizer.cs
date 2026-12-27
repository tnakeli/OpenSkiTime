using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace OpenSkiTime.Recognition.Timy;

/// <summary>
/// PaddleOCR (PP-OCRv4) text-line recogniser via ONNX Runtime. Produces per-frame CTC probabilities and
/// reduces the 6625-symbol vocabulary to 13 classes: 0 = blank/separator, 1..10 = digits 0-9, 11 = 'C', 12 = 'M'.
/// </summary>
internal sealed record StripImage(byte[] Px, int W, int H);

internal sealed class PaddleRecognizer : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int[][] _mainIds = new int[12][];
    private readonly int[][] _altIds = new int[12][];
    private readonly int[] _blankIds;
    private readonly bool[] _isOther;
    private readonly int _numClasses;

    public PaddleRecognizer(string modelPath, int threads)
    {
        using (var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL })
        {
            if (threads > 0) so.IntraOpNumThreads = threads;
            _session = new InferenceSession(modelPath, so);
        }
        string? dictText;
        try
        {
            _inputName = _session.InputMetadata.Keys.First();
            if (!_session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out dictText))
                throw new InvalidOperationException("Recognition model has no embedded 'character' dictionary.");
        }
        catch { _session.Dispose(); throw; }
        var chars = new List<string> { "<blank>" };
        chars.AddRange(dictText.Replace("\r", "").Split('\n'));
        if (chars[^1].Length == 0) chars.RemoveAt(chars.Count - 1);
        chars.Add(" ");
        _numClasses = chars.Count;
        var idx = new Dictionary<string, int>();
        for (int i = 1; i < chars.Count; i++) idx.TryAdd(chars[i], i);

        var alike = new Dictionary<char, string>
        {
            ['0'] = "OoDQ", ['1'] = "Il|i!j", ['2'] = "Zz", ['3'] = "", ['4'] = "A", ['5'] = "Ss",
            ['6'] = "b", ['7'] = "", ['8'] = "B", ['9'] = "gq", ['C'] = "c(", ['M'] = "mN",
        };
        var used = new HashSet<int> { 0 };
        const string keys = "0123456789CM";
        for (int j = 0; j < keys.Length; j++)
        {
            _mainIds[j] = new[] { idx[keys[j].ToString()] };
            _altIds[j] = alike[keys[j]].Select(c => c.ToString()).Where(idx.ContainsKey).Select(c => idx[c]).ToArray();
            used.UnionWith(_mainIds[j]); used.UnionWith(_altIds[j]);
        }
        _blankIds = " :.,;：·-_'\"`".Select(c => c.ToString()).Where(idx.ContainsKey).Select(c => idx[c]).ToArray();
        used.UnionWith(_blankIds);
        _isOther = new bool[_numClasses];
        for (int i = 0; i < _numClasses; i++) _isOther[i] = !used.Contains(i);
    }

    private const int NetH = 48;

    private static int NetWidth(StripImage s) => Math.Max(16, (int)Math.Ceiling(NetH * (double)s.W / s.H));

    /// <summary>
    /// Recognises many strips: sorted by network width, grouped (width spread ≤ tolerance, ≤ batchSize per call),
    /// right-padded with white. Output per strip: [T,13] class probabilities, trimmed to the strip's own width.
    /// </summary>
    public List<double[,]> RecognizeBatched(IReadOnlyList<StripImage> strips, int batchSize, int widthTolerance, CancellationToken ct)
    {
        var res = new double[strips.Count][,];
        var order = Enumerable.Range(0, strips.Count).OrderBy(i => NetWidth(strips[i])).ToList();
        int p = 0;
        while (p < order.Count)
        {
            int w0 = NetWidth(strips[order[p]]), q = p;
            while (q < order.Count && q - p < Math.Max(1, batchSize) && NetWidth(strips[order[q]]) - w0 <= widthTolerance) q++;
            var group = order.GetRange(p, q - p);
            ct.ThrowIfCancellationRequested();
            var outp = Run(group.Select(i => strips[i]).ToList());
            for (int j = 0; j < group.Count; j++) res[group[j]] = outp[j];
            p = q;
        }
        return res.ToList();
    }

    private List<double[,]> Run(List<StripImage> strips)
    {
        int N = strips.Count;
        var widths = strips.Select(NetWidth).ToArray();
        int nw = widths.Max();
        var buf = new float[N * 3 * NetH * nw];
        Array.Fill(buf, 1f);   // white padding
        for (int b = 0; b < N; b++)
        {
            var s = strips[b]; int w = widths[b];
            using var src = new Mat(s.H, s.W, MatType.CV_8UC1);
            System.Runtime.InteropServices.Marshal.Copy(s.Px, 0, src.Data, s.Px.Length);
            using var dst = new Mat();
            Cv2.Resize(src, dst, new Size(w, NetH), 0, 0, s.H < NetH ? InterpolationFlags.Cubic : InterpolationFlags.Area);
            var px = new byte[NetH * w];
            System.Runtime.InteropServices.Marshal.Copy(dst.Data, px, 0, px.Length);
            for (int c = 0; c < 3; c++)
            {
                int o = ((b * 3 + c) * NetH) * nw;
                for (int y = 0; y < NetH; y++)
                for (int x = 0; x < w; x++)
                    buf[o + y * nw + x] = (px[y * w + x] / 255f - 0.5f) / 0.5f;
            }
        }
        var input = new DenseTensor<float>(buf, new[] { N, 3, NetH, nw });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
        var outT = results[0].AsTensor<float>();
        int T = outT.Dimensions[1], C = outT.Dimensions[2];
        var flat = outT is DenseTensor<float> dt ? dt.Buffer.ToArray() : outT.ToArray();
        var res = new List<double[,]>(N);
        for (int b = 0; b < N; b++)
        {
            int Tb = Math.Min(T, (int)Math.Ceiling(T * (double)widths[b] / nw));
            var m = new double[Tb, 13];
            for (int t = 0; t < Tb; t++)
            {
                int o = (b * T + t) * C;
                double other = 0;
                for (int c = 0; c < C; c++) if (_isOther[c]) other += flat[o + c];
                double blank = flat[o];
                foreach (var id in _blankIds) blank += flat[o + id];
                m[t, 0] = blank + 0.1 * other;
                for (int j = 0; j < 12; j++)
                {
                    double v = 0;
                    foreach (var id in _mainIds[j]) v += flat[o + id];
                    double a = 0;
                    foreach (var id in _altIds[j]) a += flat[o + id];
                    m[t, 1 + j] = v + 0.5 * a;
                }
            }
            res.Add(m);
        }
        return res;
    }

    public void Dispose() => _session.Dispose();
}
