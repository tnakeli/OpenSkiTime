using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Tesseract;

namespace OpenSkiTime.Recognition;

public sealed partial class TesseractTimingImageRecognizer(string? modelDirectory = null) : ITimingImageRecognizer
{
    private const int ContrastWindowRadius = 15;
    private const int ContrastBorder = ContrastWindowRadius + 1;
    [GeneratedRegex(@"^[ \t]*[0-9]{1,6}[ \t]+C[01OI]{1,2}M?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReceiptPrefix();
    [GeneratedRegex(@"^C[01OI]M$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReceiptChannel();
    // A channel word, possibly fused with its sequence number ("133.C1", "121C1"), as OCR reports it.
    [GeneratedRegex(@"^(?:[0-9]{1,6}\.?)?[C\u20ac][01OoIil]M?$", RegexOptions.CultureInvariant)]
    private static partial Regex PrintedChannelWord();
    public Task<TimingImageText> RecognizeAsync(byte[] image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length is 0 or > 20_000_000) { throw new DomainValidationException("Choose a PNG/JPEG image smaller than 20 MB."); }
        return Task.Run(() => Recognize(image, ct), ct);
    }

    private TimingImageText Recognize(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "tessdata");
        if (!File.Exists(Path.Combine(directory, "eng.traineddata")))
        { throw new DomainValidationException("The offline OCR model is missing. Rebuild or reinstall OpenSkiTime with its tessdata folder."); }
        try
        {
            using var pixels = Pix.LoadFromMemory(bytes);
            if ((long)pixels.Width * pixels.Height > 40_000_000 || pixels.Width < 20 || pixels.Height < 20)
            { throw new DomainValidationException("The image must be between 20 pixels per side and 40 megapixels. Crop the receipt and try again."); }
            using var engine = new TesseractEngine(directory, "eng", EngineMode.LstmOnly);
            engine.SetVariable("preserve_interword_spaces", "1");
            var whole = RecognizeImage(engine, pixels, ct, out _);
            if (whole is not null && Records(whole) > 0 && Proposed(whole) >= MinimumProposedShare * Records(whole)) { return whole; }
            // No receipt was found in the photograph as a whole, or most of its rows stayed unresolved: a small,
            // creased receipt on a patterned background. Locate its printed rows without OCR, crop and enlarge them,
            // and read them again. Both readings follow the same rules; the one that resolves more rows is used.
            var located = RecognizeLocated(engine, pixels, ct);
            if (located is not null && (whole is null || Proposed(located) > Proposed(whole))) { return located; }
            return whole ?? WholeImage(engine, pixels, ct);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException)
        { throw new DomainValidationException("Offline OCR could not load. Install the Microsoft Visual C++ 2015-2022 runtime (x64) and retain the application's native OCR libraries."); }
    }

    // Printed characters about this tall (in pixels) are read reliably; smaller receipts are enlarged up to this limit.
    private const double TargetCharacterHeight = 32;
    private const double MaximumEnlargement = 4;
    private const double MaximumEnlargedPixels = 12_000_000;
    // Sauvola sensitivity for enlarged receipt crops: low, so that faint thermal strokes stay connected.
    private const float LocatedContrastFactor = 0.08f;
    private const double MinimumProposedShare = 0.6;

    private static int Proposed(TimingImageText text) => text.Lines.Count(x => !x.Text.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal)
        && TimingEvidenceMatching.ParseLine("count", x.Text, new DateOnly(2000, 1, 1)).Count > 0);

    private static int Records(TimingImageText text) => Proposed(text)
        + text.Lines.Count(x => x.Text.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal));

