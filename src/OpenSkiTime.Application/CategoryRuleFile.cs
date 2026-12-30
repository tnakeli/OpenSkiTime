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

    // Both desktop and control clients must hold this lock from the final content check through replacement.
    // CreateNew avoids opening or deleting an unrelated file at the lock path.
    public static IDisposable? TryReserveReplacement(string path)
    {
        var reservation = path + ".lock";
        try { return new FileStream(reservation, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) when (File.Exists(reservation)) { return null; }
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
