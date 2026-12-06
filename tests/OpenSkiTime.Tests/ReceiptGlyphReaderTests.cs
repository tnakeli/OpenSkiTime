using OpenSkiTime.Recognition;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ReceiptGlyphReaderTests
{
    // A 5x7 dot-matrix digit font, similar to a thermal receipt printer.
    private static readonly string[][] Font =
    [
        ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
        ["11111", "00010", "00100", "00010", "00001", "10001", "01110"],
        ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ["00110", "01000", "10000", "11110", "10001", "10001", "01110"],
        ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ["01110", "10001", "10001", "01111", "00001", "00010", "01100"],
    ];
    private const int Dot = 3, Pitch = 18, RowSpacing = 32, Left = 20, Top = 20;

    // Cell positions of the ten time digits in "HH:MM:SS.ffff" (separators occupy a cell each).
    private static readonly int[] Cells = [0, 1, 3, 4, 6, 7, 9, 10, 11, 12];

    private static (GrayRaster Image, string[] Rows) Receipt(int count, int seed, char? blankDigit = null)
    {
        var random = new Random(seed);
        var rows = Enumerable.Range(0, count).Select(_ => string.Concat(Enumerable.Range(0, 10).Select(_ => (char)('0' + random.Next(10))))).ToArray();
        var width = Left * 2 + 13 * Pitch; var height = Top * 2 + count * RowSpacing;
        var ink = new double[width * height];
        for (var r = 0; r < count; r++)
        {
            // A slight slope, as in a receipt photographed at an angle.
            var y0 = Top + r * RowSpacing;
            for (var k = 0; k < 10; k++)
            {
                var x0 = Left + Cells[k] * Pitch + r / 6;
                if (rows[r][k] == blankDigit) { continue; } // printed too faintly to see
                var glyph = Font[rows[r][k] - '0'];
                for (var gy = 0; gy < 7; gy++)
                {
                    for (var gx = 0; gx < 5; gx++)
                    {
                        if (glyph[gy][gx] != '1') { continue; }
                        for (var dy = 0; dy < Dot; dy++) { for (var dx = 0; dx < Dot; dx++) { ink[(y0 + gy * Dot + dy) * width + x0 + gx * Dot + dx] = 1; } }
                    }
                }
            }
        }
        // Blur: a 3x3 box filter, then the printed contrast of a faded receipt.
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                double sum = 0; var n = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (x + dx < 0 || y + dy < 0 || x + dx >= width || y + dy >= height) { continue; }
                        sum += ink[(y + dy) * width + x + dx]; n++;
                    }
                }
                pixels[y * width + x] = (byte)Math.Round(235 - 150 * sum / n);
            }
        }
        return (new(width, height, pixels), rows);
    }

    private static double RowCenter(int row) => Top + row * RowSpacing + 7 * Dot / 2.0;

    private static GlyphTrainingRow Training(string digits, int row, Random jitter) => new(RowCenter(row), digits.Select((d, k) =>
        // OCR symbol boxes are imprecise: shift every centre by up to two pixels.
        new LabeledGlyph(d, Left + Cells[k] * Pitch + row / 6 + 5 * Dot / 2.0 + jitter.Next(-2, 3), RowCenter(row) + jitter.Next(-1, 2),
            5 * Dot + jitter.Next(-1, 2), 7 * Dot)).ToArray());

    [Fact]
    public void LearnsReceiptDigitShapesAndReadsUnseenRows()
    {
        var (image, rows) = Receipt(36, 4);
        var jitter = new Random(9);
        var reader = ReceiptGlyphReader.Train(image, Enumerable.Range(0, 24).Select(i => Training(rows[i], i, jitter)).ToArray());
        Assert.NotNull(reader);
        Assert.Equal(10, reader.DigitCount);
        for (var i = 24; i < rows.Length; i++) { Assert.Equal(rows[i], reader.Read(RowCenter(i))); }
        // Blank paper below the last row has no digits to propose.
        Assert.Null(reader.Read(RowCenter(rows.Length + 1)));
    }

    [Fact]
    public void ExcludesAnAgreedButWrongRowFromTrainingSoThatItCanBeVetoed()
    {
        var (image, rows) = Receipt(36, 4);
        var jitter = new Random(9);
        // Every OCR pass read one digit of row 5 identically wrong; the row was nevertheless agreed.
        var wrong = rows[5][..9] + (char)('0' + (rows[5][9] - '0' + 5) % 10);
        var training = Enumerable.Range(0, 24).Select(i => Training(i == 5 ? wrong : rows[i], i, jitter)).ToArray();
        var reader = ReceiptGlyphReader.Train(image, training);
        Assert.NotNull(reader);
        Assert.Equal(rows[5], reader.Read(RowCenter(5)));
    }

    [Theory]
    // A one-digit hour has only nine time digits: neither a one- nor a two-digit channel lends it a digit.
    [InlineData("139 C0 9:01:12.3456", null)]
    [InlineData("139 C00 9:01:12.3456", null)]
    [InlineData("139 C0 09:01:12.3456", 7)]
    [InlineData("139 C00 09:01:12.3456", 8)]
    [InlineData("139C0M 09:01:12.3456", 7)]
    // A lost space joins channel and time: C0|09 and C00|9 look the same, so the row is not used.
    [InlineData("139 C009:01:12.3456", null)]
    [InlineData("139 09:01:12.3456", null)]
    public void TimeDigitsNeverBorrowAChannelDigitForTheHour(string text, int? firstTimeDigit)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Each character is one symbol at x = 10 * index; spaces separate recognized words.
        var symbols = new List<LabeledGlyph>(); var words = new List<int>(); var word = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == ' ') { word++; continue; }
            symbols.Add(new LabeledGlyph(text[i], i * 10, 0, 8, 12)); words.Add(word);
        }
        var time = ReceiptGlyphReader.TimeDigits(symbols, words, "0901123456");
        if (firstTimeDigit is null) { Assert.Null(time); return; }
        Assert.NotNull(time);
        Assert.Equal("0901123456", string.Concat(time.Select(x => x.Digit)));
        Assert.Equal(firstTimeDigit.Value * 10.0, time[0].CenterX);
    }

    [Fact]
    public void RejectsNonDigitTrainingLabels()
    {
        var (image, rows) = Receipt(36, 4);
        var jitter = new Random(9);
        var training = Enumerable.Range(0, 24).Select(i => Training(rows[i], i, jitter)).ToArray();
        training[3] = training[3] with { Digits = training[3].Digits.Select((g, k) => k == 2 ? g with { Digit = ':' } : g).ToArray() };
        Assert.Throws<ArgumentException>(() => ReceiptGlyphReader.Train(image, training));
    }

    [Fact]
    public void ADigitWithoutPrintedSamplesLeavesOnlyAVetoReader()
    {
        // Labels name the digit 9, but none of its glyphs is visible: no shape can be learned for it, so the
        // reader can never read a row; it may only check the digits whose shapes it knows.
        var (image, rows) = Receipt(36, 4, blankDigit: '9');
        var jitter = new Random(9);
        var reader = ReceiptGlyphReader.Train(image, Enumerable.Range(0, 24).Select(i => Training(rows[i], i, jitter)).ToArray());
        Assert.True(reader is null || !reader.CanRead);
        if (reader is null) { return; }
        for (var i = 24; i < rows.Length; i++) { Assert.Null(reader.Read(RowCenter(i))); }
    }

    [Fact]
    public void VetoesADigitThatAnotherShapeMatchesClearlyBetter()
    {
        var (image, rows) = Receipt(36, 4);
        var jitter = new Random(9);
        var reader = ReceiptGlyphReader.Train(image, Enumerable.Range(0, 24).Select(i => Training(rows[i], i, jitter)).ToArray());
        Assert.NotNull(reader);
        for (var i = 24; i < rows.Length; i++)
        {
            Assert.False(reader.Contradicts(RowCenter(i), rows[i]));
            // 1 and 4, 3 and 8: a misread that every OCR pass could share.
            var misread = rows[i][..9] + (rows[i][9] == '1' ? '4' : '1');
            Assert.True(reader.Contradicts(RowCenter(i), misread));
        }
    }

    [Fact]
    public void RefusesCalibrationThatDoesNotReproduceHeldOutRows()
    {
        var (image, rows) = Receipt(36, 4);
        var jitter = new Random(9);
        // Systematically wrong labels (every digit off by one) cannot be cross-validated.
        var mislabeled = Enumerable.Range(0, 24).Select(i => Training(rows[i], i, jitter) with
        {
            Digits = Training(rows[i], i, jitter).Digits.Select((g, k) => g with { Digit = (char)('0' + (g.Digit - '0' + 1 + i % 2) % 10) }).ToArray(),
        }).ToArray();
        Assert.Null(ReceiptGlyphReader.Train(image, mislabeled));
        // Too few agreed rows.
        Assert.Null(ReceiptGlyphReader.Train(image, Enumerable.Range(0, ReceiptGlyphReader.MinimumTrainingRows - 1)
            .Select(i => Training(rows[i], i, jitter)).ToArray()));
    }
}
