using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Everything an event file holds as text that people can read and compare line by line. Identities get a name from the row
/// they belong to, such as Competitors-3, so an identity that the application takes earlier or later changes no line.
/// Hashes that are calculated from identities get a name in the same way.
/// </summary>
internal sealed partial class EventFileText
{
    private const int LineLength = 200;
    private readonly Dictionary<Guid, string> _identities = [];
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);
    private readonly StringBuilder _text = new();
    private readonly Regex _version;
    private (string Name, (string Column, object? Value)[][] Rows)[] _history = [];

    private EventFileText(string version) => _version = new(@"(?<![\d.])" + Regex.Escape(version) + @"(?![\d.])", RegexOptions.CultureInvariant);

    /// <summary>Every table but the ones of <see cref="History"/>.</summary>
    public string Text => _text.ToString();

    // Even an empty history table requires a reference. Only older schemas lack both tables.
    public bool HasHistoryTables => _history.Length != 0;

    /// <summary>
    /// Who asked for each change and what it changed. Read it after everything else has got its names: it also has identities
    /// of what is no longer in the file.
    /// </summary>
    public string History()
    {
        var start = _text.Length;
        foreach (var (name, rows) in _history) { Write(name, rows); }
        var history = _text.ToString(start, _text.Length - start);
        _text.Length = start;
        return history;
    }

    /// <param name="eventFile">The event file to read.</param>
    /// <param name="older">
    /// A file of an earlier version of the application. Only the tables and columns that it has are read, so that the two can
    /// be compared.
    /// </param>
    /// <param name="version">The version of the application that wrote the file, when it is not the present one.</param>
    public static EventFileText Read(byte[] eventFile, byte[]? older = null, string? version = null) => RaceRecording.ReadDatabase(eventFile, connection => Read(connection, older, version));

    public static EventFileText Read(SqliteConnection connection, byte[]? older = null, string? version = null)
        => FromTables(Tables(connection, older), version);

    private static (string Name, (string Column, object? Value)[][] Rows)[] Tables(SqliteConnection connection, byte[]? older)
    {
        var known = older is null ? null : RaceRecording.ReadDatabase(older, Columns);
        return Columns(connection).Where(x => known?.ContainsKey(x.Key) != false).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => (Name: x.Key, Rows: RaceRecording.Rows(connection, $"SELECT * FROM \"{x.Key}\"{Order(connection, x.Key)}")
                .Select(row => row.Where(value => known?[x.Key].Contains(value.Column) != false).ToArray()).ToArray())).ToArray();
    }

    private static EventFileText FromTables((string Name, (string Column, object? Value)[][] Rows)[] tables, string? version)
    {
        var result = new EventFileText(version ?? ProductInfo.Version);
        foreach (var (name, rows) in tables)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i].FirstOrDefault(x => x.Column == (name == "CommandReceipts" ? "RequestId" : "Id")).Value is string id && Guid.TryParse(id, out var identity))
                { result._identities.TryAdd(identity, string.Create(CultureInfo.InvariantCulture, $"{name}-{i + 1}")); }
            }
        }
        result._history = tables.Where(x => x.Name is "CommandReceipts" or "ChangeLog").ToArray();
        foreach (var (name, rows) in tables.Except(result._history)) { result.Write(name, rows); }
        return result;
    }

    private static Dictionary<string, HashSet<string>> Columns(SqliteConnection connection)
        => RaceRecording.Rows(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").Select(x => (string)x[0].Value!).ToArray()
            .ToDictionary(x => x, x => RaceRecording.Rows(connection, $"PRAGMA table_info(\"{x}\")").Select(row => (string)row.Single(value => value.Column == "name").Value!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    // The order in which the rows were saved. The B Clock and the hand clocks are opened at the same time, so the order of
    // their captures is a coincidence.
    private static string Order(SqliteConnection connection, string table) => table == "AuxiliaryCaptures" ? " ORDER BY StartedAt, Role, rowid"
        : RaceRecording.Rows(connection, $"SELECT sql FROM sqlite_master WHERE name = '{table}'").Single()[0].Value is string sql && sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase)
            ? "" : " ORDER BY rowid";

    private void Write(string table, (string Column, object? Value)[][] rows)
    {
        _text.Append(CultureInfo.InvariantCulture, $"TABLE {table}: {rows.Length} rows\n");
        for (var i = 0; i < rows.Length; i++)
        {
            _text.Append(CultureInfo.InvariantCulture, $" ROW {i + 1}\n");
            foreach (var (column, value) in rows[i])
            {
                // The bytes of a PDF differ every time it is written; what it says is compared as text.
                var text = table == "PdfFactory" && column == "Json" ? PdfHash().Replace((string)value!, "$1<bytes>$2") : null;
                _text.Append("  ").Append(column).Append(": ").Append(Value(text ?? value)).Append('\n');
            }
        }
    }

    private string Value(object? value) => value switch
    {
        null => "null",
        byte[] bytes => Bytes(bytes),
        string text when text.Length > LineLength && Json(text) is { } json => json,
        string text => Name(text.ReplaceLineEndings("\\n")),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };

    // Text input of a device is shown as it was received; XML and JSON over several lines; anything else by its hash.
    private string Bytes(byte[] bytes)
    {
        if (bytes.All(x => x is >= 0x20 and < 0x7F or (byte)'\r' or (byte)'\n') && bytes.Length <= LineLength)
        { return "\"" + Name(Encoding.ASCII.GetString(bytes)).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\""; }
        var text = Encoding.UTF8.GetString(bytes);
        if (text.TrimStart('\uFEFF').StartsWith("<?xml", StringComparison.Ordinal)) { return "\n   " + Name(text).ReplaceLineEndings("\n   ").TrimEnd(); }
        return Json(text) ?? string.Create(CultureInfo.InvariantCulture, $"{bytes.Length} bytes sha256 {Convert.ToHexString(SHA256.HashData(bytes))[..16]}");
    }

    private string? Json(string text)
    {
        if (text.Length == 0 || text[0] is not ('{' or '[')) { return null; }
        try
        {
            using var document = JsonDocument.Parse(text);
            var result = new StringBuilder();
            Json(result, document.RootElement, "", 3);
            return result.ToString();
        }
        catch (JsonException) { return null; }
    }

    // A value that fits on a line stays on it, so that a row of a start list is one line.
    private void Json(StringBuilder text, JsonElement element, string name, int level)
    {
        text.Append('\n').Append(' ', level).Append(name);
        var line = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
        if (line.Length <= LineLength || element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        { text.Append(Name(line.ReplaceLineEndings("\\n"))); return; }
        if (element.ValueKind == JsonValueKind.Object) { foreach (var x in element.EnumerateObject()) { Json(text, x.Value, x.Name + ": ", level + 1); } }
        else { foreach (var x in element.EnumerateArray()) { Json(text, x, "- ", level + 1); } }
    }

    /// <summary>The text with the names of identities and hashes, and without the version of the program.</summary>
    public string Name(string text)
    {
        text = Identity().Replace(text, x => _identities.TryGetValue(Guid.Parse(x.Value), out var name) ? name : NewIdentity(Guid.Parse(x.Value)));
        text = Hash().Replace(text, x =>
        {
            if (!_hashes.TryGetValue(x.Value, out var name)) { _hashes[x.Value] = name = string.Create(CultureInfo.InvariantCulture, $"hash-{_hashes.Count + 1}"); }
            return name;
        });
        return _version.Replace(text, "<version>");
    }

    private string NewIdentity(Guid value)
    {
        if (value == Guid.Empty) { return "no-identity"; }
        return _identities[value] = string.Create(CultureInfo.InvariantCulture, $"identity-{_identities.Count(x => x.Value.StartsWith("identity-", StringComparison.Ordinal)) + 1}");
    }

    // Draw seeds are 32 upper-case digits without hyphens, so they are never taken for an identity.
    [GeneratedRegex("(?<![0-9A-Fa-f])(?:[0-9a-f]{32}|[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12})(?![0-9A-Fa-f])")] private static partial Regex Identity();
    [GeneratedRegex("(?<![0-9A-Fa-f])(?:[0-9A-F]{64}|[0-9a-f]{64})(?![0-9A-Fa-f])")] private static partial Regex Hash();
    [GeneratedRegex("(\"PdfHash\":\")[0-9A-Fa-f]*(\")", RegexOptions.IgnoreCase)] private static partial Regex PdfHash();
}
