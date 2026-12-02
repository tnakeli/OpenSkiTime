using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace OpenSkiTime.LiveTiming;

/// <summary>
/// One PDF document of a live session. Id is the lowercase hexadecimal SHA-256 of the file (content addressed), Bytes its exact
/// size. Title and FileName are display metadata that the server accepts only in the sanitized form (LiveDocuments.Validate).
/// </summary>
public sealed record LiveDocumentInfo(string Id, string Title, string FileName, int Bytes, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedAt = null);
/// <summary>
/// Desired documents of a session. With KeepFileNames, a selected filename retains its previous listed copy until
/// new bytes are ready, or indefinitely when no replacement is declared. An empty selection removes every document.
/// </summary>
public sealed record LiveDocumentManifest(LiveDocumentInfo[] Documents, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? KeepFileNames = null);
/// <summary>The server's answer to a manifest: the IDs whose bytes it does not hold yet (all of them after a restart).</summary>
public sealed record LiveDocumentManifestReply(string[] Missing);
/// <summary>Public listing of the documents of a session that can be downloaded now.</summary>
public sealed record LiveDocumentList(LiveDocumentInfo[] Documents);
/// <summary>Limits a server enforces for PDF documents. A server without PDF documents reports no such capability.</summary>
public sealed record LiveDocumentCapability(int MaxDocuments, int MaxDocumentBytes, int MaxSessionBytes, long MaxServerBytes, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AtomicReplacement = null);
/// <summary>
/// Optional features of a live server, answered by <c>GET /api/capabilities</c>. Servers older than PDF documents have no such
/// endpoint (404); publishers must treat that as "no optional features" and keep publishing results.
/// </summary>
public sealed record LiveCapabilities(int Protocol, LiveDocumentCapability? Documents);

/// <summary>
/// Rules for PDF documents shared with the viewers of a live session. Documents are RAM-only on the server, content addressed
/// and separate from result publishing; every rule here is checked before anything is stored.
/// </summary>
public static class LiveDocuments
{
    public const int MaxDocuments = 20;
    public const int MaxDocumentBytes = 10 * 1024 * 1024;
    public const int MaxSessionBytes = 50 * 1024 * 1024;
    public const long DefaultServerBytes = 256L * 1024 * 1024;
    public const int MaxLocalPath = 4096;
    public const int MaxReportSelections = 40;
    public const int MaxTitleLength = 100;
    public const int MaxFileNameLength = 100;
    public const string ContentType = "application/pdf";
    /// <summary>
    /// Response policy for a served document. The document can load nothing and cannot be framed by another origin. It does not
    /// use <c>sandbox</c> or <c>object-src 'none'</c>: Chromium's built-in PDF viewer is an embedded plugin and refuses to display a
    /// PDF whose response carries either. <c>object-src 'self'</c> only names the document's own origin.
    /// </summary>
    public const string ContentSecurityPolicy = "default-src 'none'; object-src 'self'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
    private static readonly byte[] PdfPrefix = "%PDF-"u8.ToArray();

    /// <summary>The content ID of a file: lowercase hexadecimal SHA-256.</summary>
    public static string Id(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static bool IsId(string? id) => id is { Length: 64 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    public static bool HasPdfPrefix(ReadOnlySpan<byte> data) => data.StartsWith(PdfPrefix);
    /// <summary>
    /// A title is one line of 1 to 100 characters without leading or trailing space, control, format (such as direction
    /// overrides), separator, unassigned or private-use characters, and without markup or quote characters.
    /// </summary>
    public static bool IsTitle(string? title)
    {
        if (title is null || title.Length is < 1 or > MaxTitleLength || title != title.Trim() || !IsNormalizedText(title)) { return false; }
        foreach (var rune in title.EnumerateRunes())
        {
            if (rune.Value == 0xFFFD || rune.Value is '<' or '>' or '"' or '\\' or '`') { return false; }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate
                || rune.Value != ' ' && Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator) { return false; }
        }
        return true;
    }
    private static bool IsNormalizedText(string text)
    {
        // Invalid UTF-16 (a lone surrogate) cannot be normalized and is not acceptable text either.
        try { return text.IsNormalized(); }
        catch (ArgumentException) { return false; }
    }
    /// <summary>
    /// A file name is plain ASCII, ends in <c>.pdf</c>, starts with a letter or digit and uses only letters, digits, dot, dash,
    /// underscore and space (no paths, quotes or header characters), so it can be placed in a header unchanged.
    /// </summary>
    public static bool IsFileName(string? name)
    {
        if (name is null || name.Length is < 5 or > MaxFileNameLength || !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { return false; }
        return char.IsAsciiLetterOrDigit(name[0]) && !name.Contains("..", StringComparison.Ordinal) && name[^5] != ' '
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ');
    }
    /// <summary>The <c>Content-Disposition</c> value of a document: shown in the browser, with the file name offered for saving.</summary>
    public static string ContentDisposition(string fileName)
    {
        if (!IsFileName(fileName)) { throw new LiveValidationException("Invalid document file name."); }
        return $"inline; filename=\"{fileName}\"";
    }
    public static void Validate(LiveDocumentInfo? document)
    {
        if (document is null || !IsId(document.Id) || !IsTitle(document.Title) || !IsFileName(document.FileName) || document.Bytes is < 5 or > MaxDocumentBytes)
        { throw new LiveValidationException("Invalid live document."); }
    }
    /// <summary>Checks the complete manifest: every entry, unique IDs, at most 20 documents and 50 MiB.</summary>
    public static void Validate(LiveDocumentManifest? manifest)
    {
        if (manifest?.Documents is not { Length: <= MaxDocuments } documents) { throw new LiveValidationException("Invalid live document manifest."); }
        foreach (var document in documents) { Validate(document); }
        if (manifest.KeepFileNames is { } keep && (keep.Length > MaxReportSelections || !keep.All(IsFileName)
            || keep.Distinct(StringComparer.Ordinal).Count() != keep.Length
            || documents.Select(x => x.FileName).Distinct(StringComparer.Ordinal).Count() != documents.Length
            || documents.Any(x => !keep.Contains(x.FileName, StringComparer.Ordinal))))
        { throw new LiveValidationException("Invalid document replacement manifest."); }
        if (documents.Select(x => x.Id).Distinct().Count() != documents.Length || documents.Sum(x => (long)x.Bytes) > MaxSessionBytes)
        { throw new LiveValidationException("Invalid live document manifest."); }
    }
    /// <summary>
    /// The bytes are the declared document: its size, the <c>%PDF-</c> prefix and its SHA-256 are verified, so a document URL can
    /// never deliver other content.
    /// </summary>
    public static bool Matches(LiveDocumentInfo document, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(document);
        return data.Length == document.Bytes && HasPdfPrefix(data) && Id(data) == document.Id;
    }
    public static LiveDocumentCapability Capability(long maxServerBytes) => new(MaxDocuments, MaxDocumentBytes, MaxSessionBytes, maxServerBytes, true);
}

/// <summary>
/// A PDF offered for live publication. Path names a file the worker reads and verifies against ReceiptHash; the bytes never travel over the
/// IPC pipe. Embedded marks a custom PDF staged from the series file, so failures name the PDF to replace instead of a report to regenerate.
/// </summary>
public sealed record LivePdfSource(string FileName, string Title, string? Path, string? ReceiptHash, DateTimeOffset? UpdatedAt, bool Current = true, bool Embedded = false);
public sealed record LivePdfSelection(Guid CompetitionId, LivePdfSource[] Reports);
public sealed record LivePdfStatus(string FileName, string Message);
