using System.Text;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using OpenSkiTime.TimyUsbHost;
using Xunit;

namespace OpenSkiTime.Tests;

[Collection("Default Timy USB hub")]
public sealed class TimyUsbContractTests
{
    [Fact]
    public void AutomaticSelectionResumesWithNewSdkIdOnlyAfterSelectedDeviceDisconnects()
    {
        var selection = new TimyUsbSelection("");
        Assert.True(selection.Connect("1"));
        Assert.False(selection.Connect("2"));
        Assert.False(selection.Disconnect("2"));
        Assert.True(selection.Accepts("1"));
        Assert.False(selection.Accepts("2"));
        Assert.True(selection.Disconnect("1"));
        Assert.False(selection.Accepts("1"));
        Assert.True(selection.Connect("3"));
        Assert.True(selection.Accepts("3"));
        Assert.False(selection.Accepts("1"));
        Assert.False(selection.Accepts("2"));
    }

    [Fact]
    public void ExplicitSelectionNeverSilentlySwitchesToAnotherSdkId()
    {
        const string two = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&2";
        const string three = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&3";
        var selection = new TimyUsbSelection(two);
        Assert.False(selection.Connect(@"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1"));
        Assert.True(selection.Connect(two));
        Assert.True(selection.Disconnect(two));
        Assert.False(selection.Connect(three));
        Assert.False(selection.Accepts(three));
        Assert.False(selection.Accepts(two));
        Assert.True(selection.Connect(two));
        Assert.True(selection.Accepts(two));
        // A connection number (an older library or an earlier saved choice) names no device and never connects.
        var legacy = new TimyUsbSelection("2");
        Assert.True(legacy.IsLegacyChoice);
        Assert.False(legacy.Connect("2"));
        Assert.False(legacy.Accepts("2"));
    }

