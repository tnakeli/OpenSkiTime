using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>One portable category set. It contains no series, competitor or machine data.</summary>
public static class CategoryRuleFile
{
    public const string Extension = ".ostrules";
    public const int MaxBytes = 1024 * 1024;
    private const int Version = 1;
    private sealed record Document(int Version, IReadOnlyList<CategoryRuleValues> Rules);
    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new GenderNameConverter() }
    };

    // Enum parsing accepts comma-separated combinations even for non-flags enums.
    private sealed class GenderNameConverter : JsonConverter<Gender>
    {
        public override Gender Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.TokenType == JsonTokenType.String ? reader.GetString() switch
            {
                nameof(Gender.Female) => Gender.Female,
                nameof(Gender.Male) => Gender.Male,
                nameof(Gender.Other) => Gender.Other,
                _ => throw new JsonException()
            } : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, Gender value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    public static byte[] Write(IReadOnlyList<CategoryRuleValues> rules, int eventYear)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(Version, Validate(rules, eventYear)), s_options);
        CheckSize(bytes.Length);
        return bytes;
    }

    public static IReadOnlyList<CategoryRuleValues> Read(ReadOnlySpan<byte> bytes, int eventYear)
    {
        CheckSize(bytes.Length);
        Document? file;
        try { file = JsonSerializer.Deserialize<Document>(bytes, s_options); }
        catch (JsonException) { throw new DomainValidationException("Invalid category rules file. Choose a file saved with Save to file."); }
        if (file is not { Version: Version, Rules: not null })
        { throw new DomainValidationException("This category rules file is empty or uses an unsupported version."); }
        return Validate(file.Rules, eventYear);
    }

    public static void CheckSize(long size)
    {
        if (size > MaxBytes) { throw new DomainValidationException("A category rules file cannot exceed 1 MiB."); }
    }

    // As in FisDispatch.Reserve, the handle exists only while a process holds it. There is no
    // temporary lock file to remove after a crash. Both desktop and control clients use this name.
    public static IDisposable? TryReserveDestination(string path)
    {
        var full = Path.GetFullPath(path);
        var prefix = OperatingSystem.IsWindows() ? @"Global\" : "";
        var key = Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full);
        var handle = new Mutex(false, $"{prefix}OpenSkiTime.Rules.{Convert.ToHexString(SHA256.HashData(key))}", out var created);
        if (created) { return handle; }
        handle.Dispose();
        return null;
    }

    // A sync client can replace a path even while a checked handle is open for deletion. Move the
    // actual destination aside, verify what was moved, then publish only into an unoccupied name.
    public static bool TryPublish(string staged, string path, string? expectedHash)
    {
        using var writer = TryReserveDestination(path);
        if (writer is null) { return false; }
        if (expectedHash is null)
        {
            try { File.Move(staged, path); return true; }
            catch (IOException) when (File.Exists(path)) { return false; }
        }
        if (!Matches(path, expectedHash)) { return false; }
        var recovery = Path.Combine(Path.GetDirectoryName(path)!, $"Previous rules {Guid.NewGuid():N}{Extension}");
        File.Move(path, recovery);
        bool matches;
        try
        {
            matches = Matches(recovery, expectedHash);
            if (matches) { File.Move(staged, path); }
        }
        catch
        {
            Restore();
            throw;
        }
        if (!matches) { Restore(); return false; }
        // The export has succeeded even if the backup cannot be removed.
        try { File.Delete(recovery); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;

        void Restore()
        {
            try { File.Move(recovery, path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new DomainValidationException($"Could not restore the previous file. Check '{Path.GetFileName(recovery)}' in the same folder."); }
        }
    }

    private static bool Matches(string path, string expectedHash)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) { return false; }
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        return stream.Length <= MaxBytes && Convert.ToHexString(SHA256.HashData(stream)) == expectedHash;
    }

    private static CategoryRuleValues[] Validate(IReadOnlyList<CategoryRuleValues> rules, int eventYear)
    {
        if (rules.Count == 0 || rules.Any(x => x is null))
        { throw new DomainValidationException("A category rules file needs at least one valid rule."); }
        var validated = rules.Select(x => x.Validated(eventYear)).ToArray();
        if (validated.Select(x => x.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != validated.Length)
        { throw new DomainValidationException("Category labels must be unique."); }
        return validated.OrderBy(x => x.DisplayOrder).ThenBy(x => x.Label, StringComparer.Ordinal).ToArray();
    }
}
