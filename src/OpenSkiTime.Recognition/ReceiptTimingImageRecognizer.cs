using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Recognition.Timy;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Recognition;

/// <summary>
/// Offline recognizer for printed ALGE timing receipts ("NNN CxM HH:MM:SS.ff"). OpenCV finds the periodic block of
/// printed rows and its curvature, a PaddleOCR PP-OCRv4 recognition model (ONNX Runtime) reads each row under a
/// grammar that allows only digits in their printed positions, and the running row numbers and increasing times
/// tie the rows together. Every row that needed the sequence to decide, read unclearly, disagrees with its printed
/// row number, touches the image edge or comes from a low-resolution photograph is returned for operator review and
/// is never proposed as a time.
/// </summary>
public sealed class ReceiptTimingImageRecognizer : ITimingImageRecognizer, IDisposable
{
    public const string EngineName = "PaddleOCR PP-OCRv4 receipt reader";
    private const string ModelFile = "ch_PP-OCRv4_rec_infer.onnx";
    private const long MaximumPixels = 40_000_000;
    private readonly Lazy<TimyReceiptReader> _reader;

    public ReceiptTimingImageRecognizer(string? modelPath = null)
    {
        var path = modelPath ?? Path.Combine(AppContext.BaseDirectory, "models", ModelFile);
        _reader = new(() =>
        {
            if (!File.Exists(path))
            { throw new DomainValidationException("The offline OCR model is missing. Rebuild or reinstall OpenSkiTime with its models folder."); }
            return new TimyReceiptReader(new TimyReaderOptions { ModelPath = path });
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public Task<TimingImageText> RecognizeAsync(byte[] image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length is 0 or > 20_000_000) { throw new DomainValidationException("Choose a PNG/JPEG image smaller than 20 MB."); }
        return Task.Run(() => Recognize(image, ct), ct);
    }

    private TimingImageText Recognize(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TimyReceiptReader reader;
        try { reader = _reader.Value; }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
        { throw new DomainValidationException("Offline OCR could not load. Install the Microsoft Visual C++ 2015-2022 runtime (x64) and retain the application's native OCR libraries."); }
        using var decoded = OpenCvSharp.Cv2.ImDecode(bytes, OpenCvSharp.ImreadModes.Grayscale);
        if (decoded.Empty()) { throw new DomainValidationException("The image could not be read. Choose a PNG, JPEG, BMP or TIFF image."); }
        if ((long)decoded.Width * decoded.Height > MaximumPixels || decoded.Width < 20 || decoded.Height < 20)
        { throw new DomainValidationException("The image must be between 20 pixels per side and 40 megapixels. Crop the receipt and try again."); }
        var result = reader.Read(decoded, ct);
        ct.ThrowIfCancellationRequested();
        if (result.Error is not null) { return new($"{EngineName}: {result.Error}", []); }
        var lines = result.Entries.Select(entry =>
        {
            var record = string.IsNullOrEmpty(entry.ChannelText)
                ? string.Create(CultureInfo.InvariantCulture, $"{entry.LineNumber} {entry.TimeText}")
                : string.Create(CultureInfo.InvariantCulture, $"{entry.LineNumber} {entry.ChannelText} {entry.TimeText}");
            var text = entry.NeedsReview ? $"{TimingEvidenceMatching.OcrReviewRequiredPrefix}{entry.ReviewReason}: {record}" : record;
            return new RecognizedTimingLine(text, entry.X, entry.Y, entry.Width, entry.Height);
        }).ToArray();
        var engine = string.Create(CultureInfo.InvariantCulture, $"{EngineName} (row pitch {result.LinePitchPx:0.0} px)");
        if (result.Warning is not null) { engine += "; " + result.Warning; }
        return new(engine, lines);
    }

    public void Dispose()
    {
        if (_reader.IsValueCreated) { _reader.Value.Dispose(); }
    }
}
