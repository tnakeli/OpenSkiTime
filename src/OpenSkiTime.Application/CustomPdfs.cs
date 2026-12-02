using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>Where an operator-supplied PDF is offered: to every competition of the series, or to one competition only.</summary>
public enum CustomPdfScope { Series, Competition }

/// <summary>
/// Metadata of a custom PDF whose bytes are embedded in the series file. The original file name is only the name part of the file
/// that was added (never a machine path); <see cref="LiveFileName"/> is its sanitized form for live pages.
/// </summary>
public sealed record CustomPdfInfo(Guid Id, string Title, CustomPdfScope Scope, Guid? CompetitionId, string OriginalFileName,
    long Length, string Sha256, DateTimeOffset AddedAt, DateTimeOffset UpdatedAt)
{
    public const string IdPrefix = "custom/";
    /// <summary>The key of this PDF in the PDF Factory Live selection, shared with the generated reports.</summary>
    public string ReportId => IdPrefix + Id.ToString("N");
    public string LiveFileName => CustomPdfRules.SanitizeFileName(OriginalFileName);
    /// <summary>The Live selection of the series file; false until the operator ticks Live.</summary>
    public bool Live { get; init; }
    public static bool TryParseReportId(string? reportId, out Guid id)
    {
        id = default;
        return reportId is not null && reportId.StartsWith(IdPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(reportId.AsSpan(IdPrefix.Length), "N", out id);
    }
}

/// <summary>A custom PDF with its embedded bytes, read from the series file with the stored hash verified.</summary>
public sealed record CustomPdfContent(CustomPdfInfo Info, byte[] Bytes);

/// <summary>Validation and naming rules for custom PDFs. They mirror the live document transport rules, which stay the final gate.</summary>
public static class CustomPdfRules
{
    public const int MaxDocumentBytes = 10 * 1024 * 1024;
    public const int MaxSessionDocuments = 20;
    public const long MaxSessionBytes = 50L * 1024 * 1024;
    public const int MaxTitleLength = 100;
    public const int MaxFileNameLength = 100;
    /// <summary>Upper bound of custom PDFs embedded in one series file, so the file and its backups stay bounded.</summary>
    public const int MaxPerSeries = 40;
    private static readonly byte[] PdfPrefix = "%PDF-"u8.ToArray();

    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Trims a title and checks it is one clean line of at most 100 characters.</summary>
    public static string NormalizeTitle(string? title)
    {
        var value = (title ?? "").Trim();
        if (value.Length == 0) { throw new DomainValidationException("Enter a title for the custom PDF."); }
        try { value = value.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { throw new DomainValidationException("The title contains invalid characters."); }
        if (value.Length > MaxTitleLength)
        { throw new DomainValidationException("Use a title of at most 100 characters."); }
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (rune.Value is 0xFFFD or '<' or '>' or '"' or '\\' or '`'
                || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse
                    or UnicodeCategory.Surrogate
                || rune.Value != ' ' && category == UnicodeCategory.SpaceSeparator)
            { throw new DomainValidationException("The title must be one line without control characters, quotes, backslashes or < > characters."); }
        }
        return value;
    }

    /// <summary>The name part of a file name as the operator's system gave it; never a path. Stored with the PDF.</summary>
    public static string OriginalFileName(string? fileName)
    {
        var name = (fileName ?? "").Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        if (name.Length == 0 || name.Length > 255 || name.Any(char.IsControl))
        { throw new DomainValidationException("The PDF file name is missing or invalid. Choose a file with a normal name."); }
        return name;
    }

    /// <summary>
    /// The live file name of a PDF: plain ASCII letters, digits, dot, dash, underscore and space, ending in <c>.pdf</c>, starting with a
    /// letter or digit, at most 100 characters (the live document rules). Anything else becomes an underscore.
    /// </summary>
    public static string SanitizeFileName(string? fileName)
    {
        var name = fileName ?? "";
        name = name[(Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1)..];
        if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { name = name[..^4]; }
        var stem = new StringBuilder();
        foreach (var c in name)
        { stem.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' ? c : '_'); }
        var result = stem.ToString().Replace("..", "_", StringComparison.Ordinal).Trim(' ', '.', '_');
        while (result.Contains("..", StringComparison.Ordinal)) { result = result.Replace("..", "_", StringComparison.Ordinal); }
        if (result.Length == 0 || !char.IsAsciiLetterOrDigit(result[0])) { result = result.Length == 0 ? "Document" : "Document_" + result; }
        if (result.Length > MaxFileNameLength - 4) { result = result[..(MaxFileNameLength - 4)].TrimEnd(' ', '.'); }
        return result + ".pdf";
    }

    /// <summary>Checks the bytes of a PDF: not empty, at most 10 MiB and starting with <c>%PDF-</c>.</summary>
    public static void ValidatePdf(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < PdfPrefix.Length)
        { throw new DomainValidationException("The file is empty or too small to be a PDF. Choose a valid PDF file."); }
        if (bytes.Length > MaxDocumentBytes)
        { throw new DomainValidationException("The PDF is larger than 10 MiB. Use a smaller PDF; live pages accept at most 10 MiB per document."); }
        if (!bytes.AsSpan().StartsWith(PdfPrefix))
        { throw new DomainValidationException("The file is not a PDF (it does not start with %PDF-). Choose a valid PDF file."); }
    }

    public static void ValidateScope(CustomPdfScope scope, Guid? competitionId)
    {
        if (!Enum.IsDefined(scope) || scope == CustomPdfScope.Series && competitionId is not null
            || scope == CustomPdfScope.Competition && (competitionId is null || competitionId == Guid.Empty))
        { throw new DomainValidationException("Choose the whole series or one competition for the custom PDF."); }
    }

    /// <summary>Checks that an embedded PDF still matches its stored length and SHA-256; a mismatch means the file was damaged.</summary>
    public static void VerifyStored(CustomPdfInfo info, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.LongLength != info.Length || Sha256(bytes) != info.Sha256 || !bytes.AsSpan().StartsWith(PdfPrefix))
        { throw new SeriesFileException("The embedded PDF \"" + info.Title + "\" does not match its stored hash. Replace it with the original PDF."); }
    }

    /// <summary>Whether a custom PDF is offered to the live pages of a competition: series scope to all, competition scope to its owner only.</summary>
    public static bool IsOfferedTo(CustomPdfInfo info, Guid competitionId)
        => (info ?? throw new ArgumentNullException(nameof(info))).Scope == CustomPdfScope.Series || info.CompetitionId == competitionId;

    /// <summary>
    /// Live file names for a competition session: the sanitized original name plus the first eight characters of the id. The name
    /// depends only on the PDF itself, never on which other PDFs are selected, so removing or unchecking one PDF can never move
    /// another PDF onto a name the live worker still retains for a removed one. The full id is used in the (practically impossible)
    /// case that two documents of the session or a taken name would still collide.
    /// </summary>
    public static IReadOnlyDictionary<Guid, string> LiveNames(IEnumerable<CustomPdfInfo> documents, IEnumerable<string> takenNames)
    {
        var used = new HashSet<string>(takenNames, StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<Guid, string>();
        foreach (var info in documents.OrderBy(x => x.AddedAt).ThenBy(x => x.Id))
        {
            var name = StableLiveName(info, 8);
            if (!used.Add(name)) { name = StableLiveName(info, 32); used.Add(name); }
            names[info.Id] = name;
        }
        return names;
    }

    private static string StableLiveName(CustomPdfInfo info, int idLength)
    {
        var suffix = "-" + info.Id.ToString("N")[..idLength] + ".pdf";
        var stem = info.LiveFileName[..^4];
        return stem[..Math.Min(stem.Length, MaxFileNameLength - suffix.Length)].TrimEnd(' ', '.') + suffix;
    }

    public static string DescribeSize(long bytes) => bytes < 1024 * 1024
        ? (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KiB"
        : (bytes / 1024.0 / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " MiB";
}
