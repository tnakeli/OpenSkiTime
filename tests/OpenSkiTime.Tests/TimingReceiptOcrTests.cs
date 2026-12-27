using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Recognition;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Exercises the real offline recognizer (OpenCV layout, PaddleOCR model) on synthetic receipts made by
// Fixtures/generate-receipts.ps1 and Fixtures/generate-blurred-receipt.ps1.
public sealed class TimingReceiptOcrTests : IClassFixture<TimingReceiptOcrTests.Recognizer>
{
    public sealed class Recognizer : IDisposable
    {
        public ReceiptTimingImageRecognizer Instance { get; } = new();
        public void Dispose() => Instance.Dispose();
    }

    private static readonly DateOnly Date = new(2026, 10, 3);
    private readonly ReceiptTimingImageRecognizer _recognizer;

    public TimingReceiptOcrTests(Recognizer recognizer) { ArgumentNullException.ThrowIfNull(recognizer); _recognizer = recognizer.Instance; }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static EvidenceTimestamp[] Proposals(Application.TimingImageText text)
        => text.Lines.SelectMany((line, i) => TimingEvidenceMatching.ParseLine("synthetic:" + i, line.Text, Date)).ToArray();

    private static string Clock(EvidenceTimestamp stamp, int decimals)
        => new DateTime(stamp.Ticks).ToString("HH:mm:ss." + new string('f', decimals), CultureInfo.InvariantCulture);

    // The sixteen records printed on the noisy, clipped and blot fixtures.
    private static string Printed(int i) => string.Create(CultureInfo.InvariantCulture, $"12:{10 + i:00}:{23 + 2 * i:00}.{45 + i:00}");

    [Fact]
    public async Task ReadsPrintedRecordsWithChannelsAndFullPrecision()
    {
        var bytes = Fixture("timing-receipt.png");
        var original = bytes.ToArray();
        var recognized = await _recognizer.RecognizeAsync(bytes);
        Assert.StartsWith(ReceiptTimingImageRecognizer.EngineName, recognized.Engine, StringComparison.Ordinal);
        // The header lines are not records.
        Assert.Equal(["1 C0M 12:00:00.1234", "2 C1M 12:01:00.1234", "3 C0M 12:02:00.5678", "4 C1M 12:03:00.5678"], recognized.Lines.Select(x => x.Text));
        var evidence = Proposals(recognized);
        Assert.Equal(new int?[] { 0, 1, 0, 1 }, evidence.Select(x => x.Channel));
        Assert.All(evidence, x => Assert.Equal(4, x.Precision));
        // Row bounds refer to the original image: one row after another, inside the image.
        Assert.All(recognized.Lines, x => { Assert.InRange(x.X, 40, 120); Assert.InRange(x.Width, 120, 400); Assert.InRange(x.Height, 8, 30); });
        Assert.True(recognized.Lines.Zip(recognized.Lines.Skip(1)).All(p => p.Second.Y > p.First.Y));
        Assert.Equal(original, bytes);
    }

    [Fact]
    public async Task ReadsARotatedReceiptBesideBackgroundText()
    {
        var recognized = await _recognizer.RecognizeAsync(Fixture("timing-receipt-noisy.png"));
        var evidence = Proposals(recognized);
        Assert.Equal(16, recognized.Lines.Count);
        Assert.Equal(Enumerable.Range(0, 16).Select(Printed), evidence.Select(x => Clock(x, 2)));
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (int?)(i % 2)), evidence.Select(x => x.Channel));
        Assert.All(evidence, x => Assert.Equal(2, x.Precision));
    }

    [Fact]
    public async Task NeverProposesRowsCutOffAtTheImageBoundary()
    {
        // The photograph ends right after the seconds: every row would still decode as some time.
        var recognized = await _recognizer.RecognizeAsync(Fixture("timing-receipt-clipped.png"));
        Assert.NotEmpty(recognized.Lines);
        Assert.All(recognized.Lines, line =>
        {
            Assert.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix + "Row touches the image boundary", line.Text, StringComparison.Ordinal);
            Assert.Empty(TimingEvidenceMatching.ParseLine("clipped", line.Text, Date));
        });
    }

    [Fact]
    public async Task ARowWhoseHourIsCoveredNeedsReviewWhileTheOthersAreProposed()
    {
        var recognized = await _recognizer.RecognizeAsync(Fixture("timing-receipt-blot.png"));
        Assert.Equal(16, recognized.Lines.Count);
        var review = Assert.Single(recognized.Lines, x => x.Text.StartsWith(TimingEvidenceMatching.OcrReviewRequiredPrefix, StringComparison.Ordinal));
        Assert.Same(recognized.Lines[3], review);
        Assert.Equal(Enumerable.Range(0, 16).Where(i => i != 3).Select(Printed), Proposals(recognized).Select(x => Clock(x, 2)));
    }

    [Fact]
    public async Task LowResolutionReceiptProposesOnlyPrintedTimes()
    {
        // About 14 pixels per printed row, faint separators and background text beside the top rows.
        var printed = (await File.ReadAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "timing-receipt-blurred.txt")))
            .Where(x => x.Length > 0).ToArray();
        var recognized = await _recognizer.RecognizeAsync(Fixture("timing-receipt-blurred.png"));
        var evidence = Proposals(recognized);
        Assert.All(evidence, x => Assert.Equal(4, x.Precision));
        var times = evidence.Select(x => Clock(x, 4)).ToArray();
        Assert.All(times, x => Assert.Contains(x, printed));
        // A channel is the printed one or, where the row's start was not read, unknown (matches either, never the wrong one).
        Assert.All(evidence, x => Assert.True(x.Channel is null || x.Channel == Array.IndexOf(printed, Clock(x, 4)) % 2));
        Assert.InRange(times.Length, 60, printed.Length);
        Assert.Equal(times.Order(StringComparer.Ordinal), times);
    }

    [Fact]
    public async Task AnImageWithoutATimestampTableGivesNoLines()
    {
        using var blank = new OpenCvSharp.Mat(400, 300, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(240));
        var recognized = await _recognizer.RecognizeAsync(blank.ToBytes(".png"));
        Assert.Empty(recognized.Lines);
        Assert.StartsWith(ReceiptTimingImageRecognizer.EngineName, recognized.Engine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsDataThatIsNotAnImage()
        => await Assert.ThrowsAsync<DomainValidationException>(() => _recognizer.RecognizeAsync("not an image"u8.ToArray()));

    [Fact]
    public async Task RejectsAnImageFarLongerThanItIsWide()
    {
        using var strip = new OpenCvSharp.Mat(20, 1200, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(255));
        await Assert.ThrowsAsync<DomainValidationException>(() => _recognizer.RecognizeAsync(strip.ToBytes(".png")));
    }

    [Fact]
    public async Task ADisposedRecognizerRefusesNewReads()
    {
        var recognizer = new ReceiptTimingImageRecognizer();
        recognizer.Dispose();
        recognizer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => recognizer.RecognizeAsync(Fixture("timing-receipt.png")));
    }

    [Fact]
    public async Task ACancelledReadStopsBeforeRecognition()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _recognizer.RecognizeAsync(Fixture("timing-receipt.png"), cancel.Token));
    }
}
