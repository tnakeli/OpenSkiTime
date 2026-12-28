using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Integrations;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    private static async Task ConfirmResultsAsync(DesktopViewModels vm)
    {
        await vm.Results.SendToFisCommand.ExecuteAsync(null);
        await vm.Results.ConfirmSendToFisCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task FisDeliveryLostResponseBlocksTheSameBytesUntilTheOperatorRecordsAVerifiedOutcome()
    {
        var cut = true;
        using var handler = new FisHandler(call => cut ? throw new IOException("lost reply")
            : FisJson(FisAnswer(call.FileName!, "processed", "OK", call.TestMode == "true")));
        var (folder, _, workspace, vm, competition) = await FisXmlRaceAsync(handler);
        try
        {
            await ConfirmResultsAsync(vm);
            var first = Assert.Single(await workspace.ReadFisSendsAsync(competition));
            Assert.Equal(RequestEvent.OutcomeUnknown, first.Last);
            Assert.Equal(Assert.Single(vm.Results.ResultApprovals).Id, first.Delivery.ApprovalId);
            var file = Assert.Single(handler.Calls);
            Assert.Equal(file.Url, first.Delivery.Destination);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(file.File!)), first.Delivery.Digest);
            Assert.Equal(RequestEvent.OutcomeUnknown, (await workspace.FindRequestAsync(first.RequestId))!.Last);
            var old = Assert.Single(vm.Results.ResultRecovery!);
            var path = workspace.FilePath!;
            await workspace.CloseAsync();
            await workspace.OpenAsync(path);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.ResolveFisSendAsync(old.Generation, first, "stale"));
            cut = false;
            var revision = (await workspace.ReadAsync()).Revision;
            await ConfirmResultsAsync(vm);
            Assert.Equal("Previous upload unresolved", vm.Results.ResultSubmissionOutcome!.Title);
            Assert.Single(handler.Calls);
            Assert.Equal(revision, (await workspace.ReadAsync()).Revision);

            // Validation sends the very same bytes to the same endpoint, but in a different mode.
            vm.Results.FisUploadTestMode = true;
            vm.Results.SelectedFisTestScenario = vm.Results.FisTestScenarios.Single(x => x.Scenario == FisUploadTestScenario.ValidateOnly);
            await vm.Results.SendToFisCommand.ExecuteAsync(null);
            Assert.Equal(2, handler.Calls.Count);
            Assert.Equal(file.File, handler.Calls[1].File);
            Assert.Equal("true", handler.Calls[1].TestMode);
            var pending = Assert.Single(vm.Results.ResultRecovery!);
            await vm.Results.ResolveFisSendCommand.ExecuteAsync(pending);
            Assert.Equal(RequestEvent.OutcomeUnknown, (await workspace.FindRequestAsync(first.RequestId))!.Last);
            pending.Reason = "FIS confirmed that the file did not arrive";
            await vm.Results.ResolveFisSendCommand.ExecuteAsync(pending);
            Assert.Null(vm.Results.ResultRecovery);
            Assert.Equal(RequestEvent.Reconciled, (await workspace.FindRequestAsync(first.RequestId))!.Last);
            await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.ResolveFisSendAsync(pending.Generation, first, "again"));
            Assert.Equal(2, handler.Calls.Count);
            vm.Results.FisUploadTestMode = false;
            await ConfirmResultsAsync(vm);
            Assert.Equal(3, handler.Calls.Count);
            var last = (await workspace.ReadFisSendsAsync(competition))[0];
            Assert.Equal(RequestEvent.ResponseReceived, last.Last);
            Assert.Equal(s_fisSubmission, (await workspace.FindRequestAsync(last.RequestId))!.Delivery!.SubmissionId);
        }
        finally { vm.Dispose(); await workspace.DisposeAsync(); Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task FisDeliveryHashesTheTransformedCopyAndOnlyDefiniteRefusalsAllowAnotherTry()
    {
        var status = HttpStatusCode.UnprocessableEntity;
        using var handler = new FisHandler(_ => FisJson(new { message = FisMemberToken }, status));
        var (folder, _, workspace, vm, competition) = await FisXmlRaceAsync(handler);
        try
        {
            vm.Results.FisUploadTestMode = true;
            await vm.Results.SendToFisCommand.ExecuteAsync(null);
            var record = Assert.Single(await workspace.ReadFisSendsAsync(competition));
            Assert.Equal("Validation", record.Result!.Failure);
            Assert.Equal("FIN9991.xml", record.Delivery.FileName);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Assert.Single(handler.Calls).File!)), record.Delivery.Digest);
            Assert.NotEqual(record.Delivery.Digest, Convert.ToHexString(SHA256.HashData(Assert.Single(vm.Results.ResultApprovals).Xml)));
            status = HttpStatusCode.ServiceUnavailable;
            await vm.Results.SendToFisCommand.ExecuteAsync(null);
            await vm.Results.SendToFisCommand.ExecuteAsync(null);
            Assert.Equal(2, handler.Calls.Count);
            Assert.Equal(RequestEvent.OutcomeUnknown, Assert.Single(vm.Results.ResultRecovery!).Send.Last);
            await using var db = new SqliteConnection($"Data Source={workspace.FilePath};Pooling=False");
            await db.OpenAsync();
            using var sql = db.CreateCommand();
            sql.CommandText = "SELECT COUNT(*) FROM ChangeLog WHERE instr(Details, $token) OR instr(Result, $token)";
            sql.Parameters.AddWithValue("$token", FisMemberToken);
            Assert.Equal(0L, await sql.ExecuteScalarAsync());
        }
        finally { vm.Dispose(); await workspace.DisposeAsync(); Directory.Delete(folder, true); }
    }

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData("SendStarted")]
    [InlineData("ResponseReceived")]
    public async Task FisDeliveryAuditFailureRollsBackBeforeUploadOrKeepsTheClaimAfterIt(string failAt)
    {
        using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "OK", false)));
        var (folder, _, workspace, vm, competition) = await FisXmlRaceAsync(handler);
        try
        {
            await using var db = new SqliteConnection($"Data Source={workspace.FilePath};Pooling=False");
            await db.OpenAsync();
            using var sql = db.CreateCommand();
            sql.CommandText = $"""
                CREATE TRIGGER FailDelivery BEFORE INSERT ON ChangeLog WHEN NEW.Event = '{failAt}'
                BEGIN SELECT RAISE(ABORT, 'fail delivery'); END;
                """;
            await sql.ExecuteNonQueryAsync();
            var before = (await workspace.ReadAsync()).Revision;
            await ConfirmResultsAsync(vm);
            if (failAt == "SendStarted")
            {
                Assert.Empty(handler.Calls);
                Assert.Empty(await workspace.ReadApprovedResultsAsync(competition));
                Assert.Equal(before, (await workspace.ReadAsync()).Revision);
            }
            else
            {
                Assert.Contains(s_fisSubmission.ToString("D"), vm.Results.ResultSubmissionOutcome!.Detail);
                Assert.Equal(RequestEvent.SendStarted, Assert.Single(await workspace.ReadFisSendsAsync(competition)).Last);
                await ConfirmResultsAsync(vm);
                Assert.Single(handler.Calls);
            }
        }
        finally { vm.Dispose(); await workspace.DisposeAsync(); Directory.Delete(folder, true); }
    }

    [AvaloniaTheory]
    [Trait("Shard", "2")]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task FisDeliveryUsesTheDesktopXmlAndOnlyOnePostThroughEachClient(string channel)
    {
        using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "OK", call.TestMode == "true")));
        var (folder, xmlPath, workspace, vm, competition) = await FisXmlRaceAsync(handler, control: true);
        try
        {
            await vm.Results.SaveFisXmlCommand.ExecuteAsync(null);
            var expected = await File.ReadAllBytesAsync(xmlPath);
            await using var client = new RaceClient(Path.Combine(folder, "local"), channel);
            await client.InitializeAsync();
            var race = new { competition };
            foreach (var command in new[] { "results.test", "results.send" })
            {
                var test = command == "results.test";
                var request = Guid.NewGuid();
                var basis = (await client.CallAsync("results.files", race)).Basis!;
                object args = test ? new { request_id = request, basis, competition, scenario = "ValidateOnly" } :
                    new { request_id = request, basis, competition };
                await client.CallAsync(command, args);
                var saved = await client.CallAsync("requests.wait", new { request_id = request, seconds = 10 });
                Assert.Equal("received", saved.Result!.Value.GetProperty("state").GetString());
                Assert.Equal(test, saved.Result.Value.GetProperty("test").GetBoolean());
                Assert.Equal(test ? "true" : null, handler.Calls[^1].TestMode);
                Assert.Equal(expected, handler.Calls[^1].File);
                var replay = await client.CallAsync(command, args);
                Assert.Equal(saved.Result.Value.GetRawText(), replay.Result!.Value.GetRawText());
            }
            Assert.Equal(2, handler.Calls.Count);
            Assert.Single(await workspace.ReadApprovedResultsAsync(competition));
        }
        finally
        {
            await vm.Window.PrepareWindowCloseAsync();
            vm.Dispose(); await workspace.DisposeAsync(); Directory.Delete(folder, true);
        }
    }

    private const string SendPipe = "OPENSKITIME_TEST_FIS_SEND_PIPE";

    // Called in a disposable process. The fake HTTP endpoint signals that it received the file, then never replies.
    [Fact]
    public async Task FisDeliveryChild()
    {
        if (Environment.GetEnvironmentVariable(SendPipe) is not { Length: > 0 } pipe)
        { Assert.Skip("Only the FIS crash test starts this worker."); return; }
        using var signal = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
        using var handler = new FisHandler(_ =>
        {
            signal.Connect(10000);
            signal.ReadByte();
            throw new IOException("The parent ended the test.");
        });
        using var http = new HttpClient(handler);
        using var client = new FisResultSubmissionClient(http);
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await workspace.OpenAsync(Path.Combine(Path.GetTempPath(), pipe, "race.ost"));
        var x = Assert.Single(await workspace.ReadApprovedResultsAsync(series.Competitions[0].Id));
        using var send = workspace.BeginFisSend(workspace.NewCommand(), null);
        await workspace.ApproveResultAsync(new(x.CompetitionId, x.FirstListId, x.SecondListId, x.SourceFingerprint, series.Revision,
            x.ApprovedBy, x.XmlFileName, x.Xml, x.CalculatedPenalty, x.AppliedPenalty, x.Information), send.Context);
        await send.SendAsync(client, FisMemberToken);
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task FisDeliveryInAnotherProcessIsProtectedWhileRunningAndAfterDeath()
    {
        using var handler = new FisHandler(_ => throw new InvalidOperationException("Never repeat an uncertain POST."));
        var (folder, _, workspace, vm, competition) = await FisXmlRaceAsync(handler);
        try
        {
            await vm.Results.SaveFisXmlCommand.ExecuteAsync(null);
            var pipe = Path.GetFileName(folder);
            using var signal = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var assembly = typeof(DesktopWorkflowTests).Assembly.Location;
            var start = new ProcessStartInfo(Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-method");
            start.ArgumentList.Add($"{typeof(DesktopWorkflowTests).FullName}.{nameof(FisDeliveryChild)}");
            start.Environment[SendPipe] = pipe;
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            try
            {
                var ready = signal.WaitForConnectionAsync();
                if (await Task.WhenAny(ready, child.WaitForExitAsync()).WaitAsync(TimeSpan.FromMinutes(1)) != ready)
                { Assert.Fail(await output + await errors); }
                await ready;
                var record = Assert.Single(await workspace.ReadFisSendsAsync(competition));
                Assert.Equal(RequestEvent.SendStarted, record.Last);
                await Assert.ThrowsAsync<FisSendBlockedException>(() =>
                    workspace.ResolveFisSendAsync(workspace.Session.Generation, record, "still in flight"));
                await vm.Results.LoadResultsCommand.ExecuteAsync(null);
                await ConfirmResultsAsync(vm);
                Assert.Equal("Previous upload unresolved", vm.Results.ResultSubmissionOutcome!.Title);
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); }
                await child.WaitForExitAsync();
            }
            await workspace.OpenAsync(workspace.FilePath!);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            await ConfirmResultsAsync(vm);
            Assert.Equal("Previous upload unresolved", vm.Results.ResultSubmissionOutcome!.Title);
            Assert.Empty(handler.Calls);
            var item = Assert.Single(vm.Results.ResultRecovery!);
            item.Reason = "Checked the submission with FIS";
            await vm.Results.ResolveFisSendCommand.ExecuteAsync(item);
            Assert.Equal(RequestEvent.Reconciled, Assert.Single(await workspace.ReadFisSendsAsync(competition)).Last);
        }
        finally { vm.Dispose(); await workspace.DisposeAsync(); Directory.Delete(folder, true); }
    }
}
