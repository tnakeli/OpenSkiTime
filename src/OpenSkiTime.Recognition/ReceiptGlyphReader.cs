namespace OpenSkiTime.Recognition;

/// <summary>
/// An 8-bit grayscale raster (0 = black, 255 = white), row-major. It may be a window of a larger image
/// whose top-left pixel is (<paramref name="OriginX"/>, <paramref name="OriginY"/>); glyph positions use image
/// coordinates, and pixels outside the window read as paper (white).
/// </summary>
public sealed record GrayRaster(int Width, int Height, byte[] Pixels, int OriginX = 0, int OriginY = 0);

/// <summary>A printed digit whose value is known from an agreed reading of its receipt row.</summary>
public sealed record LabeledGlyph(char Digit, double CenterX, double CenterY, double Width, double Height);

/// <summary>One agreed receipt row used for calibration: its centre line and its time digits in printed order.</summary>
public sealed record GlyphTrainingRow(double RowCenterY, IReadOnlyList<LabeledGlyph> Digits);

/// <summary>
/// A second, independent reader for the fixed-pitch digits of one photographed receipt. It learns the
/// printed digit shapes and the digit positions from rows that the OCR passes already agree on, then
/// compares each digit position of a disputed row with those shapes. It proposes a digit only with a
/// clear margin over every other digit. Before use it is cross-validated on the agreed rows: shapes
/// learned from one half must never misread a row of the other half, and must read most of them.
/// It never decides alone: its reading is one more alternative for <see cref="AlgeReceiptRows"/>.
/// </summary>
public sealed class ReceiptGlyphReader
{
    public const int MinimumTrainingRows = 8;
    private const int MinimumSamplesPerDigit = 2;
    private const int SampleColumns = 10;
    private const int SampleRows = 14;
    // Normalized cross-correlation thresholds for one digit position. Similar shapes (5, 6, 8, 9) correlate
    // strongly with each other, so the margin is small in absolute terms; both limits apply together.
    public const double MinimumScore = 0.80;
    public const double MinimumMargin = 0.05;
    // Held-out rows the cross-validated reader must read (and, after excluding suspect labels, never misread).
    private const double MinimumHeldOutCoverage = 0.5;
    // Agreed OCR rows can still be wrong together. A held-out row the reader confidently reads differently is
    // excluded from training (its OCR value is then vetoed); more such rows than this share reject the reader.
    private const double MaximumSuspectShare = 0.05;

    private readonly GrayRaster _image;
    private double[]?[] _templates;
    // A veto-only reader knows too few digit shapes, or reads too few rows, to read a row on its own. It only
    // checks proposed digits: a digit that another known shape matches clearly better stops the proposal.
    public bool CanRead { get; private set; }
    private const int MinimumVetoDigits = 6;
    // A veto needs another digit shape that matches at least this well and clearly better than the proposed digit.
    public const double VetoScore = 0.5;
    public const double VetoMargin = 0.05;
    // Vetoes only ever stop proposals, so a veto-only reader may stop some correct rows; beyond this share of
    // the held-out agreed rows it is too unreliable to be useful.
    private const double MaximumFalseVetoShare = 0.4;
    // Digit positions of the training rows. A creased or curved receipt shifts positions unevenly, so the position of
    // a slot in any row is fitted locally from the training rows nearest to it.
    private readonly (double RowY, double[] X, double[] Dy)[] _anchors;
    private readonly double _width, _height, _pitch;
    private const int LocalRows = 8;

    private ReceiptGlyphReader(GrayRaster image, double[][] templates, (double, double[], double[])[] anchors,
        double width, double height, double pitch)
    { _image = image; _templates = templates; _anchors = anchors; _width = width; _height = height; _pitch = pitch; }

    public int DigitCount => _anchors[0].X.Length;

