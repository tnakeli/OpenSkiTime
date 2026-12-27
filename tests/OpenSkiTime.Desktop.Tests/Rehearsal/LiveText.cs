using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>What live timing publishes during a race as text: after every step, the values that changed.</summary>
internal sealed class LiveText
{
    private readonly StringBuilder _text = new();
    private Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public string Text => _text.ToString();

    public void Add(int step, LiveSnapshot snapshot)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        Read(values, "", JsonSerializer.SerializeToNode(snapshot, LiveJson.Options));
        // Counts how many times it was built, also when nothing changed.
        values.Remove("version");
        values.Remove("updatedAt");
        var changes = values.Where(x => !_values.TryGetValue(x.Key, out var before) || before != x.Value).Select(x => $" {x.Key}: {x.Value}")
            .Concat(_values.Keys.Where(x => !values.ContainsKey(x)).Select(x => $" {x}: removed")).ToArray();
        _values = values;
        if (changes.Length == 0) { return; }
        _text.Append(CultureInfo.InvariantCulture, $"STEP {step} at {snapshot.UpdatedAt:yyyy-MM-ddTHH:mm:ss.fffzzz}\n");
        foreach (var x in changes) { _text.Append(x).Append('\n'); }
    }

    // A result is named by its bib and a run by its number, so a racer who comes between others changes only one line.
    private static void Read(Dictionary<string, string> values, string path, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject x when path.Split(' ')[^1] is "result" or "competitor" or "split" or "forerunner":
                values[path + " " + Key(x)] = string.Join(' ', x.Where(p => p.Value is not JsonArray).Select(p => $"{p.Key}={p.Value?.ToJsonString(LiveJson.Options) ?? "null"}"));
                foreach (var p in x.Where(p => p.Value is JsonArray)) { Read(values, $"{path} {Key(x)} {p.Key}", p.Value); }
                break;
            case JsonObject x: foreach (var p in x) { Read(values, path.Length == 0 ? p.Key : path + " " + p.Key, p.Value); } break;
            case JsonArray x when x.All(i => i is JsonObject):
                foreach (var i in x.Cast<JsonObject>())
                {
                    if (path == "runs") { Read(values, "run " + Key(i), i); }
                    else { Read(values, path[..^1], i); }
                }
                break;
            default: values[path] = node?.ToJsonString(LiveJson.Options) ?? "null"; break;
        }
    }

    private static string Key(JsonObject x) => (x["bib"] ?? x["number"] ?? x["letter"] ?? x["id"])!.ToString();
}