    [Fact]
    public async Task LiveCaptureReportsAMissingLibraryOnceAndKeepsTrying()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Timy USB requires Windows.");
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-no-timy-library", Guid.NewGuid().ToString("N"));
        var packets = new List<TransportPacket>();
        var statuses = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var source = new TimyUsbSource(sdkDirectory: folder, retry: true, retryDelay: TimeSpan.FromMilliseconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReceiveAsync(x => { packets.Add(x); return ValueTask.CompletedTask; },
            x => { Assert.Contains("AlgeTimyUsb.dll", x, StringComparison.Ordinal); if (++statuses == 3) { stop.Cancel(); } }, stop.Token));
        Assert.Equal(3, statuses);
        var notice = Assert.Single(packets);
        Assert.Equal("transport-status", notice.Protocol);
        // An operator-triggered device read reports the problem instead of waiting for it to be fixed.
        await Assert.ThrowsAsync<IOException>(() => new TimyUsbSource(sdkDirectory: folder).ReceiveAsync(_ => ValueTask.CompletedTask, _ => { }, CancellationToken.None));
    }

    [Fact]
    public async Task ALibraryWindowsMarkedAsDownloadedIsReportedWithTheUnblockStep()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Timy USB requires Windows.");
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-blocked-timy-library", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // A placeholder, not ALGE's library; the zone stream is what File Explorer writes when extracting a downloaded ZIP.
            var library = Path.Combine(folder, "AlgeTimyUsb.dll");
            await File.WriteAllTextAsync(library, "placeholder", TestContext.Current.CancellationToken);
            var zone = library + ":Zone.Identifier";
            await File.WriteAllTextAsync(zone, "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.invalid/\r\n",TestContext.Current.CancellationToken);
            var packets = new List<TransportPacket>();
            var statuses = new List<string>();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var source = new TimyUsbSource(sdkDirectory: folder, retry: true, retryDelay: TimeSpan.FromMilliseconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReceiveAsync(x => { packets.Add(x); return ValueTask.CompletedTask; },
                x => { statuses.Add(x); if (statuses.Count == 2) { stop.Cancel(); } }, stop.Token));
            Assert.All(statuses, x => Assert.Contains("Windows blocks AlgeTimyUsb.dll", x, StringComparison.Ordinal));
            Assert.Contains("Unblock", Encoding.UTF8.GetString(Assert.Single(packets).Bytes), StringComparison.Ordinal);
            // The application reports the mark and never removes it.
            Assert.True(File.Exists(zone));

            // Unblocked (or a local zone), the library is handed to the host; whatever the placeholder then does, it is not reported as blocked.
            File.Delete(zone);
            var unblocked = await Assert.ThrowsAnyAsync<Exception>(() => new TimyUsbSource(sdkDirectory: folder).ReceiveAsync(_ => ValueTask.CompletedTask, _ => { }, CancellationToken.None));
            Assert.DoesNotContain("Unblock", unblocked.Message, StringComparison.Ordinal);
            // The .NET Framework host loads Local Machine, Local Intranet and Trusted zone libraries; Restricted is refused like Internet.
            foreach (var (zoneId, blocked) in new[] { (0, false), (1, false), (2, false), (4, true) })
            {
                await File.WriteAllTextAsync(zone, $"[ZoneTransfer]\r\nZoneId={zoneId}\r\n", TestContext.Current.CancellationToken);
                var result = await Assert.ThrowsAnyAsync<Exception>(() => new TimyUsbSource(sdkDirectory: folder).ReceiveAsync(_ => ValueTask.CompletedTask, _ => { }, CancellationToken.None));
                Assert.Equal(blocked, result.Message.Contains("Unblock", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // Synthetic SDK contract, not vendor binaries or a personal timing trace.
    public sealed class Device
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1051:Do not declare visible instance fields",
            Justification = "Regression fixture must match ALGE's public-field SDK contract.")]
        public int Id = 1;
    }
    public sealed class Received
    {
        public Device Device { get; } = new();
        public byte[] Data { get; init; } = [16, 0, 0, 0];
        public string Text { get; init; } = "";
    }

    [Fact]
    public void NativeSdkPublicIdFieldAndBothUnmodifiedInputFieldsAreCaptured()
    {
        var e = new Received { Text = " 0001 C0 12:00:00.1234\r  \0" };
        Assert.Equal("1", TimySdkEvent.DeviceId(e));
        using var json = JsonDocument.Parse(TimySdkEvent.Capture(e));
        Assert.Equal(e.Data, Convert.FromBase64String(json.RootElement.GetProperty("sdkBytes").GetString()!));
        Assert.Equal(e.Text, Encoding.UTF8.GetString(Convert.FromBase64String(json.RootElement.GetProperty("sdkTextUtf8").GetString()!)));
    }

    [Fact]
    public void UsbChunksDecodeLosslesslyDespiteBrokenSdkByteArrayAndPadding()
    {
        var session = TimingRulesTests.Session(TimingRulesTests.List());
        var decoder = new AlgeDecoderFactory().Create(session, "alge-timy-sdk/v1", "Timy:1", "1");
        Assert.Empty(decoder.Feed(Packet(session, 1, " 0001 C0 12:00:")));
        var impulse = Assert.Single(decoder.Feed(Packet(session, 2, "00.1234 00\r    ")));
        Assert.Equal(ObservationKind.Impulse, impulse.Kind);
        Assert.Equal(4, impulse.Precision);
        Assert.Equal(1, impulse.PacketSequence);
        Assert.Equal("12:00:00.1234000", TimingTime.FormatTimeOfDay(impulse.DeviceTicks));
        Assert.Null(impulse.SuggestedBib);
        var clock = Assert.Single(decoder.Feed(Packet(session, 3, "12:00:01.0  \r   ")));
        Assert.Equal(ObservationKind.Information, clock.Kind);
        Assert.Empty(decoder.Complete()); // USB transport padding is not a truncated timing impulse.
    }

    [Fact]
    public void InvalidSdkInputIsReviewableAndCannotSpliceTwoPartialImpulses()
    {
        var session = TimingRulesTests.Session(TimingRulesTests.List());
        var decoder = new AlgeTimySdkDecoder(session, "Timy:1", "1");
        Assert.Empty(decoder.Feed(Packet(session, 1, " 0001 C0 12:00:00.")));
        Assert.All(decoder.Feed(Packet(session, 2, "invalid \uFFFD")), x => Assert.Equal(ObservationKind.Invalid, x.Kind));
        Assert.Equal(ObservationKind.Invalid, Assert.Single(decoder.Feed(Packet(session, 3, "1234 00\r"))).Kind);
        Assert.Empty(decoder.Complete());
    }

    private static RawTimingPacket Packet(CaptureSession session, long sequence, string text) =>
        new(session.Id, sequence, TimingRulesTests.At, "alge-timy-sdk/v1", "Timy:1", "1",
            TimySdkEvent.Capture(new Received { Text = text }));

    [Fact]
    public async Task KeyboardStartIntermediateAndFinishCaptureCalculateAndReopenWithoutManualApproval()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-keyboard-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "synthetic.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var list = await TimingStorageTests.SeedAsync(workspace, file, 2, 1);
            var timing = workspace.Timing!;
            await timing.SelectRunAsync(list.Id);
            await timing.FollowStartOrderAsync(true);
            var source = new KeyboardUsbSource();
            await timing.StartAsync(source, new("Timy 2/3 · USB", "Synthetic", TimingRulesTests.Date)
                { IntermediateChannels = [2] }, "Synthetic operator");
            await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Complete);
            Assert.Equal(new long?[] { 502, 798 }, timing.Snapshot!.Results.Select(x => x.Hundredths));
            Assert.Equal(201, timing.Snapshot.Results[0].Splits[0].Hundredths);
            Assert.All(timing.Snapshot.Observations, x => { Assert.True(x.Observation.Manual); Assert.Equal(2, x.Observation.Precision); });
            Assert.All(timing.Snapshot.Audit, x => Assert.Equal(DecisionKind.Assignment, x.After.Kind));
            await timing.StopAsync();
            var stored = await workspace.ReadTimingAsync(list.Id);
            Assert.Equal(source.Frames.Select(Convert.ToHexString), stored.Packets.OrderBy(x => x.Sequence).Select(x => Convert.ToHexString(x.Bytes)));
            await workspace.CloseAsync(); await workspace.OpenAsync(file);
            await workspace.Timing!.SelectRunAsync(list.Id);
            Assert.Equal(new long?[] { 502, 798 }, workspace.Timing.Snapshot!.Results.Select(x => x.Hundredths));
            Assert.True(workspace.Timing.Snapshot.Complete);
        }
        finally
        {
            if (Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "openskitime-keyboard-tests") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { Directory.Delete(root, true); }
        }
    }

    private sealed class KeyboardUsbSource : ITimingSource
    {
        public byte[][] Frames { get; } = new[]
        {
            "13:15:00.0\r    0101 C0M 13:15:",
            "00.98   00\r    0102 C2M 13:15:02.99   00\r   ",
            " 0103 C1M 13:15:06.00   00\r    0104 C0M 13:15:10.01   00\r",
            "    0105 C1M 13:15:17.99   00\r   "
        }.Select(text => TimySdkEvent.Capture(new Received { Text = text })).ToArray();

        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            status("Synthetic Timy keyboard input");
            foreach (var bytes in Frames) { await receive(new("alge-timy-sdk/v1", "Timy:Synthetic", "1", bytes)); }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
