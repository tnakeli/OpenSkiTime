using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using OpenSkiTime.Cli;
using OpenSkiTime.AiControl;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ControlPipeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("openskitime-control-");
    private ControlClient Client => new(_folder.FullName, "cli", "test", "1");
    private static ControlRequest Request => new(Guid.NewGuid(), "app.status");
    private static readonly CancellationToken s_none = CancellationToken.None;

    public void Dispose() => _folder.Delete(true);

    [Fact]
    [SupportedOSPlatform("windows")]
    public void WindowsControlRequiresTheUserAsOwnerEvenWhenAGroupCanOwnObjects()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Windows pipe ownership requires Windows."); }
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetOwner(identity.User!);
        ControlClient.VerifyWindowsOwner(security);

        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        var denied = Assert.Throws<ControlException>(() => ControlClient.VerifyWindowsOwner(security));
        Assert.Equal(ControlErrors.NotAvailable, denied.Code);
        Assert.Throws<ControlException>(() => ControlClient.VerifyWindowsOwner(new PipeSecurity()));
    }

    [Fact]
    public void TheClientHasNoApplicationStorageOrDesktopDependencies()
    {
        static string[] ProjectReferences(Type type) => type.Assembly.GetReferencedAssemblies()
            .Select(x => x.Name!).Where(x => x.StartsWith("OpenSkiTime.", StringComparison.Ordinal)).Order().ToArray();

        Assert.Empty(ProjectReferences(typeof(ControlProtocol)));
        Assert.Equal(["OpenSkiTime.Control.Contracts"], ProjectReferences(typeof(ControlClient)));
        var host = typeof(ControlHost).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(host, x => x.Name!.StartsWith("Avalonia", StringComparison.Ordinal)
            || x.Name.StartsWith("ModelContextProtocol", StringComparison.Ordinal)
            || x.Name is "OpenSkiTime.Desktop" or "OpenSkiTime.Persistence" or "OpenSkiTime.Devices");
    }

    private sealed class Echo(string name) : IControlDispatcher
    {
        public string SeriesName => name;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ControlReply> ExecuteAsync(ControlHello client, ControlRequest request, CancellationToken ct)
        {
            Started.TrySetResult();
            if (request.Command == "wait") { await Task.Delay(Timeout.Infinite, ct); }
            if (request.Command is "fail" or "competitions.remove") { throw new InvalidOperationException("private diagnostic"); }
            return new(request.Id, JsonSerializer.SerializeToElement(new { series = name, client.Channel, request.Arguments }));
        }
    }

    [Fact]
    public async Task OnlyTheNamedRunningInstanceAnswersEvenWithStaleDiscoveryFiles()
    {
        var client = Client;
        await using var first = new ControlHost(_folder.FullName, new Echo("first"));
        var stale = Guid.NewGuid();
        (first.Record with { Instance = stale, Pipe = ControlProtocol.PipeName(stale), StartedAt = DateTimeOffset.UnixEpoch }).Write(_folder.FullName);
        var wrong = Guid.NewGuid();
        (first.Record with { Instance = wrong }).Write(_folder.FullName);
        await File.WriteAllTextAsync(Path.Combine(InstanceRecord.Folder(_folder.FullName), Guid.NewGuid().ToString("N") + ".json"), "{");
        Assert.Equal(first.Record, Assert.Single(client.Instances()));
        var answer = await client.SendAsync(null, Request, s_none);
        Assert.Equal("first", answer.Result!.Value.GetProperty("series").GetString());
        Guid id;
        await using (var second = new ControlHost(_folder.FullName, new Echo("second")))
        {
            id = second.Record.Instance;
            Assert.Equal(2, client.Instances().Count);
            var error = await Assert.ThrowsAsync<ControlException>(() => client.SendAsync(null, Request, s_none));
            Assert.Equal(ControlErrors.Invalid, error.Code);
            var reply = await client.SendAsync(id, Request, s_none);
            Assert.Equal("second", reply.Result!.Value.GetProperty("series").GetString());
        }
        var missing = await Assert.ThrowsAsync<ControlException>(() => client.SendAsync(id, Request, s_none));
        Assert.Equal(ControlErrors.NotAvailable, missing.Code);
    }

    [Fact]
    public async Task AStalledClientDoesNotBlockAnotherAndDisablingCancelsWork()
    {
        var echo = new Echo("race");
        var host = new ControlHost(_folder.FullName, echo);
        using var idle = Pipe(host);
        Task<ControlReply> pending;
        try
        {
            await idle.ConnectAsync(3000);
            await idle.WriteAsync("{"u8.ToArray());
            pending = Client.SendAsync(null, Request with { Command = "wait" }, s_none);
            await echo.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failed = await Client.SendAsync(null, Request with { Command = "fail" }, s_none);
            Assert.Equal(ControlErrors.Failed, failed.Error!.Code);
            Assert.DoesNotContain("private", failed.Error.Message, StringComparison.Ordinal);
            for (var i = 0; i < 20; i++)
            {
                var request = Request with { Arguments = JsonSerializer.SerializeToElement(new { text = new string('a', 10000) }) };
                var answer = await Client.SendAsync(null, request, s_none);
                Assert.Equal(request.Id, answer.Id);
            }
        }
        finally { await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        await Assert.ThrowsAsync<ControlException>(() => pending);
        Assert.Empty(Client.Instances());
    }

    private static NamedPipeClientStream Pipe(ControlHost host) => new(".", host.Record.Pipe, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    [Fact]
    public async Task CliPassesTypedArgumentsAndReturnsDocumentedExitCodes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
        {
            using var process = ControlProcess.Start(_folder.FullName, args);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output, await error);
        }
        Assert.Equal(5, (await Run("app", "status")).ExitCode);
        await using var host = new ControlHost(_folder.FullName, new Echo("test"));
        var ok = await Run("competitors", "find", "--text", "ÄÄ", "--limit", "3", "--json");
        Assert.Equal((0, ""), (ok.ExitCode, ok.Error));
        var reply = JsonSerializer.Deserialize(ok.Output, ControlJson.Default.ControlReply) ??
            throw new InvalidOperationException();
        var arguments = reply.Result!.Value.GetProperty("Arguments");
        Assert.Equal(3, arguments.GetProperty("limit").GetInt32());
        Assert.Equal("ÄÄ", arguments.GetProperty("text").GetString());
        Assert.Equal(2, (await Run("competitors.find", "--limit", "0")).ExitCode);
        Assert.Equal(2, (await Run("competitors.find", "--text", "a", "--text", "b")).ExitCode);
        Assert.Equal(2, (await Run("app.status", "--unknown", "y")).ExitCode);
        Assert.Equal(2, (await Run("audit.search", "--from", "2026-01-01T10:00:00")).ExitCode);
        Assert.Equal(2, (await Run("series.edit", "--basis", "test", "--series", Guid.NewGuid().ToString())).ExitCode);
        var id = Guid.NewGuid();
        var change = await Run("competitors", "save", "--request-id", id.ToString(), "--basis", "test", "--surname", "Test",
            "--competition", "SL1", "--entered", "true");
        Assert.Equal(0, change.ExitCode);
        var changed = JsonSerializer.Deserialize(change.Output, ControlJson.Default.ControlReply)!;
        Assert.Equal(id, changed.Id);
        Assert.True(changed.Result!.Value.GetProperty("Arguments").GetProperty("entered").GetBoolean());
        var unknown = await Run("competitions.remove", "--request-id", id.ToString(), "--basis", "test", "--competition", "SL1");
        Assert.Equal(7, unknown.ExitCode);
        Assert.Contains(id.ToString(), unknown.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("private diagnostic", unknown.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioServerSeparatesReadsChangesAndApprovalToolsAndKeepsWorkingAfterARejectedCall()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = ControlProcess.Start(_folder.FullName, "mcp");
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        var id = 0;
        async Task<JsonElement> Send(string method, object parameters)
        {
            var message = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters });
            await process.StandardInput.WriteLineAsync(message);
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (line is null) { Assert.Fail(await stderr); }
            var reply = JsonSerializer.Deserialize<JsonElement>(line);
            Assert.Equal(id, reply.GetProperty("id").GetInt32());
            Assert.False(reply.TryGetProperty("error", out _), line);
            return reply.GetProperty("result");
        }
        Task<JsonElement> Call(string name, object arguments) => Send("tools/call", new { name, arguments });
        static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;
        try
        {
            var ready = await Send("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "test", version = "1" } });
            Assert.InRange(ready.GetProperty("instructions").GetString()!.Length, 1, 512);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var tools = (await Send("tools/list", new { })).GetProperty("tools");
            Assert.InRange(tools.GetArrayLength(), 1, 20);
            Assert.True(Encoding.UTF8.GetByteCount(tools.GetRawText()) <= 15000);
            foreach (var tool in tools.EnumerateArray())
            {
                var name = tool.GetProperty("name").GetString();
                var change = name is "run_change" or "run_with_approval" or "change_competitors" or "prepare_start_list"
                    or "control_timing" or "correct_timing" or "undo_change";
                Assert.Equal(!change, tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            }
            Assert.Contains("not_available", Text(await Call("status", new { })), StringComparison.Ordinal);
            await using var host = new ControlHost(_folder.FullName, new Echo("test"));
            Assert.Contains("competitions.list", Text(await Call("find_command", new { text = "competitions.list" })), StringComparison.Ordinal);
            Assert.True((await Call("run_read", new { command = "series.close" })).GetProperty("isError").GetBoolean());
            var request = new { request_id = Guid.NewGuid(), basis = "test", competition = "SL1" };
            foreach (var tool in new[] { "run_read", "run_change" })
            {
                var refused = await Call(tool, new { command = "competitions.remove", arguments = request });
                Assert.Contains("cannot run that class", Text(refused), StringComparison.Ordinal);
            }
            Assert.Contains("outcome_unknown", Text(await Call("run_with_approval",
                new { command = "competitions.remove", arguments = request })), StringComparison.Ordinal);
            Assert.True((await Call("run_change", new { command = "competitions.list" })).GetProperty("isError").GetBoolean());
            Assert.True((await Call("run_with_approval", new { command = "competitors.save" })).GetProperty("isError").GetBoolean());
            foreach (var tool in new[] { "control_timing", "correct_timing" })
            {
                foreach (var refused in new[] { "timing.set-aside", "series.edit", "timing.history",
                    tool == "control_timing" ? "timing.signal" : "timing.stop" })
                {
                    Assert.Contains("cannot run that class", Text(await Call(tool, new { command = refused })), StringComparison.Ordinal);
                }
            }
            var changeId = Guid.NewGuid();
            var edit = new { request_id = changeId, basis = "test", surname = "Synthetic" };
            var changed = await Call("change_competitors", edit);
            Assert.Equal(changeId, JsonSerializer.Deserialize<JsonElement>(Text(changed)).GetProperty("id").GetGuid());
            Assert.Contains("Synthetic", Text(await Call("run_change", new { command = "competitors.save", arguments = edit })), StringComparison.Ordinal);
            Assert.True((await Call("find_competitors", new { limit = "2" })).GetProperty("isError").GetBoolean());
            var ok = await Call("run_read", new { command = "competitions.list" });
            var data = JsonSerializer.Deserialize<JsonElement>(Text(ok)).GetProperty("result");
            Assert.Equal("mcp", data.GetProperty("Channel").GetString());
            Assert.Equal("test", data.GetProperty("series").GetString());
            Assert.Contains("test", Text(await Call("find_competitors", new { limit = 2 })), StringComparison.Ordinal);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally { if (!process.HasExited) { process.Kill(); } }
    }

    [Fact]
    public async Task WrongInstanceOrOldProgramNeverReceivesRaceData()
    {
        var echo = new Echo("private");
        await using var host = new ControlHost(_folder.FullName, echo);
        var hello = new ControlHello(ControlProtocol.Version, host.Record.Instance, ControlProtocol.Build, "mcp", "test", "1");
        foreach (var bad in new[] { hello with { Instance = Guid.NewGuid() }, hello with { Protocol = -1 },
            hello with { Build = "old" }, hello with { Channel = "desktop" } })
        {
            using var pipe = Pipe(host);
            await pipe.ConnectAsync(3000);
            var channel = new MessageChannel(pipe);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await channel.WriteAsync(bad, ControlJson.Default.ControlHello, 4096, timeout.Token);
            var welcome = await channel.ReadAsync(ControlJson.Default.ControlWelcome, 4096, TimeSpan.FromSeconds(5), timeout.Token);
            Assert.NotNull(welcome!.Error);
            Assert.Null(welcome.Series);
        }
        Assert.False(echo.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task FramingPreservesBufferedDataAndRejectsBadMessages()
    {
        var request = Request;
        var line = JsonSerializer.Serialize(request, ControlJson.Default.ControlRequest);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line + "\n" + line + "\n"));
        var channel = new MessageChannel(stream);
        static Task<ControlRequest?> Read(MessageChannel input) =>
            input.ReadAsync(ControlJson.Default.ControlRequest, 4096, TimeSpan.FromSeconds(3), s_none);
        Assert.Equal(request, await Read(channel));
        Assert.Equal(request, await Read(channel));
        Assert.Null(await Read(channel));
        foreach (var input in new[] { line, "{}\n", "{\n", "null\n", new string('a', 4097) + "\n",
            line.Replace("{", "{\"command\":\"other\",", StringComparison.Ordinal) + "\n" })
        {
            using var bad = new MemoryStream(Encoding.UTF8.GetBytes(input));
            var error = await Assert.ThrowsAsync<ControlException>(() => Read(new(bad)));
            Assert.Equal(ControlErrors.Invalid, error.Code);
        }
    }
}
