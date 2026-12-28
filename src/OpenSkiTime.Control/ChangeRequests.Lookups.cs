using System.Collections.Concurrent;
using System.Text.Json;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

internal sealed record OnlineQuery(CommandTarget Target, Func<CancellationToken, Task<LookupData>> Fetch,
    TaskCompletionSource? FinishRead = null);

internal abstract record LookupData
{
    internal abstract ControlReply Page(ReadQuery query);
}

internal sealed record LookupRows<T>(IReadOnlyList<T> Values, object? Context = null, Func<T, object>? Display = null) : LookupData
{
    internal override ControlReply Page(ReadQuery query) =>
        query.Page(Values.Select((row, i) => new { item = i + 1, value = Display is null ? (object?)row : Display(row) }), Context);
}

public sealed partial class ChangeRequests
{
    private sealed class Lookup(CommandContext context, DateTimeOffset expires)
    {
        public CommandContext Context { get; } = context;
        internal TaskCompletionSource? FinishRead { get; init; }
        public DateTimeOffset Expires { get; } = expires;
        public CancellationTokenSource Cancellation { get; } = new(TimeSpan.FromMinutes(2));
        public TaskCompletionSource<LookupData?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, Lookup> _lookups = new();

    internal static bool IsLookup(string command) => command is "weather.places" or "weather.hours" or "fis.calendar" or
        "fis.check" or "fis.race" or "fis.courses" or "fissi.preview" or "points.download" or "devices.fetch" or "fis.submission" or "report.homologations" or "report.receipt" or "report.device";

    private const string LookupUnavailable = "This lookup is unavailable or has expired. Start a new lookup.";

    private bool Current(Lookup work) => work.Context.Target!.Generation == workspace.Session.Generation &&
        work.Expires > Now && Volatile.Read(ref _paused) == 0;

    private void ForgetOldLookups()
    {
        foreach (var (id, lookup) in _lookups)
        {
            if (Current(lookup)) { continue; }
            if (lookup.Completion.Task.IsCompleted)
            {
                _lookups.TryRemove(id, out _);
                continue;
            }
            // Keep the task until its final receipt is durable so a concurrent close can drain it.
            try { _ = lookup.Cancellation.CancelAsync(); }
            catch (ObjectDisposedException) { /* Finished between the check and cancellation. */ }
        }
    }

    private async Task CancelLookupsAsync()
    {
        var outstanding = _lookups.Values.Select(x => x.Completion.Task).ToArray();
        ForgetOldLookups();
        // Drain temporary device handles and final receipts before the user closes the application.
        await Task.WhenAll(outstanding);
        _lookups.Clear();
    }

    private ControlReply LookupReply(Guid id, Lookup work)
    {
        if (!Current(work)) { return Error(id, ControlErrors.Conflict, LookupUnavailable); }
        var done = work.Completion.Task;
        if (done.IsCompletedSuccessfully && done.Result is null)
        { return Error(id, ControlErrors.Failed, "Lookup failed. Check the service and its saved settings in OpenSkiTime."); }
        return new(id, JsonSerializer.SerializeToElement(new
        {
            operation = id, state = done.IsCompletedSuccessfully ? "ready" : "running", expires = work.Expires
        }));
    }

    internal Task<ControlReply> StartLookupAsync(ControlHello client, ControlRequest request,
        Func<CancellationToken, Task<OnlineQuery>> prepare, CancellationToken ct) =>
        AdmitAsync(client, request, true, async (attempt, generation) =>
        {
            ForgetOldLookups();
            if (_lookups.Values.Count(x => !x.Completion.Task.IsCompleted) >= 3)
            { return Error(request.Id, ControlErrors.Blocked, "Wait for a running lookup to finish."); }
            var plan = await prepare(ct);
            if (_lookups.Count >= 12)
            {
                var oldest = _lookups.Values.Where(x => x.Completion.Task.IsCompleted).MinBy(x => x.Expires);
                if (oldest is not null) { _lookups.TryRemove(oldest.Context.RequestId, out _); }
            }
            if (plan.Target.Generation != generation || generation != workspace.Session.Generation ||
                plan.Target.SeriesId != (workspace.Session.Series?.Id ?? Guid.Empty) || Volatile.Read(ref _paused) != 0)
            { throw new SeriesConflictException(); }
            var context = attempt with { Target = plan.Target };
            await RecordAsync(context, true, RequestEvent.Started, Now, ct);
            var work = new Lookup(context, Now.AddMinutes(10)) { FinishRead = plan.FinishRead };
            _lookups[request.Id] = work;
            var revision = workspace.Session.Series?.Revision ?? 0;
            // Do not await the service while holding admission. Stop, retry and other edits must remain available.
            _ = Task.Run(() => FetchAsync(work, plan, revision), CancellationToken.None);
            return LookupReply(request.Id, work);
        }, ct);

