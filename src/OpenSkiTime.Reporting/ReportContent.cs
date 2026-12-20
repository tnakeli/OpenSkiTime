using System.Security.Cryptography;
using System.Text.Json;
using OpenSkiTime.Application;

namespace OpenSkiTime.Reporting;

/// <summary>
/// The version of a report: a hash of what the report prints, so only a change that shows in the PDF outdates it. Each
/// document names its own content beside its layout, from the same rows and texts. The time of generation and the software
/// version in the footer are not content.
/// </summary>
internal static class ReportContent
{
    public static string Version(PdfReportSource source, PdfReportDescriptor descriptor)
    {
        // A report that cannot be generated now prints nothing, so a PDF from before is not current.
        if (!descriptor.CanGenerate) { return Hash(new { descriptor.Type, Unavailable = true }); }
        return Version(Data(source, descriptor, default));
    }

    /// <summary>The data a report is rendered from. Only the entry and start lists print the athlete groups.</summary>
    public static PdfReportData Data(PdfReportSource source, PdfReportDescriptor descriptor, DateTimeOffset at) => new(descriptor, source,
        descriptor.Type is PdfReportType.RefereeReport or PdfReportType.TimingReport or PdfReportType.PenaltyCalculation
            or PdfReportType.OfficialResults or PdfReportType.ClassResults ? [] : EntryReportBuilder.Build(source, descriptor), at);

    public static string Version(PdfReportData data)
    {
        var (source, descriptor) = (data.Source, data.Descriptor);
        // The two FIS forms have their own fixed layout and ignore the print profile.
        var form = descriptor.Type is PdfReportType.RefereeReport or PdfReportType.TimingReport;
        object content = descriptor.Type switch
        {
            PdfReportType.RefereeReport => RefereeReportDocument.Content(data),
            PdfReportType.TimingReport => TimingReportFormDocument.Content(data),
            PdfReportType.PenaltyCalculation => PenaltyCalculationDocument.Content(data),
            PdfReportType.OfficialResults => OfficialResultsDocument.Content(data),
            PdfReportType.ClassResults => ClassResultsDocument.Content(data),
            _ => EntriesDocument.Content(data)
        };
        var profile = source.Settings.Profile;
        return Hash(new
        {
            Version = 3, PdfReportSourceBuilder.RendererVersion, descriptor.Type, descriptor.RunNumber, descriptor.DisplayName,
            Page = form ? null : new { profile.PageSize, profile.TopMm, profile.BottomMm, profile.LeftMm, profile.RightMm, profile.TemplatePdf },
            Header = form ? null : ReportComponents.HeaderLines(data),
            Content = content
        });
    }

    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