    /// <summary>
    /// Selects the time digits from the recognized symbols of one row (in reading order, each with the index of
    /// its recognized word), or null unless the digits in the words after the channel word are exactly
    /// <paramref name="expected"/>. The channel word must hold only the channel (C, one or two channel digits and
    /// an optional M, after an optional sequence number): when a lost space joins channel and time, a one- or
    /// two-digit channel cannot be told apart from a one- or two-digit hour, so the row is not used.
    /// </summary>
    public static IReadOnlyList<LabeledGlyph>? TimeDigits(IReadOnlyList<LabeledGlyph> symbols, IReadOnlyList<int> words, string expected)
    {
        ArgumentNullException.ThrowIfNull(symbols); ArgumentNullException.ThrowIfNull(words); ArgumentNullException.ThrowIfNull(expected);
        if (words.Count != symbols.Count) { throw new ArgumentException("Every symbol needs its word index.", nameof(words)); }
        var channel = symbols.ToList().FindLastIndex(x => x.Digit is 'C' or 'c' or '€');
        if (channel < 0) { return null; }
        var rest = Enumerable.Range(channel + 1, symbols.Count - channel - 1).TakeWhile(k => words[k] == words[channel]).Select(k => symbols[k].Digit).ToArray();
        var channelDigits = rest.Length > 0 && rest[^1] == 'M' ? rest[..^1] : rest;
        if (channelDigits.Length is < 1 or > 2 || channelDigits.Any(c => "01OoIil".IndexOf(c, StringComparison.Ordinal) < 0)) { return null; }
        var time = Enumerable.Range(0, symbols.Count).Where(k => words[k] != words[channel] && k > channel && char.IsAsciiDigit(symbols[k].Digit))
            .Select(k => symbols[k]).ToArray();
        return time.Select(x => x.Digit).SequenceEqual(expected) ? time : null;
    }

