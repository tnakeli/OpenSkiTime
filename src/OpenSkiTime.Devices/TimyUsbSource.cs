using System.Text;
using OpenSkiTime.Application;

namespace OpenSkiTime.Devices;

// The vendor library runs in a small isolated Windows host (.NET Framework) that forwards both original SDK byte/text
// fields, not parsed timing lines. No vendor binary is in this repository or downloaded by the application: the Windows
// installer ships ALGE's library in BundledDirectory (redistributed with ALGE's permission, docs/timing.md), and an
// operator may place another library version in SdkDirectory, which is used first.
// With retry (live capture), a missing library or a stopped host is reported and tried again until capture stops, so
// timing starts by itself once the problem is fixed. A device read does not retry.
// timyName names a Timy chosen by its serial number in status texts; it is called on the receiving thread.
public sealed class TimyUsbSource(string? deviceId = null, string? sdkDirectory = null, bool retry = false, TimeSpan? retryDelay = null,
    Func<string, string>? timyName = null) : ITimingSource, IOrderedTimingSource
{
    public bool ProvidesTimyDisplays => true;
    private volatile TimyUsbSubscription? _current;
    private readonly TimyDisplayLog _displays = TimyDisplayLog.Shared;

    /// <summary>Waits until every line the helper received before this call has been passed on (a flush through the helper's
    /// own output order). Without a connection there is nothing waiting.</summary>
    public Task DeliverReceivedAsync(CancellationToken ct)
    {
        Task barrier;
        // One decision with the interruption: a request either sees it, or holds a barrier that the interruption fails.
        lock (_barrierGate)
        {
            // An interruption not yet journalled must come first: no run change can overtake it.
            if (_interrupted) { return Task.FromException(new IOException(InterruptedMessage)); }
            barrier = _current is { } current ? current.RequestBarrier() : Task.CompletedTask;
        }
        return barrier.WaitAsync(ct);
    }

    private readonly object _barrierGate = new();

    private const string InterruptedMessage = "Timy USB input was interrupted; the interruption is recorded in the run being timed first. Check the source and try again.";
    // From an interruption until its record has been passed on.
    private bool _interrupted;
    private readonly TimyUsbHubs? _hubs;
    private readonly TimeSpan? _flushTimeout;
    private readonly Func<string, string>? _describe;

    // Tests replace the host process; a shared host otherwise serves every Timy USB source of the application.
    internal TimyUsbSource(TimyUsbHubs hubs, string? deviceId, string sdkDirectory, bool retry = false, TimeSpan? retryDelay = null,
        TimeSpan? flushTimeout = null, Func<string, string>? describe = null, TimyDisplayLog? displayLog = null)
        : this(deviceId, sdkDirectory, retry, retryDelay)
    { _displays = displayLog ?? TimyDisplayLog.Shared; _hubs = hubs; _flushTimeout = flushTimeout; _describe = describe ?? TimyUsbIds.FallbackLabel; }

    // Status names a Timy as the Settings list does ("Timy3 - 567890", or "Timy3 · port 13, hub 2" by its USB port). The
    // journal keeps the identity it was chosen by, or its instance ID for automatic selection.
    private string Describe(string id) => (_describe ?? (timyName is not null && TimyUsbIdentity.IsSerial(id) ? timyName : SystemTimingDeviceCatalog.TimyLabel))(id);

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
                lock (_barrierGate) { _interrupted = false; }
                await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task ReceiveOnceAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) { throw new IOException("Timy USB requires 64-bit Windows. Use the MT1 serial adapter on other platforms."); }
        TimyUsbSubscription subscription;
        try { subscription = await (_hubs ?? TimyUsbHubs.Default).JoinAsync(() => ResolveLibraryFolder(sdkDirectory), deviceId ?? "", ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } // stopped while a previous host was exiting
        await using var joined = subscription;
        lock (_barrierGate) { _current = subscription; }
        try { await ReceiveLinesAsync(subscription, receive, status, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Every line already here has been passed on. A run change waiting for them must not complete as if the input
            // were whole: it fails, and the interruption is recorded first.
            lock (_barrierGate) { _interrupted = true; _current = null; }
            subscription.ReleaseBarriers(new IOException(InterruptedMessage, ex));
            throw;
        }
        finally { lock (_barrierGate) { _current = null; } subscription.ReleaseBarriers(); }
    }

    // The operator's own library comes first, then the one the installer ships; in each folder the host loads the first
    // library present, in this order.
    // The library is resolved and checked only when a helper starts: a source joining a running helper uses its library.
    private static string ResolveLibraryFolder(string? sdkDirectory)
    {
        var folders = sdkDirectory is null ? new[] { SdkDirectory, BundledDirectory } : [sdkDirectory];
        var library = folders.SelectMany(folder => s_libraries.Select(x => Path.Combine(folder, x))).FirstOrDefault(File.Exists)
            ?? throw new IOException($"ALGE's USB library is missing. Reinstall OpenSkiTime, or copy AlgeTimyUsb.dll to {folders[0]} (see the installation guide).");
        if (IsBlockedDownload(library))
        {
            throw new IOException($"Windows blocks {Path.GetFileName(library)} because it came from the internet. "
                + "Open the file's Properties in the USB library folder and select Unblock (see the installation guide).");
        }
        return Path.GetDirectoryName(library)!;
    }

    // A serial number choice no Timy has: the subscription only hears which Timys report which number.
    private const string NoTimy = @"SN\NONE\-";

    /// <summary>What the Timys in these USB ports report about themselves, by instance ID; a Timy that does not answer, or that
    /// the library cannot open, is left out. Uses the running helper when there is one, so it never disturbs a capture.</summary>
    internal static async Task<IReadOnlyDictionary<string, TimyReport>> ReadTimysAsync(IReadOnlyCollection<string> ids, TimeSpan timeout, CancellationToken ct,
        TimyUsbHubs? hubs = null, string? sdkDirectory = null)
    {
        var answers = new Dictionary<string, TimyReport>(StringComparer.OrdinalIgnoreCase);
        // Complete: it did not answer, or has also been asked for the details that follow its serial number.
        var complete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await using var subscription = await (hubs ?? TimyUsbHubs.Default).JoinAsync(() => ResolveLibraryFolder(sdkDirectory), NoTimy, limit.Token);
            while (!ids.All(complete.Contains) && await subscription.Lines.WaitToReadAsync(limit.Token))
            {
                while (subscription.Lines.TryRead(out var line))
                {
                    if (line is { Kind: "C", Serial: { } serial })
                    {
                        if (serial.Length == 0) { complete.Add(line.Id); } else { complete.Remove(line.Id); answers[line.Id] = new(serial); }
                    }
                    else if (line.Kind == "I" && answers.TryGetValue(line.Id, out var answer) && line.Text.Split('\t') is [var number, var firmware])
                    { answers[line.Id] = answer with { PrintedNumber = TimyUsbIdentity.PrintedNumber(number), Firmware = firmware.Trim() }; complete.Add(line.Id); }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return answers;
    }

    // Only the exact SDK envelope of a single, complete time-of-day display.
    // The SDK sometimes damages Data. Any disagreement, framing noise, extra
    // JSON, unknown precision or second record belongs in the raw journal.
    internal static TimeOnly? DisplayTime(byte[] envelope)
    {
        if (envelope.Length is < 60 or > 90) { return null; }
        var original = Encoding.ASCII.GetString(envelope);
        const string prefix = "{\"sdkBytes\":\"";
        if (!original.StartsWith(prefix, StringComparison.Ordinal)) { return null; }
        var end = original.IndexOf('"', prefix.Length);
        Span<byte> data = stackalloc byte[16];
        if (end < 0 || !Convert.TryFromBase64Chars(original.AsSpan(prefix.Length, end - prefix.Length), data, out var length)
            || length < 13) { return null; }
        var encoded = Convert.ToBase64String(data[..length]);
        if (original != prefix + encoded + "\",\"sdkTextUtf8\":\"" + encoded + "\"}") { return null; }
        var line = Encoding.ASCII.GetString(data[..length]).TrimEnd(' ');
        if (!line.EndsWith("  \r", StringComparison.Ordinal)) { return null; }
        var valueText = line.AsSpan(0, line.Length - 1).Trim(' ');
        return valueText.Length == 10 && TimeOnly.TryParseExact(valueText, "HH:mm:ss.f",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var value) ? value : null;
    }

    private async Task ReceiveLinesAsync(TimyUsbSubscription subscription, Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        // The stop is requested the moment capture stops, not when this loop next looks: input after it belongs to no capture.
        using var stopping = ct.Register(() => subscription.RequestStop(_flushTimeout ?? TimeSpan.FromSeconds(8)));
        var selection = new TimyUsbSelection(deviceId ?? "");
        var logId = Guid.Empty;
        var insideLine = false;
        var joinedMidLine = false; // this stream began inside a line of the Timy (a later connection to a shared helper)
        var joinedLineEnded = false; // and that line has ended since
        // Every line before the end is delivered, also while storage is slow; nothing here is cancelled.
        while (await subscription.Lines.WaitToReadAsync(CancellationToken.None))
        {
            while (subscription.Lines.TryRead(out var line))
            {
                if (subscription.IsStopAnswer(line)) { return; }
                if (subscription.PassBarrier(line)) { continue; } // every line before it has been passed on
                switch (line.Kind)
                {
                    case "T" when selection.Accepts(line.Id):
                        var bytes = Convert.FromBase64String(line.Text);
                        var display = joinedMidLine || insideLine ? null : DisplayTime(bytes);
                        if (display is { } time) { _displays.Record(line.ReceivedAt, time, logId); }
                        insideLine = display is null && (TimyUsbIds.EndsInsideLine(line.Text) ?? insideLine);
                        await receive(new(joinedMidLine ? AlgeDecoderFactory.TimySdkJoinedMidLine : "alge-timy-sdk/v1", _source,
                            _stream.ToString(System.Globalization.CultureInfo.InvariantCulture), bytes, line.ReceivedAt)
                            { Monotonic = line.Monotonic, TimyDisplay = display });
                        // The joined decoding covers the rest of the line begun before the join and nothing after: once
                        // input has ended a line and stops at a line end, the stream goes on as plain SDK input. A new
                        // decoder for it (after a run change, which waits for a line end) then starts at a line end.
                        if (joinedMidLine)
                        {
                            joinedLineEnded |= TimyUsbIds.EndsLine(line.Text);
                            if (joinedLineEnded && TimyUsbIds.EndsInsideLine(line.Text) == false) { joinedMidLine = false; }
                        }
                        break;
                    case "J" when selection.Accepts(line.Id): joinedMidLine = true; joinedLineEnded = false; break;
                    case "S" when line.Id.Length == 0: status(line.Text); break;
                    case "C":
                        if (selection.Accepts(line.Id)) { break; } // replayed to a later subscriber, already counted
                        if (selection.Connect(line.Id, line.Serial))
                        {
                            logId = Guid.NewGuid();
                            _stream++; joinedMidLine = false; insideLine = false; _source = "Timy:" + (selection.IsSerialChoice ? selection.RequestedId : line.Id);
                            status("Connected · " + Describe(selection.IsSerialChoice ? selection.RequestedId : line.Id));
                            if (line.Incomplete)
                            {
                                await receive(new("transport-status", _source, "identification",
                                    Encoding.UTF8.GetBytes("The Timy reported its serial number late; its earliest input is missing. Recover impulses from device memory/backup."), line.ReceivedAt));
                            }
                        }
                        else if (selection.SelectedId.Length == 0) { status(Waiting(selection, line)); }
                        else if (selection.IsSameSerial(line.Id, line.Serial))
                        {
                            status("Connected · " + Describe(selection.RequestedId) + " · WARNING: another connected Timy reports the same number. Choose each by its USB port in Settings → Timing.");
                        }
                        break;
                    case "N" when selection.Accepts(line.Id) && line.Text.Length != 0 && TimyUsbSelection.IsInstanceId(line.Id):
                        status("Connected · " + Describe(TimyUsbIdentity.ForSerial(line.Id, line.Text)));
                        break;
                    case "I" when selection.Accepts(line.Id) && TimyUsbIdentity.PrintedNumber(line.Text.Split('\t')[0]) is { Length: > 0 } number:
                        status("Connected · " + TimyUsbIdentity.Name(TimyUsbIdentity.ForSerial(line.Id, number), number));
                        break;
                    case "D" when selection.Disconnect(line.Id):
                        status("Timy disconnected · reconnect USB to resume");
                        await receive(new("transport-status", _source, "disconnect",
                            Encoding.UTF8.GetBytes("Timy USB disconnected. Recover impulses from device memory/backup; review clock continuity."), line.ReceivedAt));
                        break;
                    case "E": throw new IOException(line.Text);
                }
            }
        }
        // The lines ended before the host answered the stop: it ended, or did not answer in time.
        if (subscription.IsStopConfirmed) { return; }
        if (subscription.IsStopping)
        {
            await receive(new("transport-status", _source, "shutdown",
                Encoding.UTF8.GetBytes("USB helper did not confirm the last input. Check device memory/backup for missing impulses.")));
            return;
        }
        throw new IOException("Timy USB host stopped. Check the ALGE driver, USB library and Windows application-control notification.");
    }

    private string Waiting(TimyUsbSelection selection, TimyHostLine line)
    {
        var detected = line.Id;
        if (selection.IsAutomatic) { return Describe(detected) + " detected; waiting for the next connected Timy."; }
        // A library without Windows instance IDs numbers its connections; no chosen Timy can match that.
        if (!TimyUsbSelection.IsInstanceId(detected))
        { return "This ALGE USB library does not report USB ports, so a chosen Timy cannot be found. Use Automatic in Settings → Timing, or install the current library."; }
        // A choice saved by an earlier OpenSkiTime (a connection number) is no USB port.
        if (selection.IsLegacyChoice)
        { return "The Timy saved for this role is an old connection number. Choose the Timy again in Settings → Timing."; }
        if (selection.IsSerialChoice)
        {
            return string.IsNullOrEmpty(line.Serial)
                ? Describe(detected) + " did not report its serial number; waiting for " + Describe(selection.RequestedId)
                    + ". Open PC Timer on the Timy or reconnect its cable, or choose it by its USB port in Settings → Timing."
                : Describe(TimyUsbIdentity.ForSerial(detected, line.Serial)) + " detected; waiting for " + Describe(selection.RequestedId) + ".";
        }
        return Describe(detected) + " detected; waiting for " + Describe(selection.RequestedId)
            + ". Choose the Timy in Settings → Timing if it moved to another USB port.";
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
