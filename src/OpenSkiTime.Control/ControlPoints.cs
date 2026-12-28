using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>The saved desktop archive is the only source for offline searches and points updates.</summary>
public sealed class ControlPoints(Func<byte[]?> load, Func<DateOnly, CancellationToken, Task<byte[]>> download,
    Func<byte[], FisPointsList, string?, CancellationToken, Task> store)
{
    private sealed record Downloaded(byte[] Archive, string? Previous, FisPointsListInfo Info, int Athletes) : LookupData
    {
        internal override ControlReply Page(ReadQuery query) => query.Page(new[]
        {
            new { Info.Code, Info.Name, Info.ValidFrom, Info.ValidTo, Athletes, replaces = Previous is not null }
        });
    }

    private sealed record Cached(string Hash, FisPointsList List);
    private volatile Cached? _cached;

    private byte[]? LoadArchive()
    {
        try { return load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Cannot read the saved FIS points list."); }
    }

    private Cached Current()
    {
        var bytes = LoadArchive() ?? throw new ControlException(ControlErrors.Blocked, "Download and store a FIS points list first.");
        var hash = FisPointsListReader.ArchiveId(bytes)!;
        if (_cached is { } previous && hash == previous.Hash) { return previous; }
        var result = new Cached(hash, FisPointsListReader.Read(bytes));
        _cached = result;
        return result;
    }

    internal OnlineQuery Download(CommandTarget target, CommandArguments args)
    {
        var date = args.Date("date")!.Value;
        return new(target, async token =>
        {
            var previous = FisPointsListReader.ArchiveId(LoadArchive());
            var bytes = await download(date, token);
            token.ThrowIfCancellationRequested();
            var parsed = FisPointsListReader.ReadEffective(bytes, date);
            return new Downloaded(bytes, previous, parsed.Info, parsed.Athletes.Count);
        });
    }

    internal PreparedChange PrepareStore(Guid instance, SeriesWorkspace workspace, ChangeRequests requests, ControlCommand command,
        CommandArguments args)
    {
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        var basis = new ReadBasis(instance, generation, series?.Id, series?.Revision, Evidence: ReadQuery.Digest(args.Id("operation")!.Value));
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var result = requests.LookupResult<Downloaded>(args);
        if (result.Previous != FisPointsListReader.ArchiveId(LoadArchive())) { throw ReadQuery.Conflict(); }
        if ((command.Name == "points.replace") != (result.Previous is not null))
        { throw CommandArguments.Invalid("Use points.store for a new cache or points.replace for an existing one."); }
        var fingerprint = ReadQuery.Digest(new { basis, result.Previous, content = FisPointsListReader.ArchiveId(result.Archive) });
        var before = result.Previous is null ? "new" : result.Previous[..12];
        return new(new(generation, series?.Id ?? Guid.Empty), command.Risk, "Save FIS points list",
            $"fis-points-list.zip · {before} → {result.Info.Code} · {result.Info.Name} · {result.Athletes} athletes",
            fingerprint, new(EditorKind.Import), async (_, ct) =>
            {
                var parsed = FisPointsListReader.Read(result.Archive);
                await store(result.Archive, parsed, result.Previous, ct);
            });
    }

    internal ControlReply Search(ReadQuery query)
    {
        var search = query.Args.Text("search")!.Trim();
        if (search.Length < 2) { throw CommandArguments.Invalid("Enter at least two characters."); }
        var cache = Current();
        query.Basis = query.Basis with { Evidence = cache.Hash };
        return query.Page(cache.List.Search(search), cache.List.Info);
    }

    private async Task<(ReadBasis Basis, FisPointsUpdate Update)> PreviewAsync(Guid instance, SeriesWorkspace workspace,
        CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var view = await workspace.ReadOverviewAsync(ct: ct);
        var cache = Current();
        var code = args.Text("code");
        var update = FisPointsUpdate.Prepare(view, cache.List, code);
        var evidence = ReadQuery.Digest(new { cache.Hash, code, update });
        return (new(instance, generation, view.Series.Id, view.Series.Revision, Evidence: evidence), update);
    }

    internal async Task<ControlReply> ReadPreviewAsync(ReadQuery query, SeriesWorkspace workspace, CancellationToken ct)
    {
        var (basis, update) = await PreviewAsync(query.Basis.Instance, workspace, query.Args, ct);
        query.Basis = basis;
        return query.Page(update.Batch.Rows, new { update.DuplicateCodes, update.MissingCodes, list = update.Batch.PointsLists![0] });
    }

    internal async Task<PreparedChange> PrepareAsync(Guid instance, SeriesWorkspace workspace, ControlCommand command,
        CommandArguments args, CancellationToken ct)
    {
        var (basis, update) = await PreviewAsync(instance, workspace, args, ct);
        var fingerprint = ReadQuery.Digest(basis);
        if (args.Text("basis") != fingerprint) { throw ReadQuery.Conflict(); }
        var batch = update.Batch;
        if (batch.Rows.Count == 0) { throw CommandArguments.Invalid("No points or identity changes to save."); }
        if (command.Name == "points.apply" && args.Flag("reviewed") != true)
        { throw new ControlException(ControlErrors.Blocked, "Review the proposed details and points changes first."); }
        var summary = $"{batch.PointsLists![0].Code} · {batch.Rows.Count} competitors · {update.DuplicateCodes} duplicate codes skipped" +
            $" · {update.MissingCodes} not on the list, discipline points cleared";
        return new(new(basis.Generation, batch.SeriesId), command.Risk, "Save FIS points and details", summary,
            fingerprint, new(EditorKind.Import), (context, token) => workspace.ApplyDeskBatchAsync(batch, context, token));
    }
}