    private static TimingImageText? RecognizeLocated(TesseractEngine engine, Pix pixels, CancellationToken ct)
    {
        using var gray = pixels.ConvertTo8(0);
        if (ReceiptTextLocator.Locate(ToRaster(gray, new Rect(0, 0, gray.Width, gray.Height), ct), ct) is not { } block) { return null; }
        var scale = Math.Clamp(TargetCharacterHeight / block.CharacterHeight, 1.0, MaximumEnlargement);
        scale = Math.Min(scale, Math.Sqrt(MaximumEnlargedPixels / ((double)block.Width * block.Height)));
        using var crop = CropGray(gray, new Rect(block.X, block.Y, block.Width, block.Height), ct);
        using var enlarged = scale > 1.05 ? crop.Scale((float)scale, (float)scale) : null;
        var source = enlarged ?? crop;
        var factor = (double)source.Width / crop.Width;
        // Thermal print is faint and the paper is creased: a global threshold breaks thin strokes. Threshold each
        // pixel against its surroundings (a window about two characters tall) before reading.
        var radius = Math.Max(ContrastWindowRadius, (int)Math.Round(block.CharacterHeight * factor));
        // Large crops are thresholded in tiles to bound accumulator memory.
        using var binary = (long)source.Width * source.Height <= 4_000_000
            ? source.BinarizeSauvola(radius, LocatedContrastFactor, true)
            : source.BinarizeSauvolaTiled(radius, LocatedContrastFactor, (source.Width + 2047) / 2048, (source.Height + 2047) / 2048);
        using var target = binary.ConvertTo8(0);
        ct.ThrowIfCancellationRequested();
        // Every OCR pass reads the same enlarged, thresholded crop, so the passes can agree on the same wrong digit.
        // Rows from it are proposed only when the receipt's own digit shapes check each proposed digit.
        if (RecognizeImage(engine, target, ct, out var digitShapes) is not { } found || !digitShapes) { return null; }
        // A row that reaches the edge of the crop (and so possibly of the photograph) may be cut off: it goes to review.
        return new(found.Engine + " / located receipt", found.Lines
            .Select(line => line.Text.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal)
                ? line : MarkImageBoundary(line, target.Width, target.Height))
            .Select(line => line with
            {
                X = block.X + (int)Math.Floor(line.X / factor), Y = block.Y + (int)Math.Floor(line.Y / factor),
                Width = (int)Math.Ceiling(line.Width / factor), Height = (int)Math.Ceiling(line.Height / factor),
            }).ToArray());
    }

    private static TimingImageText WholeImage(TesseractEngine engine, Pix pixels, CancellationToken ct) =>
        new("Tesseract 5.2 / tessdata_fast 8741641",
            ReadLines(engine, pixels, new(0, 0, pixels.Width, pixels.Height), ct).Select(line => MarkImageBoundary(line, pixels.Width, pixels.Height)).ToArray());

    // Reads a receipt in the image, or returns null when no receipt column is found.
    private static TimingImageText? RecognizeImage(TesseractEngine engine, Pix pixels, CancellationToken ct, out bool digitShapes)
    {
        digitShapes = false;
        {
            var words = new List<RecognizedTimingLine>();
            var lines = ReadLines(engine, pixels, new(0, 0, pixels.Width, pixels.Height), ct, words);
            var receiptColumn = FindReceiptColumn(lines, words, pixels.Width, pixels.Height);
            var useLocalContrast = receiptColumn is null;
            receiptColumn ??= FindChannelColumn(words, pixels.Width, pixels.Height);
            if (receiptColumn is { } column)
            {
                var receiptLines = ReadReceiptRows(engine, pixels, column, useLocalContrast, ct, out digitShapes);
                if (receiptLines.Count > 0)
                {
                    // Text beside a detected receipt (another roll, labels, background) has a single reading
                    // and no printed order to check it against: it can be inspected but is never proposed.
                    var outside = lines.Where(x => x.X + x.Width <= column.X1 || x.X >= column.X2
                        || x.Y + x.Height <= column.Y1 || x.Y >= column.Y2)
                        .Select(line => MarkImageBoundary(line, pixels.Width, pixels.Height)).ToArray();
                    var outsideTexts = AlgeReceiptRows.Decide(outside.Select(x => (IReadOnlyList<string>)[x.Text]).ToArray());
                    receiptLines.AddRange(outside.Select((line, i) => line with { Text = outsideTexts[i] }));
                    return new("Tesseract 5.2 / tessdata_fast 8741641 / receipt row alternatives"
                        + (useLocalContrast ? " / localized contrast" : "") + (digitShapes ? " / receipt digit shapes" : ""), receiptLines.OrderBy(x => x.Y).ToArray());
                }
            }
            return null;
        }
    }

    private static List<RecognizedTimingLine> ReadLines(TesseractEngine engine, Pix pixels, Rect area, CancellationToken ct,
        List<RecognizedTimingLine>? words = null)
    {
        using var page = engine.Process(pixels, area, PageSegMode.SingleBlock);
        using var iterator = page.GetIterator();
        var lines = new List<RecognizedTimingLine>();
        iterator.Begin();
        do
        {
            ct.ThrowIfCancellationRequested();
            var text = iterator.GetText(PageIteratorLevel.TextLine)?.Trim();
            if (string.IsNullOrEmpty(text)) { continue; }
            if (iterator.TryGetBoundingBox(PageIteratorLevel.TextLine, out var rect))
            { lines.Add(new(text, rect.X1, rect.Y1, rect.Width, rect.Height)); }
        } while (iterator.Next(PageIteratorLevel.TextLine));
        if (words is not null)
        {
            iterator.Begin();
            do
            {
                ct.ThrowIfCancellationRequested();
                var word = iterator.GetText(PageIteratorLevel.Word)?.Trim();
                if (!string.IsNullOrEmpty(word)
                    && iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var rect))
                { words.Add(new(word, rect.X1, rect.Y1, rect.Width, rect.Height)); }
            } while (iterator.Next(PageIteratorLevel.Word));
        }
        return lines;
    }

    private static Rect? FindChannelColumn(List<RecognizedTimingLine> words, int width, int height)
    {
        // A textured background can become leading text on every line. Locate the repeated
        // fixed-width ALGE channel words independently of those contaminated line bounds.
        var anchors = words.Where(x => x.Height is >= 6 and <= 100 && x.Width > x.Height
            && ReceiptChannel().IsMatch(x.Text)).ToArray();
        if (anchors.Length < 6) { return null; }
        var cluster = anchors.Select(anchor => anchors.Where(x =>
            Math.Abs(x.X - anchor.X) <= Math.Min(x.Width, anchor.Width)
            && x.Height * 2 >= anchor.Height && x.Height <= anchor.Height * 2).ToArray())
            .MaxBy(x => x.Length)!;
        if (cluster.Length < 6) { return null; }
        var lineHeight = cluster.Select(x => x.Height).Order().ElementAt(cluster.Length / 2);
        if (cluster.Max(x => x.Y) - cluster.Min(x => x.Y) < 8 * lineHeight) { return null; }
        var characterWidth = cluster.Select(x => (x.Width + 2) / 3).Order().ElementAt(cluster.Length / 2);
        var left = Math.Max(0, cluster.Min(x => x.X) - 5 * characterWidth);
        var right = Math.Min(width, cluster.Max(x => x.X + x.Width) + 13 * characterWidth);
        var top = Math.Max(0, cluster.Min(x => x.Y) - 2 * lineHeight);
        var bottom = Math.Min(height, cluster.Max(x => x.Y + x.Height) + 2 * lineHeight);
        // Do not truncate longer sequence numbers or fractional timestamps to the nominal
        // receipt width. Use nearby numeric words to extend the working area when needed.
        var numericWords = words.Where(x => x.Text.Any(char.IsAsciiDigit) && x.Y >= top && x.Y < bottom
            && x.Height <= 2 * lineHeight && cluster.Any(anchor =>
                Math.Abs((x.Y + x.Height / 2) - (anchor.Y + anchor.Height / 2)) <= lineHeight
                && x.X >= anchor.X - 8 * characterWidth && x.X <= anchor.X + anchor.Width + 20 * characterWidth)).ToArray();
        if (numericWords.Length > 0)
        {
            var padding = Math.Max(characterWidth, ContrastBorder + 4);
            left = Math.Max(0, Math.Min(left, numericWords.Min(x => x.X) - padding));
            right = Math.Min(width, Math.Max(right, numericWords.Max(x => x.X + x.Width) + padding));
        }
        return right - left > 2 * ContrastBorder && bottom - top > 2 * ContrastBorder
            ? new Rect(left, top, right - left, bottom - top) : null;
    }

    private static Rect? FindReceiptColumn(List<RecognizedTimingLine> lines, List<RecognizedTimingLine> words, int width, int height)
    {
        var anchors = lines.Where(x => x.Height is >= 6 and <= 100 && x.Width > 50
            && ReceiptPrefix().IsMatch(x.Text) && x.Text.Count(char.IsAsciiDigit) >= 8).ToArray();
        if (anchors.Length < 6) { return null; }
        var cluster = anchors.Select(anchor => anchors.Where(x =>
            Math.Abs((x.X + x.Width / 2) - (anchor.X + anchor.Width / 2)) <= Math.Min(x.Width, anchor.Width) / 3).ToArray())
            .MaxBy(x => x.Length)!;
        if (cluster.Length < 6) { return null; }
        var lineHeight = cluster.Select(x => x.Height).Order().ElementAt(cluster.Length / 2);
        if (cluster.Max(x => x.Y) - cluster.Min(x => x.Y) < 8 * lineHeight) { return null; }
        var left = Math.Max(0, cluster.Select(x => x.X).Order().ElementAt(cluster.Length / 10) - lineHeight);
        var right = Math.Min(width, cluster.Select(x => x.X + x.Width).Order().ElementAt(cluster.Length / 2) + lineHeight);
        // Whole-line anchors fail where background text joins a receipt row (for example a laptop label
        // beside the top of the roll). Extend the column over contiguous channel words in its own band.
        var rowTop = cluster.Min(x => x.Y);
        var rowBottom = cluster.Max(x => x.Y + x.Height);
        var channels = words.Where(x => x.X >= left && x.X + x.Width <= right && PrintedChannelWord().IsMatch(x.Text)
            && x.Height * 2 >= lineHeight && x.Height <= lineHeight * 2).OrderBy(x => x.Y).ToArray();
        foreach (var word in channels.Where(x => x.Y < rowTop).Reverse())
        { if (rowTop - (word.Y + word.Height) > 5 * lineHeight) { break; } rowTop = Math.Min(rowTop, word.Y); }
        foreach (var word in channels.Where(x => x.Y + x.Height > rowBottom))
        { if (word.Y - rowBottom > 5 * lineHeight) { break; } rowBottom = Math.Max(rowBottom, word.Y + word.Height); }
        var top = Math.Max(0, rowTop - 2 * lineHeight);
        var bottom = Math.Min(height, rowBottom + 2 * lineHeight);
        return right > left ? new Rect(left, top, right - left, bottom - top) : null;
    }

    private static List<RecognizedTimingLine> ReadReceiptRows(TesseractEngine engine, Pix pixels, Rect column,
        bool useLocalContrast, CancellationToken ct, out bool digitShapes)
    {
        digitShapes = false;
        using var normalized = useLocalContrast ? NormalizeReceipt(pixels, column, ct) : null;
        var workingPixels = normalized ?? pixels;
        var workingArea = normalized is null ? column : new Rect(0, 0, normalized.Width, normalized.Height);
        var rows = ReadLines(engine, workingPixels, workingArea, ct).OrderBy(x => x.Y).ToList();
        if (rows.Count == 0) { return rows; }
        var typicalHeight = rows.Select(x => x.Height).Order().ElementAt(rows.Count / 2);
        using var gray = workingPixels.ConvertTo8(0);
        // Bound memory use: the optional second pass never exceeds 20 megapixels.
        using var enlarged = (long)gray.Width * gray.Height <= 5_000_000 ? gray.Scale(2, 2) : null;
        var glyphSource = enlarged ?? gray;
        var glyphScale = enlarged is null ? 1 : 2;
        // Every physical row keeps all its readings; AlgeReceiptRows decides afterwards, because the receipt's
        // precision and printed time order are only known once all rows have been read.
        var readings = new List<IReadOnlyList<string>>();
        var symbols = new List<IReadOnlyList<(char Text, Rect Box, int Word)>>();
        engine.SetVariable("tessedit_char_whitelist", "0123456789CMO:., ");
        try
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var edgeMargin = Math.Max(2, row.Height / 2);
                if (useLocalContrast && (row.X <= (column.X1 == 0 ? edgeMargin : 2)
                    || row.X + row.Width >= gray.Width - (column.X2 == pixels.Width ? edgeMargin : 2)
                    || row.Y <= (column.Y1 == 0 ? edgeMargin : 2)
                    || row.Y + row.Height >= gray.Height - (column.Y2 == pixels.Height ? edgeMargin : 2)))
                {
                    readings.Add([TimingEvidenceMatching.OcrReviewRequiredPrefix + "Text touches the working image boundary: " + row.Text]);
                    symbols.Add([]);
                    continue;
                }
                // Merged or fragmentary rows keep their single segmentation reading, which cannot be proposed alone.
                if (row.Height > typicalHeight * 2 || row.Height < 6) { readings.Add([row.Text]); symbols.Add([]); continue; }
                var margin = Math.Clamp(typicalHeight / 7, 2, 5);
                var top = Math.Max(0, row.Y - margin);
                var bottom = Math.Min(gray.Height, row.Y + row.Height + margin);
                var alternatives = new List<string> { row.Text };
                IReadOnlyList<(char, Rect, int)> rowSymbols = [];
                void ReadRow(Pix source, int scale)
                {
                    ct.ThrowIfCancellationRequested();
                    var area = new Rect(workingArea.X1 * scale, top * scale,
                        workingArea.Width * scale, (bottom - top) * scale);
                    using var cropped = useLocalContrast ? CropGray(source, area, ct) : null;
                    using var page = engine.Process(cropped ?? source,
                        cropped is null ? area : new Rect(0, 0, cropped.Width, cropped.Height), PageSegMode.SingleLine);
                    alternatives.Add(page.GetText().Trim());
                    if (source == glyphSource) { rowSymbols = ReadSymbols(page, cropped is null ? 0 : area.X1, cropped is null ? 0 : area.Y1); }
                }
                ReadRow(gray, 1);
                if (enlarged is not null) { ReadRow(enlarged, 2); }
                readings.Add(alternatives);
                symbols.Add(rowSymbols);
            }
        }
        finally { engine.SetVariable("tessedit_char_whitelist", ""); }
        var decisions = AlgeReceiptRows.DecideRows(readings, null);
        // Second opinion: calibrate a digit-shape reader on this receipt's agreed rows, then let it settle
        // or veto rows. It only ever adds evidence to the same decision rules.
        var reader = TrainGlyphReader(glyphSource, glyphScale, new Rect(workingArea.X1 * glyphScale, workingArea.Y1 * glyphScale,
            workingArea.Width * glyphScale, workingArea.Height * glyphScale), rows, decisions, symbols, ct);
        if (reader is not null)
        {
            digitShapes = true;
            var independent = reader.CanRead
                ? rows.Select((row, i) => readings[i].Count > 1 ? reader.Read((row.Y + row.Height / 2.0) * glyphScale) : null).ToArray()
                : null;
            decisions = AlgeReceiptRows.DecideRows(readings, independent,
                (i, digits) => reader.Contradicts((rows[i].Y + rows[i].Height / 2.0) * glyphScale, digits));
        }
        var result = rows.Select((row, i) => row with { Text = decisions[i].Text }).ToList();
        return useLocalContrast
            ? result.Select(row => row with { X = row.X + column.X1 + ContrastBorder,
                Y = row.Y + column.Y1 + ContrastBorder }).ToList()
            : result;
    }

    private static List<(char Text, Rect Box, int Word)> ReadSymbols(Page page, int offsetX, int offsetY)
    {
        var found = new List<(char, Rect, int)>();
        using var iterator = page.GetIterator();
        iterator.Begin();
        var word = -1;
        do
        {
            if (iterator.IsAtBeginningOf(PageIteratorLevel.Word)) { word++; }
            var text = iterator.GetText(PageIteratorLevel.Symbol);
            if (text is { Length: 1 } && iterator.TryGetBoundingBox(PageIteratorLevel.Symbol, out var box))
            { found.Add((text[0], new Rect(box.X1 + offsetX, box.Y1 + offsetY, box.Width, box.Height), word)); }
        } while (iterator.Next(PageIteratorLevel.Symbol));
        return found;
    }

    private static ReceiptGlyphReader? TrainGlyphReader(Pix source, int scale, Rect area, List<RecognizedTimingLine> rows,
        IReadOnlyList<AlgeReceiptDecision> decisions, List<IReadOnlyList<(char Text, Rect Box, int Word)>> symbols, CancellationToken ct)
    {
        var training = new List<GlyphTrainingRow>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (decisions[i].Proposed is not { } proposed) { continue; }
            var time = ReceiptGlyphReader.TimeDigits(symbols[i].Select(x => new LabeledGlyph(x.Text,
                x.Box.X1 + x.Box.Width / 2.0, x.Box.Y1 + x.Box.Height / 2.0, x.Box.Width, x.Box.Height)).ToArray(),
                symbols[i].Select(x => x.Word).ToArray(), proposed.Clock + proposed.Fraction);
            if (time is not null) { training.Add(new((rows[i].Y + rows[i].Height / 2.0) * scale, time)); }
        }
        if (training.Count < ReceiptGlyphReader.MinimumTrainingRows) { return null; }
        ct.ThrowIfCancellationRequested();
        return ReceiptGlyphReader.Train(ToRaster(source, area, ct), training);
    }

    // Copies only the receipt column (in the 8-bit source's coordinates) into managed memory.
    private static GrayRaster ToRaster(Pix source, Rect area, CancellationToken ct)
    {
        var x1 = Math.Clamp(area.X1, 0, source.Width); var y1 = Math.Clamp(area.Y1, 0, source.Height);
        var width = Math.Clamp(area.X2, x1, source.Width) - x1; var height = Math.Clamp(area.Y2, y1, source.Height) - y1;
        var data = source.GetData();
        var pixels = new byte[width * height];
        var words = new int[data.WordsPerLine];
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            Marshal.Copy(data.Data + (y + y1) * data.WordsPerLine * 4, words, 0, words.Length);
            for (var x = 0; x < width; x++)
            { var sourceX = x + x1; pixels[y * width + x] = (byte)((words[sourceX / 4] >> (24 - sourceX % 4 * 8)) & 255); }
        }
        return new(width, height, pixels, x1, y1);
    }

    private static RecognizedTimingLine MarkImageBoundary(RecognizedTimingLine line, int width, int height)
    {
        var margin = Math.Max(2, line.Height / 2);
        return line.X <= margin || line.Y <= margin || line.X + line.Width >= width - margin
            || line.Y + line.Height >= height - margin
            ? line with { Text = TimingEvidenceMatching.OcrReviewRequiredPrefix + "Text touches the image boundary: " + line.Text }
            : line;
    }

    private static Pix NormalizeReceipt(Pix pixels, Rect column, CancellationToken ct)
    {
        using var gray = pixels.ConvertTo8(0);
        using var cropped = CropGray(gray, column, ct);
        // Work on a copy: local thresholding retains faint strokes under uneven lighting,
        // while excluding the surrounding fabric from both segmentation and thresholding.
        // The outer ring supplies thresholding context, not recognized content. The
        // resulting origin is shifted by ContrastBorder on both axes. Large images use
        // tiles to bound accumulator memory, then remove the same contextual ring.
        if ((long)cropped.Width * cropped.Height <= 4_000_000)
        {
            using var binary = cropped.BinarizeSauvola(ContrastWindowRadius, 0.08f, false);
            ct.ThrowIfCancellationRequested();
            return binary.ConvertTo8(0);
        }
        using var tiled = cropped.BinarizeSauvolaTiled(ContrastWindowRadius, 0.08f,
            (cropped.Width + 1023) / 1024, (cropped.Height + 1023) / 1024);
        using var tiledGray = tiled.ConvertTo8(0);
        ct.ThrowIfCancellationRequested();
        return CropGray(tiledGray, new Rect(ContrastBorder, ContrastBorder,
            cropped.Width - 2 * ContrastBorder, cropped.Height - 2 * ContrastBorder), ct);
    }

    private static Pix CropGray(Pix source, Rect area, CancellationToken ct)
    {
        var cropped = Pix.Create(area.Width, area.Height, 8);
        try
        {
            var input = source.GetData();
            var output = cropped.GetData();
            var sourceWords = new int[input.WordsPerLine];
            var targetWords = new int[output.WordsPerLine];
            for (var y = 0; y < area.Height; y++)
            {
                ct.ThrowIfCancellationRequested();
                Marshal.Copy(input.Data + (y + area.Y1) * input.WordsPerLine * 4, sourceWords, 0, sourceWords.Length);
                Array.Fill(targetWords, -1);
                for (var x = 0; x < area.Width; x++)
                {
                    var sourceX = x + area.X1;
                    var value = (sourceWords[sourceX / 4] >> (24 - sourceX % 4 * 8)) & 255;
                    var shift = 24 - x % 4 * 8;
                    targetWords[x / 4] = (targetWords[x / 4] & ~(255 << shift)) | (value << shift);
                }
                Marshal.Copy(targetWords, 0, output.Data + y * output.WordsPerLine * 4, targetWords.Length);
            }
            return cropped;
        }
        catch { cropped.Dispose(); throw; }
    }
}
