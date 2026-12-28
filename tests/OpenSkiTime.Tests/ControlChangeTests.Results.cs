using System.Text;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Tests.Rehearsal;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private readonly TestSubmissions _uploads = new();

    private sealed class TestSubmissions : IFisSubmission
    {
        public List<(byte[] Bytes, bool Test)> Sent { get; } = [];
        public TaskCompletionSource? Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<Guid, FisSubmissionResponse> _answers = [];

        public async Task<FisSubmissionResponse> UploadAsync(string fileName, byte[] xml, string token, bool testMode, CancellationToken ct)
        {
            Sent.Add((xml, testMode));
            Entered.TrySetResult();
            if (Pause is { } paused) { await paused.Task.WaitAsync(ct); }
            var id = Guid.NewGuid();
            var submission = new FisSubmission(id, testMode, "success", token, new(1, 0, 1, 0, true), [new(fileName, "processed", token)]);
            return _answers[id] = new(submission, token);
        }

        public Task<FisSubmissionResponse> PollAsync(Guid uuid, string token, CancellationToken ct) => Task.FromResult(_answers[uuid]);
    }

    private async Task CheckResultCommandsAsync()
    {
        const string competition = "SLW";
        var race = new { competition };
        var id = (await _workspace.ReadAsync()).Competitions.Single(x => x.Values.ShortLabel == competition).Id;
        var original = Assert.Single(await _workspace.ReadApprovedResultsAsync(id));
        await Change("results.create", new { request_id = Guid.NewGuid(), competition, basis = await Basis("results.show", race) });
        // The recording keeps its original bytes. Only the software version may change in a new revision.
        var revisions = await _workspace.ReadApprovedResultsAsync(id);
        Assert.Equal(2, revisions.Count);
        Assert.Equal(original.Xml, revisions[0].Xml);
        var latest = revisions[^1];
        var expected = RaceOutcome.ComparableXml(original.Xml).Replace("<Softwareversion></Softwareversion>",
            $"<Softwareversion>{ProductInfo.Version}</Softwareversion>", StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), latest.Xml);
        var path = Path.Combine(_root.FullName, "export.xml");
        var export = new { request_id = Guid.NewGuid(), competition, path, revision = latest.Revision, basis = await Basis("results.files", race) };
        await Change("results.export", export);
        Assert.Equal(latest.Xml, await File.ReadAllBytesAsync(path));
        var again = export with { request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.Blocked, (await Send("results.export", again, again.request_id)).Error?.Code);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("results.replace", again, again.request_id)).Error?.Code);
        await File.WriteAllTextAsync(path, "changed after preview");
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Equal("changed after preview", await File.ReadAllTextAsync(path));
        await Change("results.replace", export with { request_id = Guid.NewGuid() });
        Assert.Equal(latest.Xml, await File.ReadAllBytesAsync(path));

        var invalid = new { request_id = Guid.NewGuid(), competition, basis = export.basis, scenario = "ValidateOnly", test = false };
        Assert.Equal(ControlErrors.Invalid, (await Send("results.test", invalid, invalid.request_id)).Error?.Code);
        Assert.Empty(_uploads.Sent);
        foreach (var name in new[] { "results.test", "results.send" })
        {
            _exercised.Add(name);
            var request = Guid.NewGuid();
            var basis = await Basis("results.penalty", race);
            object args = name == "results.test" ? new { request_id = request, competition, basis, scenario = "SimulateSuccess" }
                : new { request_id = request, competition, basis };
            var reply = await Send(name, args, request);
            if (name == "results.send")
            {
                Assert.Equal(ControlErrors.ApprovalRequired, reply.Error?.Code);
                Assert.Single(_uploads.Sent);
                var card = _requests.First!;
                Assert.Contains("FIN9123.xml", card.Preview, StringComparison.Ordinal);
                Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(latest.Xml)), card.Preview, StringComparison.Ordinal);
                reply = (await _requests.DecideAsync(card.Key, true))!;
            }
            Assert.True(reply.Error is null, name + " " + reply.Error);
            Assert.Equal("sending", reply.Result!.Value.GetProperty("state").GetString());
            var answer = await Send("requests.wait", new { request_id = request, seconds = 5 }, request);
            Assert.True(answer.Error is null, name + " " + answer.Error);
            var result = answer.Result!.Value;
            Assert.Equal("received", result.GetProperty("state").GetString());
            Assert.Equal(name == "results.test", result.GetProperty("test").GetBoolean());
            Assert.Equal(RequestEvent.ResponseReceived, (await _workspace.FindRequestAsync(request))!.Last);
            Assert.Equal(result.GetRawText(), (await Send(name, args, request)).Result!.Value.GetRawText());
            var check = await Lookup("fis.submission", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"),
                submission = result.GetProperty("submission").GetGuid() });
            Assert.DoesNotContain("synthetic", check.Page.Result!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(2, _uploads.Sent.Count);
        Assert.True(_uploads.Sent[0].Test);
        Assert.NotEqual(latest.Xml, _uploads.Sent[0].Bytes);
        Assert.False(_uploads.Sent[1].Test);
        Assert.Equal(latest.Xml, _uploads.Sent[1].Bytes);
    }

    [Fact]
    public async Task FisUploadRechecksApprovalAndReleasesAdmissionBeforeTheNetwork()
    {
        _allow = true;
        await File.WriteAllBytesAsync(Path.Combine(_root.FullName, "race.ost"), RaceRecording.Read("fis-slalom").EventFile);
        var path = Path.Combine(_root.FullName, "race.ost");
        await _workspace.UpgradeAsync(path);
        await _workspace.OpenAsync(path);
        const string competition = "SLW";
        var request = new { request_id = Guid.NewGuid(), competition, basis = await Basis("results.show", new { competition }) };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("results.send", request, request.request_id)).Error?.Code);
        var card = _requests.First!;
        var series = await _workspace.ReadAsync();
        await _workspace.SaveSeriesAsync(series.Values with { Name = "Updated" }, series.Revision);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(card.Key, true))!.Error?.Code);
        Assert.Empty(_uploads.Sent);
        request = request with { request_id = Guid.NewGuid(), basis = await Basis("results.files", new { competition }) };
        _uploads.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("results.send", request, request.request_id)).Error?.Code);
        Assert.Null((await _requests.DecideAsync(_requests.First!.Key, true))!.Error);
        await _uploads.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("sending", (await Send("results.send", request, request.request_id)).Result!.Value.GetProperty("state").GetString());
        await Change("series.edit", new { request_id = Guid.NewGuid(), series = series.Id, basis = await Basis("series.show"), name = "Changed" });
        _uploads.Pause.SetException(new IOException("response lost"));
        var wait = await Send("requests.wait", new { request_id = request.request_id, seconds = 5 }, request.request_id);
        Assert.Equal(ControlErrors.OutcomeUnknown, wait.Error?.Code);
        Assert.Equal(ControlErrors.OutcomeUnknown, (await Send("results.send", request, request.request_id)).Error?.Code);
        // A new approval cannot release the unknown send. Both callers and durable replay need the recovery instruction.
        var retry = request with { request_id = Guid.NewGuid(), basis = await Basis("results.files", new { competition }) };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("results.send", retry, retry.request_id)).Error?.Code);
        var blocked = (await _requests.DecideAsync(_requests.First!.Key, true))!.Error;
        Assert.Equal(ControlErrors.Blocked, blocked?.Code);
        Assert.Contains("resolve", blocked!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_requests.First);
        Assert.Equal(RequestEvent.Failed, (await _workspace.FindRequestAsync(retry.request_id))!.Last);
        await _workspace.OpenAsync(path);
        Assert.Equal(blocked, (await Send("requests.wait", new { retry.request_id, seconds = 0 }, retry.request_id)).Error);
        Assert.Equal(blocked, (await Send("results.send", retry, retry.request_id)).Error);
        Assert.Single(_uploads.Sent);
    }
}