    private async Task FetchAsync(Lookup work, OnlineQuery plan, long revision)
    {
        LookupData? result = null;
        try
        {
            if (Current(work))
            {
                var token = work.Cancellation.Token;
                // A network handler can ignore cancellation. A device read owns a port until its cleanup completes.
                result = plan.FinishRead is null
                    ? await Task.Run(() => plan.Fetch(token), token).WaitAsync(token)
                    : await plan.Fetch(token);
                if (token.IsCancellationRequested || !Current(work)) { result = null; }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // HTTP errors and service responses can include credentials or personal data.
            result = null;
        }
        try
        {
            await localHistory!.AppendAsync(work.Context, result is null ? RequestEvent.Failed : RequestEvent.Committed,
                Now, plan.Target.SeriesId == Guid.Empty ? null : plan.Target.SeriesId, revision, CancellationToken.None);
        }
        catch (SeriesFileException) { result = null; }
        finally
        {
            work.Completion.TrySetResult(result);
            work.Cancellation.Dispose();
        }
    }

    internal PreparedChange PrepareDeviceStop(ControlHello client, ControlCommand command, ControlRequest request)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        var basis = new ReadBasis(client.Instance, generation, series?.Id, series?.Revision);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var lookup = GetLookup(args.Id("operation")!.Value);
        if (lookup.FinishRead is not { } signal || lookup.Completion.Task.IsCompleted)
        { throw CommandArguments.Invalid("Choose a running report.device operation."); }
        return new(lookup.Context.Target!, command.Risk, command.Summary, "Finish temporary read", ReadQuery.Digest(basis),
            new(EditorKind.Devices), (_, _) => { signal.TrySetResult(); return Task.CompletedTask; });
    }

    private Lookup GetLookup(Guid id)
    {
        if (!_lookups.TryGetValue(id, out var lookup) || !Current(lookup))
        { throw new ControlException(ControlErrors.Conflict, LookupUnavailable); }
        return lookup;
    }

    internal ControlReply ReadLookup(ReadQuery query)
    {
        var id = query.Args.Id("operation")!.Value;
        var lookup = GetLookup(id);
        if (!lookup.Completion.Task.IsCompletedSuccessfully || lookup.Completion.Task.Result is not { } rows)
        { return LookupReply(id, lookup) with { Id = query.RequestId }; }
        query.Basis = query.Basis with { Evidence = ReadQuery.Digest(id) };
        return rows.Page(query);
    }

    internal T LookupResult<T>(CommandArguments args, Guid? competition = null) where T : LookupData
    {
        var lookup = GetLookup(args.Id("operation")!.Value);
        if (!lookup.Completion.Task.IsCompletedSuccessfully) { throw new ControlException(ControlErrors.Blocked, "Wait for this lookup to finish."); }
        if (lookup.Context.Target!.CompetitionId != competition) { throw ReadQuery.Conflict(); }
        return lookup.Completion.Task.Result as T ?? throw CommandArguments.Invalid("Give the matching completed lookup.");
    }

    internal T LookupItem<T>(CommandArguments args, Guid? competition = null)
    {
        var rows = LookupResult<LookupRows<T>>(args, competition);
        var item = args.Number("item")!.Value;
        return item > 0 && item <= rows.Values.Count
            ? rows.Values[item - 1] : throw CommandArguments.Invalid("Give an item number from the matching lookup.");
    }
}
