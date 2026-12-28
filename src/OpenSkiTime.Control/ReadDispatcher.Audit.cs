using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private readonly byte[] _referenceKey = RandomNumberGenerator.GetBytes(32);

    // A row id can be reused in another event. Only accept references issued for this instance and open session.
    private string Encode<T>(T value, string scope)
    {
        var data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value));
        var token = data + "." + Convert.ToHexString(HMACSHA256.HashData(_referenceKey, Encoding.UTF8.GetBytes(scope + "." + data)));
        return Aliases?.Record(token) ?? token;
    }

    private T Decode<T>(string token, string scope) where T : class
    {
        try
        {
            if (Aliases is { } aliases) { token = aliases.FindRecord(token) ?? throw ReadQuery.Conflict(); }
            var fields = token.Split('.');
            if (fields.Length != 2 || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fields[1]),
                HMACSHA256.HashData(_referenceKey, Encoding.UTF8.GetBytes(scope + "." + fields[0]))))
            { throw ReadQuery.Conflict(); }
            return JsonSerializer.Deserialize<T>(Convert.FromBase64String(fields[0])) ?? throw ReadQuery.Conflict();
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw ReadQuery.Conflict(); }
    }

    private async Task<ControlReply> AuditAsync(ReadQuery query, CancellationToken ct)
    {
        var args = query.Args;
        if (pseudonymise && (args.Text("operator") is not null || args.Text("text") is not null))
        { throw CommandArguments.Invalid("Free text audit filters are unavailable with pseudonyms."); }
        var path = workspace.FilePath ?? throw ReadQuery.Conflict();
        var summary = await audit.ReadSummaryAsync(path, ct);
        if (summary.SeriesId != query.Basis.Series) { throw ReadQuery.Conflict(); }
        var version = ReadQuery.Digest(summary);
        query.Basis = query.Basis with { SeriesRevision = summary.Revision, Evidence = version };
        var scope = ReadQuery.Digest(new { query.Basis.Instance, query.Basis.Generation, summary.SeriesId, kind = "record" });
        ControlReply result;
        if (query.Name == "audit.show")
        {
            var item = Decode<AuditReference>(args.Text("record")!, scope);
            var fields = await audit.ReadFieldsAsync(path, item, ct);
            result = query.Answer(new
            {
                item.Source, fields.Values, links = fields.Links.Select(x => new { x.Label, record = Encode(x.Reference, scope) })
            });
        }
        else
        {
            var area = args.Text("area") switch { "raw_timing" => AuditArea.RawTiming, "current_state" => AuditArea.CurrentState, _ => AuditArea.Events };
            var race = args.Text("competition") is { } name ? ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name) : null;
            query.Basis = query.Basis with { Competition = race?.Id };
            var key = query.CursorKey();
            var after = args.Text("cursor") is { } cursor ? Decode<AuditCursor>(cursor, key) : null;
            var filter = new AuditQuery(area, CompetitionId: race?.Id, Run: args.Number("run"), Bib: args.Number("bib"),
                Operator: args.Text("operator") ?? "", Search: args.Text("text") ?? "", From: args.Moment("from"),
                Until: args.Moment("until"), After: after, PageSize: args.Number("limit") ?? CommandCatalogue.DefaultPage,
                ChangedBy: args.Text("changed_by") is { } channel ? Enum.Parse<ChangeChannel>(channel, true) : null);
            if (filter.Search.Length > 500 || filter.Operator.Length > 200 || filter.From >= filter.Until)
            { throw CommandArguments.Invalid("Use at most 500 search characters, 200 operator characters and a positive time range."); }
            var page = await audit.ReadAsync(path, filter, ct);
            result = query.Answer(new
            {
                rows = page.Records.Select(x => new
                {
                    record = Encode(x.Reference, scope), x.Reference.Source, x.At, x.Competition, x.Run, bib = Bib(x.Bib),
                    isForerunner = x.Bib is >= Timing.TimingForerunner.FirstKey, x.Surname, x.FirstName,
                    x.Operator, x.ChangedBy, x.Summary, x.Provenance
                }),
                next = page.Next is null ? null : Encode(page.Next, key)
            });
        }
        if (ReadQuery.Digest(await audit.ReadSummaryAsync(path, ct)) != version) { throw ReadQuery.Conflict(); }
        return result;
    }
}
