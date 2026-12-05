using System.Diagnostics;
using System.Text;
using OpenSkiTime.Application;

namespace OpenSkiTime.Devices;

// The vendor library runs in a small isolated Windows host (.NET Framework) that forwards both original SDK byte/text
// fields, not parsed timing lines. No vendor binary is in this repository or downloaded by the application: the Windows
// installer ships ALGE's library in BundledDirectory (redistributed with ALGE's permission, docs/timing.md), and an
// operator may place another library version in SdkDirectory, which is used first.
// With retry (live capture), a missing library or a stopped host is reported and tried again until capture stops, so
// timing starts by itself once the problem is fixed. A device read does not retry.
public sealed class TimyUsbSource(string? deviceId = null, string? sdkDirectory = null, bool retry = false, TimeSpan? retryDelay = null) : ITimingSource
{
    // ALGE's current library (2026.10.1) and the mixed-mode x64 library it replaced.
    private static readonly string[] s_libraries = ["AlgeTimyUsb.dll", "AlgeTimyUsb.x64.dll"];
    private int _stream;
    private string _source = "Timy USB";
    public static string SdkDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime", "timy-usb");
    /// <summary>ALGE's library and driver setup as shipped by the Windows installer, beside the application.</summary>
    public static string BundledDirectory => Path.Combine(AppContext.BaseDirectory, "alge");

    public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receive); ArgumentNullException.ThrowIfNull(status);
        var reported = "";
        while (true)
        {
            // Receiving again ends the reported problem, so the next interruption is journalled even if it is the same one.
            try { await ReceiveOnceAsync(packet => { reported = ""; return receive(packet); }, status, ct); return; }
            catch (Exception ex) when (retry && !ct.IsCancellationRequested && ex is IOException or System.ComponentModel.Win32Exception)
            {
                status("Not receiving · " + ex.Message + " Retrying…");
                // One notice per problem: the journal must not fill up while the operator fixes it. It names the device that
                // was receiving, so a line it left unfinished ends here and cannot hold up a run change.
                if (reported != ex.Message)
                {
                    reported = ex.Message;
                    await receive(new("transport-status", _source, "failure", Encoding.UTF8.GetBytes("Timy USB is not receiving. " + ex.Message)));
                }
                await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task ReceiveOnceAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) { throw new IOException("Timy USB requires 64-bit Windows. Use the MT1 serial adapter on other platforms."); }
        // The operator's own library comes first, then the one the installer ships; in each folder the host loads the first
        // library present, in this order.
        var folders = sdkDirectory is null ? new[] { SdkDirectory, BundledDirectory } : [sdkDirectory];
        var library = folders.SelectMany(folder => s_libraries.Select(x => Path.Combine(folder, x))).FirstOrDefault(File.Exists)
            ?? throw new IOException($"ALGE's USB library is missing. Reinstall OpenSkiTime, or copy AlgeTimyUsb.dll to {folders[0]} (see the installation guide).");
        var folder = Path.GetDirectoryName(library)!;
        if (IsBlockedDownload(library))
        {
            throw new IOException($"Windows blocks {Path.GetFileName(library)} because it came from the internet. "
                + "Open the file's Properties in the USB library folder and select Unblock (see the installation guide).");
        }
        var host = Path.Combine(AppContext.BaseDirectory, "TimyUsbHost.exe");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = folder
        };
        foreach (var argument in new[] { folder, deviceId ?? "" })
        { start.ArgumentList.Add(argument); }
        using var process = Process.Start(start) ?? throw new IOException("The Timy USB host could not start.");
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var watchdogDone = new CancellationTokenSource();
        var forcedStop = false;
        var watchdog = Task.Run(async () =>
        {
            try
            {
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = ct.Register(() => stopped.TrySetResult());
                await stopped.Task.WaitAsync(watchdogDone.Token);
                await Task.Delay(TimeSpan.FromSeconds(10), watchdogDone.Token);
                if (!process.HasExited) { forcedStop = true; process.Kill(entireProcessTree: true); }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
        using var stop = ct.Register(() =>
        {
            try { if (!process.HasExited) { process.StandardInput.WriteLine("STOP"); process.StandardInput.Flush(); } }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        });
        try
        {
            // STOP asks the helper to finish; keep reading already delivered byte events until EOF.
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                var parts = line.Split('\t', 3);
                if (parts.Length != 3) { continue; }
                if (parts[0] == "T")
                { await receive(new("alge-timy-sdk/v1", "Timy:" + parts[1], _stream.ToString(System.Globalization.CultureInfo.InvariantCulture), Convert.FromBase64String(parts[2]))); }
                else if (parts[0] == "S") { status(parts[2]); }
                else if (parts[0] == "C") { _stream++; _source = "Timy:" + parts[1]; status("Connected · Timy " + parts[1]); }
                else if (parts[0] == "D")
                {
                    status("Timy disconnected · reconnect USB to resume");
                    await receive(new("transport-status", "Timy:" + parts[1], "disconnect", Encoding.UTF8.GetBytes("Timy USB disconnected. Recover impulses from device memory/backup; review clock continuity.")));
                }
                else if (parts[0] == "E") { throw new IOException(parts[2]); }
            }
            if (forcedStop)
            { await receive(new("transport-status", "Timy", "shutdown", Encoding.UTF8.GetBytes("USB helper did not stop cleanly. Check device memory/backup for missing impulses."))); }
            if (!ct.IsCancellationRequested)
            {
                await process.WaitForExitAsync(ct);
                _ = await stderr; // Never put a full native exception / arbitrary device content into diagnostics.
                throw new IOException("Timy USB host stopped. Check the ALGE driver, USB library and Windows application-control notification.");
            }
        }
        finally
        {
            watchdogDone.Cancel();
            await watchdog;
            if (!process.HasExited)
            {
                try { process.StandardInput.WriteLine("STOP"); process.StandardInput.Flush(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) { process.Kill(entireProcessTree: true); }
            }
            _ = await stderr;
        }
    }

    // File Explorer passes a downloaded ZIP's zone mark to the files extracted from it. The .NET Framework host refuses to
    // load a library from the Internet (3) or Restricted (4) zone (FileLoadException); Local Intranet (1) and Trusted (2)
    // load, so they are not reported. Removing the mark is the operator's decision, so it is reported, never removed. A
    // file system without the zone stream cannot carry the mark.
    private static bool IsBlockedDownload(string library)
    {
        try
        {
            return File.ReadLines(library + ":Zone.Identifier")
                .Select(x => x.Trim())
                .Any(x => x.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(x.AsSpan("ZoneId=".Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var zone)
                    && zone >= 3);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
