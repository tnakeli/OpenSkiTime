namespace OpenSkiTime.Recognition;

/// <summary>A block of printed receipt rows: its bounds in the analysed raster and the typical character height.</summary>
public sealed record ReceiptTextBlock(int X, int Y, int Width, int Height, double CharacterHeight, int Lines);

/// <summary>
/// Finds the printed rows of a receipt in a photograph without OCR, so that the rows can be cropped and enlarged
/// before they are read. OCR page analysis fails on a small receipt in a large photograph with a patterned
/// background: the characters are too small and the background breaks the page layout. Printed characters are
/// small dark marks of one height, side by side in rows; rows of the same height stacked over the same horizontal
/// band form the receipt. Nothing here reads a digit, so it never changes what a row says.
/// </summary>
public static class ReceiptTextLocator
{
    private const int MinimumCharacterHeight = 5;
    private const int MaximumCharacterHeight = 120;
    // A record (sequence, channel, HH MM SS ff) has at least nine marks even when separators are lost.
    private const int MinimumMarksPerLine = 8;
    public const int MinimumLines = 6;

    public static ReceiptTextBlock? Locate(GrayRaster image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Width < 20 || image.Height < 20) { return null; }
        var dark = DarkMask(image, 16, ct);
        var marks = Components(dark, image.Width, image.Height, ct);
        // Character-shaped marks: not wider than tall (a "1" may be very narrow), not tiny, not huge.
        var characters = marks.Where(m => m.Height is >= MinimumCharacterHeight and <= MaximumCharacterHeight
            && m.Width <= m.Height * 1.3 && m.Height <= m.Width * 8 && m.Pixels >= m.Height).ToArray();
        if (characters.Length < MinimumLines * MinimumMarksPerLine) { return null; }
        var lines = Lines(characters, ct).Where(x => x.Count >= MinimumMarksPerLine).ToArray();
        if (lines.Length < MinimumLines) { return null; }
        // The receipt: the most lines of one character height that share a horizontal band.
        var best = lines.Select(anchor => lines.Where(x => x.CharacterHeight <= anchor.CharacterHeight * 1.4
                && x.CharacterHeight * 1.4 >= anchor.CharacterHeight
                && Overlap(x.X1, x.X2, anchor.X1, anchor.X2) >= 0.5 * Math.Min(x.X2 - x.X1, anchor.X2 - anchor.X1)).ToArray())
            .MaxBy(x => x.Length)!;
        if (best.Length < MinimumLines) { return null; }
        var height = Median(best.Select(x => x.CharacterHeight));
        var padding = (int)Math.Ceiling(1.5 * height);
        var x1 = Math.Max(0, best.Min(x => x.X1) - padding);
        var y1 = Math.Max(0, best.Min(x => x.Y1) - padding);
        var x2 = Math.Min(image.Width, best.Max(x => x.X2) + padding);
        var y2 = Math.Min(image.Height, best.Max(x => x.Y2) + padding);
        return new(x1 + image.OriginX, y1 + image.OriginY, x2 - x1, y2 - y1, height, best.Length);
    }

    private static double Overlap(int a1, int a2, int b1, int b2) => Math.Max(0, Math.Min(a2, b2) - Math.Max(a1, b1));

    // Marks darker than their surroundings (a local mean over a window larger than a character),
    // so that shadows, folds and uneven lighting do not matter.
    internal static bool[] DarkMask(GrayRaster image, int radius, CancellationToken ct)
    {
        int width = image.Width, height = image.Height;
        radius = Math.Clamp(radius, 1, 120);
        var pixels = image.Pixels;
        var rows = new ushort[width * height];
        for (var y = 0; y < height; y++)
        {
            var offset = y * width; var sum = 0;
            for (var x = -radius - 1; x < radius; x++) { sum += pixels[offset + Math.Clamp(x, 0, width - 1)]; }
            for (var x = 0; x < width; x++)
            {
                sum += pixels[offset + Math.Min(x + radius, width - 1)] - pixels[offset + Math.Max(x - radius - 1, 0)];
                rows[offset + x] = (ushort)sum;
            }
        }
        ct.ThrowIfCancellationRequested();
        var dark = new bool[width * height];
        var window = (2 * radius + 1) * (2 * radius + 1);
        var columns = new int[width];
        for (var y = -radius - 1; y < radius; y++) { var row = Math.Clamp(y, 0, height - 1) * width; for (var x = 0; x < width; x++) { columns[x] += rows[row + x]; } }
        for (var y = 0; y < height; y++)
        {
            var add = Math.Min(y + radius, height - 1) * width; var remove = Math.Max(y - radius - 1, 0) * width;
            var offset = y * width;
            for (var x = 0; x < width; x++)
            {
                columns[x] += rows[add + x] - rows[remove + x];
                var mean = columns[x] / (double)window;
                var value = pixels[offset + x];
                dark[offset + x] = value < mean * 0.85 && mean - value >= 12;
            }
            if ((y & 255) == 0) { ct.ThrowIfCancellationRequested(); }
        }
        return dark;
    }

    private readonly record struct Mark(int X1, int Y1, int X2, int Y2, int Pixels)
    {
        public int Width => X2 - X1 + 1;
        public int Height => Y2 - Y1 + 1;
        public double CenterX => (X1 + X2) / 2.0;
        public double CenterY => (Y1 + Y2) / 2.0;
    }

    private static List<Mark> Components(bool[] dark, int width, int height, CancellationToken ct)
    {
        var seen = new bool[dark.Length];
        var stack = new Stack<int>();
        var marks = new List<Mark>();
        for (var start = 0; start < dark.Length; start++)
        {
            if (!dark[start] || seen[start]) { continue; }
            if ((marks.Count & 4095) == 0) { ct.ThrowIfCancellationRequested(); }
            int x1 = int.MaxValue, y1 = int.MaxValue, x2 = -1, y2 = -1, count = 0;
            seen[start] = true; stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop(); var px = p % width; var py = p / width; count++;
                x1 = Math.Min(x1, px); x2 = Math.Max(x2, px); y1 = Math.Min(y1, py); y2 = Math.Max(y2, py);
                for (var dy = -1; dy <= 1; dy++)
                {
                    var ny = py + dy; if (ny < 0 || ny >= height) { continue; }
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = px + dx; if (nx < 0 || nx >= width) { continue; }
                        var n = ny * width + nx;
                        if (dark[n] && !seen[n]) { seen[n] = true; stack.Push(n); }
                    }
                }
            }
            marks.Add(new(x1, y1, x2, y2, count));
        }
        return marks;
    }

    private sealed record Line(int X1, int Y1, int X2, int Y2, int Count, double CharacterHeight);

    // Joins neighbouring marks of similar height on the same baseline into lines.
    private static List<Line> Lines(Mark[] marks, CancellationToken ct)
    {
        var order = marks.OrderBy(m => m.CenterY).ToArray();
        var parent = Enumerable.Range(0, order.Length).ToArray();
        int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        for (var i = 0; i < order.Length; i++)
        {
            if ((i & 4095) == 0) { ct.ThrowIfCancellationRequested(); }
            var a = order[i];
            for (var j = i + 1; j < order.Length && order[j].CenterY - a.CenterY <= 0.35 * a.Height; j++)
            {
                var b = order[j];
                if (b.Height > a.Height * 1.4 || a.Height > b.Height * 1.4) { continue; }
                var gap = Math.Max(a.X1, b.X1) - Math.Min(a.X2, b.X2);
                if (gap > 1.6 * Math.Max(a.Height, b.Height)) { continue; }
                parent[Find(i)] = Find(j);
            }
        }
        return Enumerable.Range(0, order.Length).GroupBy(Find).Select(g =>
        {
            var members = g.Select(i => order[i]).ToArray();
            return new Line(members.Min(m => m.X1), members.Min(m => m.Y1), members.Max(m => m.X2) + 1, members.Max(m => m.Y2) + 1,
                members.Length, Median(members.Select(m => (double)m.Height)));
        }).ToList();
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }
}
