using System.Globalization;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>What the PDFs of a folder say, one line of a page on each line.</summary>
internal static class PdfText
{
    public static string Read(string folder)
    {
        var text = new StringBuilder();
        foreach (var path in Directory.GetFiles(folder, "*.pdf", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            using var document = PdfDocument.Open(path);
            text.Append(CultureInfo.InvariantCulture, $"PDF {Path.GetRelativePath(folder, path).Replace('\\', '/')}: {document.NumberOfPages} pages\n");
            foreach (var page in document.GetPages())
            {
                text.Append(CultureInfo.InvariantCulture, $" PAGE {page.Number}\n");
                foreach (var line in Lines(page)) { text.Append("  ").Append(line).Append('\n'); }
            }
        }
        return text.ToString();
    }

    // Words on the same height belong to the same line, from left to right.
    private static IEnumerable<string> Lines(Page page)
        => page.GetWords().Where(x => x.Text.Trim().Length > 0).GroupBy(x => Math.Round(x.Letters[0].StartBaseLine.Y)).OrderByDescending(x => x.Key)
            .Select(x => string.Join(' ', x.OrderBy(word => word.BoundingBox.Left).Select(word => word.Text)));
}
