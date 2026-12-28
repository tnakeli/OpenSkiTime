using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>What an answer was read from. Never use a revision by itself to identify an event or run.</summary>
internal sealed record ReadBasis(Guid Instance, long Generation, Guid? Series, long? SeriesRevision,
    Guid? Competition = null, Guid? List = null, int? Revision = null, long? RunSelection = null, string? Evidence = null);

internal sealed class ReadQuery(ControlRequest request, CommandArguments args, ReadBasis basis)
{
    public string Name => request.Command;
    public Guid RequestId => request.Id;
    public CommandArguments Args => args;
    public ReadBasis Basis { get; set; } = basis;

    private static readonly JsonSerializerOptions s_wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(), new ExactNumber<long>(), new ExactNumber<decimal>() }
    };

    // JSON clients often parse every number as a double. Preserve the integer ticks and decimal scale.
    private sealed class ExactNumber<T> : JsonConverter<T> where T : struct, IFormattable
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(null, CultureInfo.InvariantCulture));
    }

    public static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, s_wire)));

    public ControlReply Answer<T>(T result) => new(request.Id, JsonSerializer.SerializeToElement(result, s_wire), Digest(Basis));

    public static ControlException Conflict() => new(ControlErrors.Conflict, "The data or selection changed. Read again from the first page.");

    public string CursorKey()
    {
        var filters = request.Arguments?.EnumerateObject().Where(p => p.Name != "cursor")
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value) ?? [];
        return Digest(new { Name, Basis, filters });
    }

    public ControlReply Page<T>(IEnumerable<T> rows, object? context = null)
    {
        var all = rows.ToArray();
        var limit = Args.Number("limit") ?? CommandCatalogue.DefaultPage;
        var offset = 0;
        var key = CursorKey();
        if (Args.Text("cursor") is { } cursor)
        {
            var fields = cursor.Split('.');
            if (fields.Length != 2 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out offset)
                || offset <= 0 || offset >= all.Length || offset % limit != 0 || fields[1] != Digest(new { key, offset }))
            { throw Conflict(); }
        }
        var end = Math.Min(offset + limit, all.Length);
        var next = end == all.Length ? null : end.ToString(CultureInfo.InvariantCulture) + "." + Digest(new { key, offset = end });
        return Answer(new { context, total = all.Length, rows = all[offset..end], next });
    }

    public static CompetitionDetails Resolve(SeriesDetails series, string name)
    {
        var matches = series.Competitions.Where(x => x.Id.ToString().Equals(name, StringComparison.OrdinalIgnoreCase) ||
            x.Values.ShortLabel.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Values.FisCode, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : throw CommandArguments.Invalid(matches.Length == 0
            ? "Race not found. See competitions.list." : "More than one race matches. Give its ID from competitions.list.");
    }
}
