using System.Text.Json;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ChangeRequestTests : IAsyncLifetime
{
    private readonly BackupFolder _folder = new();
    private readonly ManualClock _clock = new(BackupFixture.T0);
    private readonly ControlHello _client = new(ControlProtocol.Version, Guid.NewGuid(), ControlProtocol.Build, "mcp", "Synthetic", "1.0");
    private readonly SeriesWorkspace _workspace;
    private readonly ChangeRequests _requests;
    private bool _requiresApproval = true;
    private int _saves;
    private string _fingerprint = "first";
    private readonly Guid _row = Guid.NewGuid();
    private string PathForTest => _folder.PathFor("race.ost");

    public ChangeRequestTests()
    {
        _workspace = new(new SqliteSeriesFileStore(), environment: RaceEnvironment.System with { Clock = _clock });
        _requests = new(_workspace, () => _requiresApproval);
    }

    public async ValueTask InitializeAsync() => await TimingStorageTests.SeedAsync(_workspace, PathForTest, 1);

    public async ValueTask DisposeAsync()
    {
        await _requests.DisposeAsync();
        await _workspace.DisposeAsync();
        _folder.Dispose();
    }

    private static ControlRequest Request() => new(Guid.NewGuid(), "test.edit", JsonSerializer.SerializeToElement(new { name = "North", basis = "test" }));

    // Exercise every policy with the same harmless, real transaction. No test command is registered in the application.
    private Task<ControlReply> Submit(ControlRequest request, RiskClass risk = RiskClass.Approval) =>
        _requests.SubmitAsync(_client, request, async ct =>
        {
            var series = await _workspace.ReadRaceIndexAsync(ct);
            return new(new(_workspace.Session.Generation, series.Id), risk, "Rename test event", "New name: North",
                _fingerprint + series.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), new(EditorKind.Competitor, _row),
                async (context, token) =>
                {
                    _saves++;
                    await _workspace.SaveSeriesAsync(series.Values with { Name = "North" }, series.Revision, context, token);
                });
        });

    [Fact]
    public async Task RetryNeverMeansConsentAndTwoClicksCommitOnlyOnce()
    {
        var request = Request();
        var original = await Submit(request);
        Assert.Equal(ControlErrors.ApprovalRequired, original.Error!.Code);
        var card = _requests.First!;
        Assert.Equal(request.Id, card.RequestId);
        Assert.Equal(_client.Client, card.Client);
        Assert.Equal(original, await Submit(request with { Arguments = JsonSerializer.SerializeToElement(new { basis = "test", name = "North" }) }));
        Assert.Equal(ControlErrors.Invalid, (await Submit(request with { Arguments = JsonSerializer.SerializeToElement(new { name = "South" }) })).Error!.Code);
        Assert.Null(await _requests.DecideAsync(request.Id, true));
        Assert.Equal(0, _saves);
        var wait = _requests.WaitAsync(request.Id, TimeSpan.FromSeconds(10));
        var decisions = await Task.WhenAll(_requests.DecideAsync(card.Key, true), _requests.DecideAsync(card.Key, true));
        var result = Assert.Single(decisions.OfType<ControlReply>());
        Assert.Null(result.Error);
        Assert.Equal(result, await wait);
        Assert.Equal(1, _saves);
        Assert.Null(_requests.First);
        Assert.Equal("North", (await _workspace.ReadAsync()).Values.Name);
        await _workspace.OpenAsync(PathForTest);
        await using var restarted = new ChangeRequests(_workspace, () => true);
        var replay = await restarted.SubmitAsync(_client with { Instance = Guid.NewGuid() }, request, _ => throw new InvalidOperationException());
        Assert.Equal(result.Result!.Value.GetRawText(), replay.Result!.Value.GetRawText());
        Assert.Equal(1, _saves);
    }

    [Theory]
    [InlineData(RiskClass.Change, true, null)]
    [InlineData(RiskClass.Approval, false, null)]
    [InlineData(RiskClass.ApprovalAlways, false, ControlErrors.ApprovalRequired)]
    [InlineData(RiskClass.ApplicationOnly, false, ControlErrors.Blocked)]
    [InlineData(RiskClass.ApplicationOnly, true, ControlErrors.Blocked)]
    public async Task OnlyTheOperatorsSettingCanSkipAnOptionalApproval(RiskClass risk, bool enabled, string? error)
    {
        _requiresApproval = enabled;
        var request = Request();
        var result = await Submit(request, risk);
        Assert.Equal(error, result.Error?.Code);
        Assert.Equal(error is null ? 1 : 0, _saves);
        if (error == ControlErrors.ApprovalRequired)
        {
            Assert.Null((await _requests.DecideAsync(_requests.First!.Key, true))!.Error);
            Assert.Equal(1, _saves);
        }
        else { Assert.Null(_requests.First); }
    }

    [Theory]
    [InlineData("expiry", RequestEvent.Expired)]
    [InlineData("reject", RequestEvent.Rejected)]
    [InlineData("changed", RequestEvent.Lapsed)]
    [InlineData("editor", RequestEvent.Lapsed)]
    [InlineData("operator", RequestEvent.Lapsed)]
    [InlineData("switch", RequestEvent.Lapsed)]
    [InlineData("outside", RequestEvent.Lapsed)]
    public async Task ADecisionOnlyAppliesToThePreviewTheOperatorSaw(string reason, RequestEvent expected)
    {
        var request = Request();
        await Submit(request);
        var card = _requests.First!;
        using var cancel = new CancellationTokenSource();
        var wait = _requests.WaitAsync(request.Id, TimeSpan.FromSeconds(15), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(card, _requests.First);
        switch (reason)
        {
            case "expiry":
                _clock.Advance(TimeSpan.FromMinutes(10));
                await _requests.ExpireAsync();
                break;
            case "changed": _fingerprint = "second"; break;
            case "editor": _workspace.Session.Edits.Replace([new(EditorKind.Competitor, _row)]); break;
            case "operator": _workspace.Session.OperatorText = "Second desk"; break;
            case "switch":
                await _requests.PauseAsync();
                await _workspace.OpenAsync(PathForTest);
                _requests.Resume();
                break;
            case "outside":
                await using (var other = new SeriesWorkspace(new SqliteSeriesFileStore()))
                {
                    var current = await other.OpenAsync(PathForTest);
                    await other.SaveSeriesAsync(current.Values, current.Revision);
                }
                break;
        }
        await _requests.DecideAsync(card.Key, reason != "reject");
        Assert.Null(_requests.First);
        Assert.Equal(expected, (await _workspace.FindRequestAsync(request.Id))!.Last);
        var replay = await Submit(request);
        Assert.Equal(expected == RequestEvent.Rejected ? ControlErrors.Blocked : ControlErrors.Conflict, replay.Error!.Code);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public async Task AChangeToAnotherRowCanRunWhileARequestWaits()
    {
        _workspace.Session.Edits.Replace([new(EditorKind.Competitor, Guid.NewGuid())]);
        var waiting = Request();
        Assert.Equal(ControlErrors.ApprovalRequired, (await Submit(waiting)).Error!.Code);
        var wait = _requests.WaitAsync(waiting.Id, TimeSpan.FromSeconds(15));
        Assert.Null((await Submit(Request(), RiskClass.Change)).Error);
        await _requests.DecideAsync(_requests.First!.Key, true);
        Assert.Equal(ControlErrors.Conflict, (await wait).Error!.Code);
        Assert.Equal(1, _saves);
    }
}
