using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.TimyUsbHost;
using Xunit;

namespace OpenSkiTime.Tests;

// ALGE's library opens every connected Timy, so one host process serves all Timy USB sources of the application. These
// tests replace the host process with a scripted one; IDs are synthetic Windows instance IDs.
public sealed class TimyUsbHubTests : IDisposable
{
    private const string TimyA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&11";
    private const string TimyB = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&13";
    private readonly string _library = Path.Combine(Path.GetTempPath(), "openskitime-timy-hub", Guid.NewGuid().ToString("N"));
    private readonly List<FakeHost> _hosts = [];

    public TimyUsbHubTests()
    {
        Directory.CreateDirectory(_library);
        // A placeholder, not ALGE's library: the scripted host never loads it.
        File.WriteAllText(Path.Combine(_library, "AlgeTimyUsb.dll"), "placeholder");
    }

    public void Dispose() => Directory.Delete(_library, recursive: true);

    private TimyUsbHubs Hubs(Func<FakeHost, Task>? stop = null) => new(_ => { var host = new FakeHost(stop); lock (_hosts) { _hosts.Add(host); } return host; });

    [Fact]
    public async Task PrimaryAndBClockOnTwoTimysShareOneHostAndReceiveOnlyTheirOwnTimy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        // Status names a Timy as the Settings list does.
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library,
            describe: id => id == TimyA ? "Timy · port 11, hub 2" : TimyUsbIds.FallbackLabel(id)));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB.ToLowerInvariant(), _library)); // Windows IDs are case-insensitive
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyB, "Connected"); host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r")); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1236 00\r"));
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 2); await b.UntilAsync(() => b.Texts.Count == 1);
        await a.StopAsync(); await b.StopAsync();

        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", " 0002 C1 10:00:31.0000 00\r"], a.Texts);
        Assert.Equal([" 0001 C0 10:00:00.1236 00\r"], b.Texts);
        Assert.All(a.Packets, x => Assert.Equal("Timy:" + TimyA, x.Source));
        Assert.All(b.Packets, x => Assert.Equal("Timy:" + TimyB, x.Source));
        Assert.Contains("Connected · Timy · port 11, hub 2", a.Statuses);
        Assert.Contains(a.Statuses, x => x.StartsWith("Timy SYNTHETIC&0&13 detected; waiting for Timy · port 11, hub 2", StringComparison.Ordinal));
        await EventuallyAsync(() => host.Stopped); // after the last source left
        Assert.Single(_hosts);
    }

    [Fact]
    public async Task ASourceJoiningLaterSeesTheTimysAlreadyConnected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await b.UntilAsync(() => b.Statuses.Contains("Connected · Timy SYNTHETIC&0&13"));
        host.Emit("T", TimyB, Chunk(" 0001 C1 10:00:01.0000 00\r"));
        await b.UntilAsync(() => b.Texts.Count == 1);
        await b.StopAsync();
        Assert.False(host.Stopped); // primary timing still receives
        host.Emit("T", TimyA, Chunk(" 0002 C0 10:00:02.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1);
        await a.StopAsync();
        await EventuallyAsync(() => host.Stopped);
        Assert.DoesNotContain(a.Packets, x => x.Source != "Timy:" + TimyA);
    }

    [Fact]
    public async Task StoppingDeliversEverythingTheHostReceivedBeforeTheStop()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        // Input still on its way when capture stops is written before the host answers the flush.
        host.BeforeFlush = () => host.Emit("T", TimyA, Chunk(" 0003 C1 10:00:05.0000 00\r"));
        await a.StopAsync();
        Assert.Equal([" 0003 C1 10:00:05.0000 00\r"], a.Texts);
        Assert.DoesNotContain(a.Packets, x => x.Protocol == "transport-status");
    }

    [Fact]
    public async Task AHostThatDoesNotConfirmTheLastInputLeavesANoticeForReview()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library, flushTimeout: TimeSpan.FromMilliseconds(50)));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.AnswerFlush = false;
        host.Emit("C", TimyA, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        await a.StopAsync();
        var notice = Assert.Single(a.Packets, x => x.Protocol == "transport-status");
        Assert.Equal("shutdown", notice.Stream);
        Assert.Contains("device memory", Encoding.UTF8.GetString(notice.Bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewHostStartsOnlyAfterThePreviousOneHasReleasedTheTimys()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hubs = Hubs(_ => release.Task);
        using var first = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await first.StartedAsync();
        var stopping = first.StopAsync();
        await EventuallyAsync(() => _hosts[0].StopRequested);
        using var second = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Single(_hosts); // the first host is still exiting and holds the devices
        Assert.False(stopping.IsCompleted); // the last source returns only after its host has released the Timys
        release.SetResult();
        await stopping;
        await second.StartedAsync();
        Assert.Equal(2, _hosts.Count);
        await second.StopAsync();
    }

    [Fact]
    public async Task AHostFailureReachesEverySource()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("E", "", "Timy USB host failed (FileLoadException).");
        host.End();
        Assert.Contains("FileLoadException", (await Assert.ThrowsAsync<IOException>(() => a.Task)).Message, StringComparison.Ordinal);
        Assert.Contains("FileLoadException", (await Assert.ThrowsAsync<IOException>(() => b.Task)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectionFollowsWindowsInstanceIdsAndNeverSwitchesAnExplicitTimy()
    {
        var explicitly = new TimyUsbSelection(TimyB.ToLowerInvariant());
        Assert.False(explicitly.Connect(TimyA));
        Assert.True(explicitly.Connect(TimyB));
        Assert.True(explicitly.Accepts(TimyB.ToLowerInvariant()));
        Assert.False(explicitly.Accepts(TimyA));
        var automatic = new TimyUsbSelection("");
        Assert.True(automatic.IsAutomatic);
        Assert.True(automatic.Connect(TimyA));
        Assert.False(automatic.Connect(TimyB));
    }

    [Fact]
    public void TheHostReportsTheWindowsInstanceIdOfTheTimy()
    {
        // ALGE's library keeps TimyUsbDevice.InstanceId internal; the host reads it, in upper case.
        Assert.Equal(TimyA, TimySdkEvent.DeviceId(new InstanceReceived()));
        Assert.Equal("1", TimySdkEvent.DeviceId(new TimyUsbContractTests.Received())); // an older library: its connection number
    }

    [Fact]
    public void ConnectedTimysAreNamedByTheirUsbPort()
    {
        Assert.Equal("Timy3 · port 13, hub 2", new TimyUsbDeviceInfo(TimyB, "Timy3 USB Device", "Port_#0013.Hub_#0002").Label);
        Assert.Equal("Timy · SYNTHETIC&0&11", new TimyUsbDeviceInfo(TimyA, "", "").Label);
        Assert.Equal("SYNTHETIC&0&11", TimyUsbIds.ShortLabel(TimyA));
        Assert.Equal("Timy SYNTHETIC&0&11", TimyUsbIds.FallbackLabel(TimyA));
        Assert.Equal("somewhere", TimyUsbIds.PortLabel("somewhere"));
        Assert.Equal(TimyA, TimyUsbIds.Normalize(" " + TimyA.ToLowerInvariant() + " "));
    }

    [Fact]
    public void ComPortsAreNamedByTheWindowsDeviceBehindThem()
    {
        Assert.Equal(("COM5", "USB Serial Port"), TimyUsbIds.SplitPortName("USB Serial Port (COM5)"));
        Assert.Equal(("COM12", "ALGE MT1"), TimyUsbIds.SplitPortName("ALGE MT1 (com12)"));
        Assert.Null(TimyUsbIds.SplitPortName("Printer Port (LPT1)"));
        Assert.Equal("COM5 · USB Serial Port", new SerialPortInfo("COM5", "USB Serial Port").Label);
        Assert.Equal("COM5", new SerialPortInfo("COM5", "").Label);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) { Assert.True(DateTime.UtcNow < deadline); await Task.Delay(5); }
    }

    private static string Chunk(string text) => Convert.ToBase64String(TimySdkEvent.Capture(new TimyUsbContractTests.Received { Text = text }));

    public sealed class InstanceDevice
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1051:Do not declare visible instance fields",
            Justification = "Regression fixture must match ALGE's public-field SDK contract.")]
        public int Id = 7;
        internal string InstanceId { get; } = TimyA.ToLowerInvariant();
    }

    public sealed class InstanceReceived
    {
        public InstanceDevice Device { get; } = new();
    }

    // Collects what one capture source delivers, as the capture pipeline would.
    private sealed class Receiver : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        public List<TransportPacket> Packets { get; } = [];
        public List<string> Statuses { get; } = [];
        public List<string> Texts { get; } = [];
        public Task Task { get; }

        public Receiver(ITimingSource source)
        {
            Task = source.ReceiveAsync(Receive, status => { lock (_gate) { Statuses.Add(status); } _started.TrySetResult(); }, _stop.Token);
        }

        private ValueTask Receive(TransportPacket packet)
        {
            lock (_gate)
            {
                Packets.Add(packet);
                if (packet.Protocol == "alge-timy-sdk/v1")
                {
                    using var json = JsonDocument.Parse(packet.Bytes);
                    Texts.Add(Encoding.UTF8.GetString(Convert.FromBase64String(json.RootElement.GetProperty("sdkTextUtf8").GetString()!)));
                }
            }
            return ValueTask.CompletedTask;
        }

        public void Dispose() => _stop.Dispose();

        public Task StartedAsync() => _started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                lock (_gate) { if (condition()) { return; } }
                Assert.True(DateTime.UtcNow < deadline, "Timed out: " + string.Join(" | ", Statuses));
                await Task.Delay(5);
            }
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // Answers like TimyUsbHost: general status first, then whatever the test emits; FLUSH tokens are answered in order.
    private sealed class FakeHost : ITimyUsbHost
    {
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly Func<FakeHost, Task>? _stop;
        public bool Stopped { get; private set; }
        public bool StopRequested { get; private set; }
        public bool AnswerFlush { get; set; } = true;
        public Action? BeforeFlush { get; set; }

        public FakeHost(Func<FakeHost, Task>? stop)
        {
            _stop = stop;
            Emit("S", "", "Waiting for Timy USB - check cable and installed ALGE driver");
        }

        public void Emit(string kind, string id, string text) => _output.Writer.TryWrite(kind + "\t" + id + "\t" + text);
        public void End() => _output.Writer.TryComplete();

        public async Task<string?> ReadLineAsync() => await _output.Reader.WaitToReadAsync() && _output.Reader.TryRead(out var line) ? line : null;

        public void Send(string line)
        {
            if (!line.StartsWith("FLUSH ", StringComparison.Ordinal) || !AnswerFlush) { return; }
            BeforeFlush?.Invoke();
            Emit("F", "", line[6..]);
        }

        public async Task StopAsync()
        {
            StopRequested = true;
            if (_stop is not null) { await _stop(this); }
            Stopped = true;
            End();
        }

        public void Dispose() { }
    }
}
