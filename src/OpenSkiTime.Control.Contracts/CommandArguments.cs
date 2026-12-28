using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenSkiTime.AiControl;

/// <summary>Validate on the application side even when the calling client has checked the command already.</summary>
public sealed class CommandArguments
{
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public CommandArguments(ControlCommand command, JsonElement? arguments)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (arguments is { } args)
        {
            if (args.ValueKind != JsonValueKind.Object) { throw Invalid("Arguments must be an object."); }
            foreach (var property in args.EnumerateObject())
            {
                var parameter = command.Parameters.FirstOrDefault(x => x.Name == property.Name) ??
                    throw Invalid($"Unknown argument for {command.Name}. Check its help.");
                if (!_values.TryAdd(parameter.Name, property.Value)) { throw Invalid($"Duplicate {parameter.Name}."); }
                if (!Valid(parameter, property.Value)) { throw Invalid($"Invalid {parameter.Name}. {parameter.Description}"); }
            }
        }
        foreach (var p in command.Parameters)
        {
            if (p.Required && !_values.ContainsKey(p.Name)) { throw Invalid($"Missing {p.Name}. {p.Description}"); }
        }
    }

    private static bool Valid(CommandParameter p, JsonElement value)
    {
        if (p.Kind == ParameterKind.WholeNumber)
        {
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
                && !(n < p.Minimum || n > p.Maximum);
        }
        if (p.Kind == ParameterKind.YesNo) { return value.ValueKind is JsonValueKind.True or JsonValueKind.False; }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 4096 } text ||
            string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)) { return false; }
        return p.Kind switch
        {
            ParameterKind.Choice => p.Choices.Contains(text, StringComparer.Ordinal),
            ParameterKind.Date => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            ParameterKind.DateTime => value.TryGetDateTimeOffset(out _) && text.Length >= 17 &&
                (text.EndsWith('Z') || text[^6] is '+' or '-'),
            ParameterKind.Text => true,
            _ => false
        };
    }

    public string? Text(string name) => _values.TryGetValue(name, out var value) ? value.GetString() : null;
    public int? Number(string name) => _values.TryGetValue(name, out var value) ? value.GetInt32() : null;
    public bool? Flag(string name) => _values.TryGetValue(name, out var value) ? value.GetBoolean() : null;
    public DateOnly? Date(string name) => Text(name) is { } text
        ? DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    public Guid? Id(string name) => Text(name) is not { } text ? null : Guid.TryParseExact(text, "D", out var id)
        && id != Guid.Empty ? id : throw Invalid($"Give a non-empty UUID for {name}.");
    public Guid RequestId => Id("request_id") ?? Guid.NewGuid();
    public DateTimeOffset? Moment(string name) => _values.TryGetValue(name, out var value) ? value.GetDateTimeOffset() : null;

    public static JsonElement FromOptions(ControlCommand command, IReadOnlyDictionary<string, string> options)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
        var result = new JsonObject();
        foreach (var (key, value) in options)
        {
            var parameter = command.Parameters.FirstOrDefault(p => p.Name == key);
            result[key] = parameter?.Kind switch
            {
                ParameterKind.WholeNumber when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                ParameterKind.YesNo when bool.TryParse(value, out var b) => b,
                _ => JsonValue.Create(value)
            };
        }
        return result.Deserialize(ControlJson.Default.JsonElement);
    }

    public static ControlException Invalid(string message) => new(ControlErrors.Invalid, message);
}
