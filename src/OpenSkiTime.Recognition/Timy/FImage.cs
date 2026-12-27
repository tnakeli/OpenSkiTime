using System.Runtime.InteropServices;
using OpenCvSharp;

namespace OpenSkiTime.Recognition.Timy;

/// <summary>Single-channel float image (row-major) for fast managed pixel loops.</summary>
internal sealed class FImage
{
    public readonly int W, H;
    public readonly float[] D;
    private double? _p995;
    private double? _p995NonZero;

    public FImage(int w, int h, float[]? data = null)
    {
        W = w; H = h; D = data ?? new float[w * h];
    }

    public float this[int y, int x]
    {
        get => D[y * W + x];
        set => D[y * W + x] = value;
    }

    public static FImage FromMat(Mat m)
    {
        using var f = new Mat();
        if (m.Type() != MatType.CV_32FC1) m.ConvertTo(f, MatType.CV_32FC1); else m.CopyTo(f);
        var img = new FImage(f.Cols, f.Rows);
        if (f.IsContinuous()) Marshal.Copy(f.Data, img.D, 0, img.D.Length);
        else { int rows = f.Rows, cols = f.Cols; for (int y = 0; y < rows; y++) Marshal.Copy(f.Ptr(y), img.D, y * cols, cols); }
        return img;
    }

    public Mat ToMat()
    {
        var m = new Mat(H, W, MatType.CV_32FC1);
        Marshal.Copy(D, 0, m.Data, D.Length);
        return m;
    }

    public FImage Clone() => new(W, H, (float[])D.Clone());

    /// <summary>99.5th percentile of all pixel values (cached).</summary>
    public double P995 => _p995 ??= Stats.Percentile(D, 99.5, nonZeroOnly: false);

    /// <summary>99.5th percentile of the non-zero pixel values (cached).</summary>
    public double P995NonZero => _p995NonZero ??= Stats.Percentile(D, 99.5, nonZeroOnly: true);
}