    /// <summary>Calibrates on agreed rows, or returns null when they are too few, inconsistent or not reproduced.</summary>
    public static ReceiptGlyphReader? Train(GrayRaster image, IReadOnlyList<GlyphTrainingRow> rows)
    {
        ArgumentNullException.ThrowIfNull(image); ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count < MinimumTrainingRows) { return null; }
        var count = rows[0].Digits.Count;
        if (count == 0 || rows.Any(x => x.Digits.Count != count)) { return null; }
        if (rows.Any(r => r.Digits.Any(x => !char.IsAsciiDigit(x.Digit)))) { throw new ArgumentException("Training digits must be 0-9.", nameof(rows)); }
        var glyphs = rows.SelectMany(x => x.Digits).ToArray();
        var height = Median(glyphs.Select(x => x.Height));
        var gaps = rows.SelectMany(r => r.Digits.Zip(r.Digits.Skip(1), (a, b) => b.CenterX - a.CenterX)).Where(x => x > 0).ToArray();
        if (gaps.Length == 0) { return null; }
        // Digit positions are a fixed-pitch grid; separators add wider gaps. The narrowest common gap is the pitch.
        var pitch = Median(gaps.Order().Take(Math.Max(1, gaps.Length / 2)));
        // Sample slightly narrower than the pitch so that neighbouring digits do not enter the comparison.
        var width = pitch * 0.85;
        if (height < 6 || pitch < 3) { return null; }
        var anchors = rows.Select(r => (r.RowCenterY, r.Digits.Select(d => d.CenterX).ToArray(), r.Digits.Select(d => d.CenterY - r.RowCenterY).ToArray()))
            .OrderBy(x => x.RowCenterY).ToArray();
        // Each row's positions, predicted from its neighbours alone, must agree with where its digits were found.
        var residual = anchors.SelectMany((a, i) => Enumerable.Range(0, count).Select(k =>
            Math.Abs(a.Item2[k] - LocalSlot(anchors.Where((_, j) => j != i).ToArray(), k, a.RowCenterY).X)));
        if (Median(residual) > pitch / 4) { return null; }
        var reader = new ReceiptGlyphReader(image, [], anchors, width, height, pitch);
        return reader.TrainFull(rows) ?? reader.TrainVeto(rows);
    }

    private ReceiptGlyphReader? TrainFull(IReadOnlyList<GlyphTrainingRow> rows)
    {
        var reader = this;
        if (rows.SelectMany(x => x.Digits).GroupBy(x => x.Digit).Count(g => g.Count() >= MinimumSamplesPerDigit) < 10) { return null; }
        // Two-fold cross-validation: shapes learned from one half read the other half. A few disagreeing rows
        // are treated as suspect labels and removed; the remaining rows must then cross-validate without error.
        var first = reader.CrossValidate(rows);
        if (first is null || first.Value.Misread.Count > Math.Max(1, (int)(MaximumSuspectShare * rows.Count))) { return null; }
        var trusted = rows.Where(x => !first.Value.Misread.Contains(x)).ToArray();
        if (trusted.Length < MinimumTrainingRows) { return null; }
        var second = first.Value.Misread.Count == 0 ? first : reader.CrossValidate(trusted);
        if (second is null || second.Value.Misread.Count > 0 || second.Value.Read < MinimumHeldOutCoverage * trusted.Length) { return null; }
        var all = reader.LearnTemplates(trusted);
        if (all is null) { return null; }
        reader._templates = all;
        reader.CanRead = true;
        return reader;
    }

    // Veto-only: shapes learned from one half must rarely contradict the agreed digits of the other half.
    private ReceiptGlyphReader? TrainVeto(IReadOnlyList<GlyphTrainingRow> rows)
    {
        var halves = new[] { rows.Where((_, i) => i % 2 == 0).ToArray(), rows.Where((_, i) => i % 2 == 1).ToArray() };
        var vetoes = 0;
        for (var fold = 0; fold < 2; fold++)
        {
            var templates = LearnTemplates(halves[fold], everyDigit: false);
            if (templates is null) { return null; }
            _templates = templates;
            vetoes += halves[1 - fold].Count(row => Contradicts(row.RowCenterY, string.Concat(row.Digits.Select(x => x.Digit))));
        }
        if (vetoes > MaximumFalseVetoShare * rows.Count) { return null; }
        var all = LearnTemplates(rows, everyDigit: false);
        if (all is null) { return null; }
        _templates = all;
        CanRead = false;
        return this;
    }

    private (int Read, HashSet<GlyphTrainingRow> Misread)? CrossValidate(IReadOnlyList<GlyphTrainingRow> rows)
    {
        var halves = new[] { rows.Where((_, i) => i % 2 == 0).ToArray(), rows.Where((_, i) => i % 2 == 1).ToArray() };
        var read = 0; var misread = new HashSet<GlyphTrainingRow>(ReferenceEqualityComparer.Instance);
        for (var fold = 0; fold < 2; fold++)
        {
            var templates = LearnTemplates(halves[fold]);
            if (templates is null) { return null; }
            _templates = templates;
            foreach (var row in halves[1 - fold])
            {
                var value = ReadDigits(row.RowCenterY);
                if (value is null) { continue; }
                if (value == string.Concat(row.Digits.Select(x => x.Digit))) { read++; } else { misread.Add(row); }
            }
        }
        return (read, misread);
    }

    // Templates come from the fitted grid, not from OCR symbol boxes (which merge and split glyphs).
    // Each sample is then aligned to the current template of its known digit, refining the templates twice.
    private double[]?[]? LearnTemplates(IReadOnlyList<GlyphTrainingRow> rows, bool everyDigit = true)
    {
        var trained = rows.SelectMany(x => x.Digits).GroupBy(x => x.Digit).Count(g => g.Count() >= MinimumSamplesPerDigit);
        if (trained < (everyDigit ? 10 : MinimumVetoDigits)) { return null; }
        var templates = new double[]?[10];
        var patch = new double[PatchSize];
        for (var pass = 0; pass < 3; pass++)
        {
            var sums = Enumerable.Range(0, 10).Select(_ => new double[PatchSize]).ToArray();
            var samples = new int[10];
            foreach (var row in rows)
            {
                for (var k = 0; k < row.Digits.Count; k++)
                {
                    var digit = row.Digits[k].Digit - '0';
                    if (pass > 0 && templates[digit] is null) { continue; }
                    var grid = GridAt(Slot(k, row.RowCenterY));
                    var found = pass == 0 ? Fill(grid, 0, 0, patch) : Best(grid, templates[digit]!, patch);
                    if (!found) { continue; }
                    samples[digit]++;
                    for (var i = 0; i < PatchSize; i++) { sums[digit][i] += patch[i]; }
                }
            }
            // A digit needs printed (non-blank) samples and a shape; a blank template would never compete. Without
            // them every digit is required for a full reader; a veto-only reader leaves that digit without a shape.
            var next = new double[]?[10];
            for (var d = 0; d < 10; d++)
            {
                if (samples[d] >= MinimumSamplesPerDigit && Normalize(sums[d])) { next[d] = sums[d]; }
                else if (everyDigit) { return null; }
            }
            if (next.Count(x => x is not null) < (everyDigit ? 10 : MinimumVetoDigits)) { return null; }
            templates = next;
        }
        return templates;
    }

    /// <summary>Reads the digits of the row centred at <paramref name="rowCenterY"/>, or null if any digit is unclear.</summary>
    public string? Read(double rowCenterY) => CanRead ? ReadDigits(rowCenterY) : null;

    private string? ReadDigits(double rowCenterY)
    {
        if (_templates.Any(x => x is null)) { return null; }
        var digits = new char[DigitCount];
        var patch = new double[PatchSize];
        for (var k = 0; k < digits.Length; k++)
        {
            var scores = Scores(k, rowCenterY, patch);
            int first = 0, second = 1;
            if (scores[second] > scores[first]) { (first, second) = (second, first); }
            for (var d = 2; d < 10; d++)
            {
                if (scores[d] > scores[first]) { second = first; first = d; }
                else if (scores[d] > scores[second]) { second = d; }
            }
            if (scores[first] < MinimumScore || scores[first] - scores[second] < MinimumMargin) { return null; }
            digits[k] = (char)('0' + first);
        }
        return new string(digits);
    }

    private (double X, double Y) Slot(int k, double rowCenterY) => LocalSlot(_anchors, k, rowCenterY);

    // Position of slot k in the row centred at rowCenterY: a straight-line fit of the slot over the nearest rows.
    private static (double X, double Y) LocalSlot((double RowY, double[] X, double[] Dy)[] anchors, int k, double rowCenterY)
    {
        // At least half of the rows: a narrower fit follows creases but extrapolates badly beyond the training rows.
        var near = anchors.OrderBy(a => Math.Abs(a.RowY - rowCenterY)).ThenBy(a => a.RowY).Take(Math.Max(LocalRows, anchors.Length / 2)).ToArray();
        var line = Fit(near.Select(a => (a.RowY, a.X[k])).ToArray());
        return (line.A + line.B * rowCenterY, rowCenterY + Median(near.Select(a => a.Dy[k])));
    }

    private const int PatchSize = SampleColumns * SampleRows;

    // Integer sample positions and bilinear weights of a patch; integer shifts reuse the same weights.
    private sealed record Grid(int[] X, double[] Fx, int[] Y, double[] Fy);

    private Grid GridAt((double X, double Y) centre)
    {
        var x = new int[SampleColumns]; var fx = new double[SampleColumns];
        var y = new int[SampleRows]; var fy = new double[SampleRows];
        for (var c = 0; c < SampleColumns; c++)
        {
            var position = centre.X - _width / 2 + (c + 0.5) * _width / SampleColumns - _image.OriginX;
            x[c] = (int)Math.Floor(position); fx[c] = position - x[c];
        }
        for (var r = 0; r < SampleRows; r++)
        {
            var position = centre.Y - _height / 2 + (r + 0.5) * _height / SampleRows - _image.OriginY;
            y[r] = (int)Math.Floor(position); fy[r] = position - y[r];
        }
        return new(x, fx, y, fy);
    }

    private IEnumerable<(int Dx, int Dy)> Shifts()
    {
        var searchX = Math.Max(1, (int)Math.Round(_pitch / 4)); var searchY = Math.Max(1, (int)Math.Round(_height / 4));
        for (var dy = -searchY; dy <= searchY; dy++) { for (var dx = -searchX; dx <= searchX; dx++) { yield return (dx, dy); } }
    }

    // Samples the shifted patch, normalized to zero mean and unit length; false for a blank patch.
    private bool Fill(Grid grid, int dx, int dy, double[] patch)
    {
        var width = _image.Width; var height = _image.Height; var pixels = _image.Pixels;
        if (grid.X[0] + dx >= 0 && grid.Y[0] + dy >= 0 && grid.X[^1] + dx + 1 < width && grid.Y[^1] + dy + 1 < height)
        {
            // Fast path: the whole patch lies inside the raster.
            for (var r = 0; r < SampleRows; r++)
            {
                var row = (grid.Y[r] + dy) * width; var fy = grid.Fy[r];
                for (var c = 0; c < SampleColumns; c++)
                {
                    var i = row + grid.X[c] + dx; var fx = grid.Fx[c];
                    patch[r * SampleColumns + c] = (pixels[i] * (1 - fx) + pixels[i + 1] * fx) * (1 - fy)
                        + (pixels[i + width] * (1 - fx) + pixels[i + width + 1] * fx) * fy;
                }
            }
            return Normalize(patch);
        }
        double At(int px, int py) => px < 0 || py < 0 || px >= width || py >= height ? 255 : pixels[py * width + px];
        for (var r = 0; r < SampleRows; r++)
        {
            var y0 = grid.Y[r] + dy; var fy = grid.Fy[r];
            for (var c = 0; c < SampleColumns; c++)
            {
                var x0 = grid.X[c] + dx; var fx = grid.Fx[c];
                patch[r * SampleColumns + c] = (At(x0, y0) * (1 - fx) + At(x0 + 1, y0) * fx) * (1 - fy)
                    + (At(x0, y0 + 1) * (1 - fx) + At(x0 + 1, y0 + 1) * fx) * fy;
            }
        }
        return Normalize(patch);
    }

    // The shifted patch that best matches the template, written to patch.
    /// <summary>
    /// True when a known digit shape matches some position clearly better (by <see cref="VetoMargin"/>) than the
    /// proposed digit there. Positions whose proposed digit has no learned shape are not checked.
    /// </summary>
    public bool Contradicts(double rowCenterY, string digits)
    {
        ArgumentNullException.ThrowIfNull(digits);
        if (digits.Length != DigitCount || !digits.All(char.IsAsciiDigit)) { return false; }
        var patch = new double[PatchSize];
        for (var k = 0; k < digits.Length; k++)
        {
            var proposed = digits[k] - '0';
            if (_templates[proposed] is null) { continue; }
            var scores = Scores(k, rowCenterY, patch);
            var best = Enumerable.Range(0, 10).Where(d => _templates[d] is not null).MaxBy(d => scores[d]);
            if (best != proposed && scores[best] >= VetoScore && scores[best] - scores[proposed] >= VetoMargin) { return true; }
        }
        return false;
    }

    // The best correlation of every known digit shape with slot k over the shift window (-1 for unknown shapes).
    private double[] Scores(int k, double rowCenterY, double[] patch)
    {
        var scores = new double[10];
        Array.Fill(scores, -1);
        var grid = GridAt(Slot(k, rowCenterY));
        foreach (var (dx, dy) in Shifts())
        {
            if (!Fill(grid, dx, dy, patch)) { continue; }
            for (var d = 0; d < 10; d++) { if (_templates[d] is { } template) { scores[d] = Math.Max(scores[d], Dot(patch, template)); } }
        }
        return scores;
    }

    private bool Best(Grid grid, double[] template, double[] patch)
    {
        var candidate = new double[PatchSize];
        var best = double.MinValue;
        foreach (var (dx, dy) in Shifts())
        {
            if (!Fill(grid, dx, dy, candidate)) { continue; }
            var score = Dot(candidate, template);
            if (score > best) { best = score; Array.Copy(candidate, patch, PatchSize); }
        }
        return best > double.MinValue;
    }

    private static bool Normalize(double[] values)
    {
        var mean = 0.0;
        for (var i = 0; i < values.Length; i++) { mean += values[i]; }
        mean /= values.Length;
        var norm = 0.0;
        for (var i = 0; i < values.Length; i++) { values[i] -= mean; norm += values[i] * values[i]; }
        norm = Math.Sqrt(norm);
        if (norm < 1e-6) { Array.Clear(values); return false; }
        for (var i = 0; i < values.Length; i++) { values[i] /= norm; }
        return true;
    }

    // Four fixed accumulators: fast, and the same summation order (hence the same result) on every processor.
    private static double Dot(double[] a, double[] b)
    {
        double s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        var i = 0;
        for (; i + 3 < a.Length; i += 4) { s0 += a[i] * b[i]; s1 += a[i + 1] * b[i + 1]; s2 += a[i + 2] * b[i + 2]; s3 += a[i + 3] * b[i + 3]; }
        for (; i < a.Length; i++) { s0 += a[i] * b[i]; }
        return s0 + s1 + s2 + s3;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static (double A, double B) Fit((double X, double Y)[] points)
    {
        var mx = points.Average(p => p.X); var my = points.Average(p => p.Y);
        var sxx = points.Sum(p => (p.X - mx) * (p.X - mx));
        var b = sxx < 1e-9 ? 0 : points.Sum(p => (p.X - mx) * (p.Y - my)) / sxx;
        return (my - b * mx, b);
    }
}
