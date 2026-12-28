using OpenSkiTime.Application;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class LocalCommandHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-local-log-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset s_now = DateTimeOffset.UnixEpoch;

    private static CommandContext Client() => new(Guid.NewGuid(), new(ChangeChannel.Mcp, "Synthetic", "1", Guid.NewGuid()), "Test", s_now)
    { Command = "series.open", ContentHash = "test-digest" };

    [Fact]
    public async Task BeforeFirstChangeAReadDoesNotCreateStorage()
    {
        Assert.Null(await new LocalCommandHistory(_root).FindRequestAsync(Guid.NewGuid()));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task OnlyOneWindowCanClaimTheSameRequestAndLosingTheAnswerNeverReopensIt()
    {
        var request = Client();
        async Task<CommandContext?> StartAsync(CommandContext context)
        {
            try
            {
                await new LocalCommandHistory(_root).AppendAsync(context, RequestEvent.Started, s_now);
                return context;
            }
            catch (SeriesConflictException) { return null; }
        }
        var other = request with { Origin = request.Origin with { ConnectionId = Guid.NewGuid() } };
        var results = await Task.WhenAll(Task.Run(() => StartAsync(request)), Task.Run(() => StartAsync(other)));
        var winner = Assert.Single(results.OfType<CommandContext>());
        var restarted = new LocalCommandHistory(_root);
        Assert.Equal(RequestEvent.Started, (await restarted.FindRequestAsync(request.RequestId))!.Last);
        Assert.Null(await StartAsync(winner));
        await Assert.ThrowsAsync<SeriesConflictException>(() => restarted.AppendAsync(winner with { ContentHash = "different" },
            RequestEvent.Committed, s_now, revision: 1));
        await restarted.AppendAsync(winner, RequestEvent.OutcomeUnknown, s_now);
        Assert.Null(await StartAsync(winner));
        Assert.Equal(RequestEvent.OutcomeUnknown, (await restarted.FindRequestAsync(request.RequestId))!.Last);
    }

    [Fact]
    public async Task ApprovalAndCompletionAreBoundToOneConnectionAndPreserveTheExactRevision()
    {
        var owner = Client();
        var history = new LocalCommandHistory(_root);
        await history.AppendAsync(owner, RequestEvent.ApprovalAsked, s_now);
        await Assert.ThrowsAsync<SeriesConflictException>(() => history.AppendAsync(owner, RequestEvent.Committed, s_now, revision: 1));
        await Assert.ThrowsAsync<SeriesConflictException>(() => history.AppendAsync(owner with { Origin = Client().Origin }, RequestEvent.Approved, s_now));
        await history.AppendAsync(owner, RequestEvent.Approved, s_now);
        await history.AppendAsync(owner, RequestEvent.Started, s_now);
        await history.AppendAsync(owner, RequestEvent.Committed, s_now, Guid.NewGuid(), long.MaxValue);
        await Assert.ThrowsAsync<SeriesConflictException>(() => history.AppendAsync(owner, RequestEvent.Failed, s_now));
        var answer = await new LocalCommandHistory(_root).FindRequestAsync(owner.RequestId);
        Assert.Equal(new RequestRecord(owner.Command!, owner.ContentHash, owner.Origin.ConnectionId, RequestEvent.Committed, long.MaxValue), answer);
    }

    [Fact]
    public async Task DamagedHistoryIsNotRecreatedOrReportedAsAnUnusedRequestId()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "local-history.sqlite3");
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        await File.WriteAllBytesAsync(file, bytes);
        var history = new LocalCommandHistory(_root);
        await Assert.ThrowsAsync<SeriesFileException>(() => history.FindRequestAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<SeriesFileException>(() => history.AppendAsync(Client(), RequestEvent.Started, s_now));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }
}
