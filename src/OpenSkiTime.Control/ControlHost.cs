using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenSkiTime.AiControl;

public interface IControlDispatcher
{
    string? SeriesName { get; }
    Task<ControlReply> ExecuteAsync(ControlHello client, ControlRequest request, CancellationToken ct);
}

/// <summary>One short connection per request. A stalled client occupies at most one of the fixed number of slots.</summary>
public sealed class ControlHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _localData;
    private readonly IControlDispatcher _dispatcher;
    private readonly Task[] _slots;
    private int _connected;
    private long _lastConnectedAt;

    public InstanceRecord Record { get; }
    public int Connections => Volatile.Read(ref _connected);
    public DateTimeOffset? LastConnection => Interlocked.Read(ref _lastConnectedAt) is > 0 and var ticks
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    public bool IsRunning => !_stop.IsCancellationRequested;

    public ControlHost(string localData, IControlDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _localData = localData;
        using var process = Process.GetCurrentProcess();
        var id = Guid.NewGuid();
        Record = new(id, ControlProtocol.PipeName(id), ControlProtocol.Version, ControlProtocol.Build,
            process.Id, process.StartTime.ToUniversalTime());

        // Create the listeners before advertising this instance. Never start under the UI synchronization context.
        _slots = new Task[ControlProtocol.MaxConnections];
        try
        {
            var ct = _stop.Token;
            for (var i = 0; i < _slots.Length; i++)
            {
                var pipe = Listen();
                _slots[i] = Task.Run(() => ServeAsync(pipe, ct), CancellationToken.None);
            }
            Record.Write(localData);
        }
        catch
        {
            _stop.Cancel();
            _stop.Dispose();
            throw;
        }
    }

    private NamedPipeServerStream Listen()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new(Record.Pipe, PipeDirection.InOut, ControlProtocol.MaxConnections,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        // CurrentUserOnly would replace the supplied ACL. Restrict it to this user and explicitly deny network logons,
        // including connections from another computer with the same account.
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException();
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(Record.Pipe, PipeDirection.InOut, ControlProtocol.MaxConnections,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(ct);
                    await ExchangeAsync(new MessageChannel(pipe), ct);
                    // Disconnect can discard unread bytes on Windows. The client closes as soon as it has the reply.
                    using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drain.CancelAfter(TimeSpan.FromSeconds(5));
                    _ = await pipe.ReadAsync(new byte[1], drain.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ControlException or UnauthorizedAccessException)
                { /* A disconnect, bad frame or timeout affects only this client. */ }
                finally
                {
                    // A broken pipe can be disconnected even when IsConnected already reports false.
                    try { pipe.Disconnect(); }
                    catch (InvalidOperationException) { /* No client arrived before shutdown. */ }
                    catch (IOException) { /* The other end has gone away. */ }
                }
            }
        }
    }

    private async Task ExchangeAsync(MessageChannel channel, CancellationToken ct)
    {
        var json = ControlJson.Default;
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(5);
        handshake.CancelAfter(timeout);
        var hello = await channel.ReadAsync(json.ControlHello, 4096, timeout, handshake.Token);
        if (hello is null) { return; }
        var error = Validate(hello);
        var welcome = new ControlWelcome(Record.Protocol, Record.Instance, Record.Version, error is null ? _dispatcher.SeriesName : null, error);
        await channel.WriteAsync(welcome, json.ControlWelcome, ControlProtocol.MaxReplyBytes, handshake.Token);
        if (error is not null) { return; }

        Interlocked.Increment(ref _connected);
        Interlocked.Exchange(ref _lastConnectedAt, DateTimeOffset.UtcNow.UtcTicks);
        try
        {
            var request = await channel.ReadAsync(json.ControlRequest, ControlProtocol.MaxRequestBytes, timeout, handshake.Token);
            if (request is null) { return; }
            using var command = CancellationTokenSource.CreateLinkedTokenSource(ct);
            command.CancelAfter(ControlProtocol.CommandTimeout);
            ControlReply reply;
            try
            {
                command.Token.ThrowIfCancellationRequested();
                reply = await _dispatcher.ExecuteAsync(hello, request, command.Token);
            }
            catch (ControlException ex) { reply = new(request.Id, null, Error: new(ex.Code, ex.Message)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (OperationCanceledException)
            { reply = request.CanChange ? ControlReply.Unknown(request.Id) : new(request.Id, null, Error: new(ControlErrors.Failed, "The read timed out. Ask for less at a time.")); }
#pragma warning disable CA1031 // An unexpected failure must neither end a listener nor disclose exception text or race data.
            catch (Exception)
            { reply = request.CanChange ? ControlReply.Unknown(request.Id) : new(request.Id, null, Error: new(ControlErrors.Failed, "The application could not read this request. Check the open race.")); }
#pragma warning restore CA1031
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(timeout);
            try { await channel.WriteAsync(reply, json.ControlReply, ControlProtocol.MaxReplyBytes, write.Token); }
            catch (ControlException ex)
            {
                await channel.WriteAsync(request.CanChange ? ControlReply.Unknown(request.Id) : new(request.Id, null, Error: new(ex.Code, ex.Message)), json.ControlReply,
                    ControlProtocol.MaxReplyBytes, write.Token);
            }
        }
        finally { Interlocked.Decrement(ref _connected); }
    }

    private ControlError? Validate(ControlHello hello)
    {
        if (hello.Instance != Record.Instance) { return new(ControlErrors.NotAvailable, "This application instance has changed."); }
        if (hello.Protocol != Record.Protocol || hello.Build != Record.Version)
        { return new(ControlErrors.NotAvailable, "The versions differ. Restart the MCP server or use the CLI installed with this application."); }
        if (hello.Channel is not ("cli" or "mcp") || string.IsNullOrWhiteSpace(hello.Client) || hello.Client.Length > 128 ||
            hello.ClientVersion.Length > 64 || hello.Client.Any(char.IsControl) || hello.ClientVersion.Any(char.IsControl))
        { return new(ControlErrors.Invalid, "Invalid client details."); }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { Record.Delete(_localData); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A stale record cannot open the pipe. */ }
        try { await Task.WhenAll(_slots).ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
