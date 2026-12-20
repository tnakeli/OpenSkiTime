using System.Globalization;
using OpenSkiTime.Application;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace OpenSkiTime.Reporting;

/// <summary>The forerunner times of a competition on paper, grouped by run. An internal sheet, not an official document.</summary>
public static class ForerunnerTimesPdf
{
    private const string Ink = "#142F3A";
    private const string HeaderFill = "#EAF0F2";
    private const string RowLine = "#CCD7DC";

    static ForerunnerTimesPdf() { QuestPDF.Settings.License = LicenseType.Community; }

    public static byte[] Render(ForerunnerTimesSheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var competition = sheet.Competition;
        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.PageColor(Colors.White);
            page.Margin(16, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontSize(10).FontColor(Ink));
            page.Header().Column(column =>
            {
                column.Item().Text("Forerunner times").FontSize(14).SemiBold();
                column.Item().Text(competition.Name).FontSize(11).SemiBold();
                column.Item().Text(string.Join(" | ", new[]
                {
                    sheet.Event, competition.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    competition.FisCode is { Length: > 0 } codex ? "Codex " + codex : ""
                }.Where(x => x.Length > 0)));
                column.Item().PaddingTop(4).LineHorizontal(0.7f).LineColor(Ink);
            });
            page.Content().PaddingTop(10).Column(column =>
            {
                column.Spacing(14);
                foreach (var run in sheet.Runs) { column.Item().Element(x => Run(x, run)); }
            });
            page.Footer().PaddingTop(6).Row(row =>
            {
                row.RelativeItem().Text(ProductInfo.DisplayName + " | " + sheet.GeneratedAt.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)).FontSize(7);
                row.AutoItem().Text(text => { text.Span("Page ").FontSize(7); text.CurrentPageNumber().FontSize(7); text.Span(" / ").FontSize(7); text.TotalPages().FontSize(7); });
            });
        })).GeneratePdf();
    }

    private static void Run(IContainer container, ForerunnerRun run) => container.Table(table =>
    {
        table.ColumnsDefinition(c => { c.ConstantColumn(80); c.RelativeColumn(); c.ConstantColumn(90); });
        // The run heading is part of the table header, so it is repeated when a run continues on the next page.
        table.Header(header =>
        {
            header.Cell().ColumnSpan(3).PaddingBottom(4).Text(run.Title).FontSize(11).SemiBold();
            if (run.Rows.Count == 0) { return; }
            header.Cell().Background(HeaderFill).Padding(3).Text("Forerunner").SemiBold();
            header.Cell().Background(HeaderFill).Padding(3).Text("Name").SemiBold();
            header.Cell().Background(HeaderFill).Padding(3).AlignRight().Text("Time").SemiBold();
        });
        if (run.Rows.Count == 0) { table.Cell().ColumnSpan(3).Text("No forerunners."); }
        foreach (var row in run.Rows)
        {
            IContainer Cell() => table.Cell().BorderBottom(0.25f).BorderColor(RowLine).Padding(3);
            Cell().Text(row.Letter);
            Cell().Text(text => ReportComponents.Person(text, new PersonName(row.Surname, row.FirstName)));
            Cell().AlignRight().Text(row.Time);
        }
    });
}
