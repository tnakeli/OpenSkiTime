using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using OpenSkiTime.AiControl;

namespace OpenSkiTime.Cli;

/// <summary>Every request discovers and verifies its target. The CLI has no access to event file storage.</summary>
public sealed class ControlClient(string localData, string channel, string client, string clientVersion)
{
    public IReadOnlyList<InstanceRecord> Instances()
    {
        try { return InstanceRecord.ReadAll(localData).Where(CouldBeRunning).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.NotAvailable, "Cannot read the local application directory.", ex); }
    }

    private static bool CouldBeRunning(InstanceRecord record)
    {
        try
        {
            using var process = Process.GetProcessById(record.ProcessId);
            // Process start times on Linux are calculated from boot time. The handshake checks the exact instance.
            return !process.HasExited && (process.StartTime.ToUniversalTime() - record.StartedAt.UtcDateTime).Duration() < TimeSpan.FromSeconds(1);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; } // Cannot rule out another instance.
    }

    private InstanceRecord Target(Guid? instance)
    {
        var records = Instances();
        // Never silently switch to another application when the intended instance is busy, updating or closing.
        if (instance is null && records.Count > 1)
        {
            // Giving an assistant every ID here encouraged it to open each race to decide which one to use.
            if (channel == "mcp")
            {
                throw new ControlException(ControlErrors.Invalid,
                    "Several windows are open. Ask the operator for the Instance ID in Settings → AI control in the intended window before reading any race.");
            }
            throw new ControlException(ControlErrors.Invalid, "Several applications are open. Choose an instance: " + string.Join(", ", records.Select(x => x.Instance)));
        }
        return records.FirstOrDefault(x => instance is null || instance == x.Instance) ??
            throw new ControlException(ControlErrors.NotAvailable, "Open OpenSkiTime and turn on AI control in Settings. Check the instance ID if supplied.");
    }

    [SupportedOSPlatform("windows")]
    internal static void VerifyWindowsOwner(PipeSecurity security)
    {
        // ControlHost sets the pipe owner to the user's SID. On Windows .NET's CurrentUserOnly
        // compares against the token's default owner, which can be a group on elevated accounts.
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } user || !user.Equals(security.GetOwner(typeof(SecurityIdentifier))))
        { throw new ControlException(ControlErrors.NotAvailable, "The control pipe does not belong to this Windows user."); }
    }

    public async Task<ControlReply> SendAsync(Guid? instance, ControlRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = Target(instance);
        var options = PipeOptions.Asynchronous;
        if (!OperatingSystem.IsWindows()) { options |= PipeOptions.CurrentUserOnly; }
        using var pipe = new NamedPipeClientStream(".", target.Pipe, PipeDirection.InOut, options, TokenImpersonationLevel.Identification);
        var json = ControlJson.Default;
        var messages = new MessageChannel(pipe);
        var timeout = TimeSpan.FromSeconds(5);
        var sendingChange = false;
        var sent = false;
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(timeout);
            await pipe.ConnectAsync(connect.Token);
            // Check the connected handle before disclosing even the client greeting.
            if (OperatingSystem.IsWindows()) { VerifyWindowsOwner(pipe.GetAccessControl()); }
            var hello = new ControlHello(ControlProtocol.Version, target.Instance, ControlProtocol.Build, channel, client, clientVersion);
            await messages.WriteAsync(hello, json.ControlHello, 4096, connect.Token);
            var welcome = await messages.ReadAsync(json.ControlWelcome, ControlProtocol.MaxReplyBytes, timeout, connect.Token);
            if (welcome?.Error is { } error) { throw new ControlException(error.Code, error.Message); }
            if (welcome is null || welcome.Instance != target.Instance || welcome.Protocol != hello.Protocol || welcome.Version != hello.Build)
            { throw new ControlException(ControlErrors.NotAvailable, "The application instance or version changed. Check the instance and restart the client."); }

            using var command = CancellationTokenSource.CreateLinkedTokenSource(ct);
            command.CancelAfter(ControlProtocol.CommandTimeout + timeout);
            sendingChange = request.CanChange;
            await messages.WriteAsync(request, json.ControlRequest, ControlProtocol.MaxRequestBytes, command.Token);
            sent = true;
            var reply = await messages.ReadAsync(json.ControlReply, ControlProtocol.MaxReplyBytes, timeout, command.Token);
            if (reply is null || reply.Id != request.Id || (reply.Result is null) == (reply.Error is null))
            { throw new ControlException(ControlErrors.Failed, "No matching response from the application."); }
            return reply;
        }
        catch (Exception ex) when (sendingChange && (ex is IOException or OperationCanceledException or TimeoutException
            or UnauthorizedAccessException || sent && ex is ControlException))
        { return ControlReply.Unknown(request.Id); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        { throw new ControlException(ControlErrors.NotAvailable, "Timed out waiting for OpenSkiTime.", ex); }
        catch (UnauthorizedAccessException ex)
        { throw new ControlException(ControlErrors.NotAvailable, "Access denied. Run the client and OpenSkiTime as the same user.", ex); }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        { throw new ControlException(ControlErrors.NotAvailable, $"Connection lost (0x{ex.HResult:X8}). Check AI control in OpenSkiTime.", ex); }
    }
}
