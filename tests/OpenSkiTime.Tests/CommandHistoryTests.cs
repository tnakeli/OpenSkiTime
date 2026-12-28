using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class CommandHistoryTests : IDisposable
{
    private readonly BackupFolder _folder = new();
    private string PathForTest => _folder.PathFor("history.ost");
    public void Dispose() => _folder.Dispose();

    private static CommandContext Client(SeriesWorkspace workspace) => new(Guid.NewGuid(),
        new(ChangeChannel.Mcp, "Synthetic client", "1.0", Guid.NewGuid()), "Test desk", BackupFixture.T0)
    {
        Command = "series.edit", ContentHash = new string('A', 64),
        Target = new(workspace.Session.Generation, workspace.Session.Series!.Id)
    };

    private static CommandContext Approved(CommandContext context) => context with
    { Target = context.Target! with { ApprovedAt = context.At.AddMinutes(1) } };

    private string? Sql(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = PathForTest, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task TheDecisionAndResultCommitWithTheEditOrRollBackTogether()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await TimingStorageTests.SeedAsync(workspace, PathForTest, 1);
        var context = Client(workspace);
        var seen = workspace.Session.Series!;
        var edit = seen.Values with { Location = "North slope" };
        await workspace.RecordRequestAsync(context, RequestEvent.ApprovalAsked, context.At);
        var key = context.RequestId.ToString().ToUpperInvariant();
        var history = $"SELECT group_concat(Event, ',') FROM (SELECT Event FROM ChangeLog WHERE RequestId = '{key}' ORDER BY Id)";
        Sql("CREATE TRIGGER FailRecord BEFORE INSERT ON ChangeLog WHEN NEW.Event='Committed' BEGIN SELECT RAISE(ABORT,'Test'); END");
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.SaveSeriesAsync(edit, seen.Revision, Approved(context)));
        Assert.Equal("ApprovalAsked", Sql(history));
        Assert.Equal(seen.Values, (await workspace.ReadAsync()).Values);
        Sql("DROP TRIGGER FailRecord");
        await workspace.SaveSeriesAsync(edit, seen.Revision, Approved(context));
        Assert.Equal("ApprovalAsked,Approved,Committed", Sql(history));
        Assert.Same(seen, workspace.Session.Series);
        Assert.Equal(edit, (await workspace.ReadAsync()).Values);
        await workspace.OpenAsync(PathForTest);
        var result = await workspace.FindRequestAsync(context.RequestId);
        Assert.Equal(RequestEvent.Committed, result!.Last);
        Assert.Equal(seen.Revision + 1, result.Revision);
        Assert.Equal((seen.Revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Sql($"SELECT json_extract(Result, '$.revision') FROM ChangeLog WHERE RequestId = '{key}' AND Event = 'Committed'"));
        Assert.Equal(context.ContentHash, result.ContentHash);
    }

    [Fact]
    public async Task TheSameOpeningAndTheSameWaitingRequestAreRequiredEvenWhenTheRevisionMatches()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        await TimingStorageTests.SeedAsync(workspace, PathForTest, 1);
        var context = Client(workspace);
        var seen = workspace.Session.Series!;
        Task TrySave(CommandContext request) => workspace.SaveSeriesAsync(seen.Values, seen.Revision, request);
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(Approved(context)));
        await workspace.RecordRequestAsync(context, RequestEvent.ApprovalAsked, context.At);
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(context));
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(Approved(context with { ContentHash = new string('B', 64) })));
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(Approved(context with
            { Origin = context.Origin with { ConnectionId = Guid.NewGuid() } })));
        await workspace.RecordRequestAsync(context, RequestEvent.Rejected, context.At.AddMinutes(1));
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(Approved(context)));
        await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.RecordRequestAsync(context, RequestEvent.Lapsed, context.At));
        Assert.Equal(RequestEvent.Rejected, (await workspace.FindRequestAsync(context.RequestId))!.Last);
        var beforeSwitch = Client(workspace);
        await workspace.OpenAsync(PathForTest);
        await Assert.ThrowsAsync<SeriesConflictException>(() => TrySave(beforeSwitch));
        Assert.Null(await workspace.FindRequestAsync(beforeSwitch.RequestId));
        Assert.Equal(seen.Revision, (await workspace.ReadAsync()).Revision);
    }

    [Fact]
    public async Task ASecondProcessCannotSaveAnotherEditWithAnExistingRequestId()
    {
        await using var first = new SeriesWorkspace(new SqliteSeriesFileStore());
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await TimingStorageTests.SeedAsync(first, PathForTest, 1);
        await other.OpenAsync(PathForTest);
        var original = Client(first);
        var seen = first.Session.Series!;
        await first.SaveSeriesAsync(seen.Values, seen.Revision, original);
        var current = await other.ReadAsync();
        var repeated = Client(other) with { RequestId = original.RequestId };
        await Assert.ThrowsAsync<SeriesConflictException>(() =>
            other.SaveSeriesAsync(current.Values with { Name = "Should never be applied" }, current.Revision, repeated));
        Assert.Equal(current.Revision, (await first.ReadAsync()).Revision);
        Assert.Equal(current.Revision, (await other.FindRequestAsync(original.RequestId))!.Revision);
    }
}
