using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Timing devices that send what a rehearsal tells them to, in the packets of a real Timy on USB. They exist only in the
/// test host: the application has no way to receive scripted input as real timing.
/// </summary>
internal sealed class ScriptedTimingDevices : IDisposable
{
    public const string TimingA = "A", BClock = "B", HandStart = "hand start", HandFinish = "hand finish";
    private static readonly TimeSpan s_offset = TimeSpan.FromHours(2);
    private readonly Func<TimingConnection, ITimingSource?>? _previous = TimingSourceFactory.TestSource;
    // The captures open and close their sources on threads of their own.
    private readonly ConcurrentDictionary<string, Source> _open = new(StringComparer.OrdinalIgnoreCase);

    public ScriptedTimingDevices() => TimingSourceFactory.TestSource = connection =>
        connection.Source == TimingSourceType.TimyUsb && connection.UsbId.Contains("REHEARSAL", StringComparison.Ordinal)
            ? new Source(this, connection.UsbId) : _previous?.Invoke(connection);

    public void Dispose() => TimingSourceFactory.TestSource = _previous;

    public static string UsbId(string device) => $@"USB\VID_0C4A&PID_088B\REHEARSAL-{device.Replace(' ', '-').ToUpperInvariant()}";
    public bool IsOpen(string device) => _open.ContainsKey(UsbId(device));
    /// <summary>Called once, when the application asks for the last input before the capture changes to another run.</summary>
    public Action? BeforeRunChange { get; set; }

    /// <summary>What the USB helper of a Timy gives to the application for one packet of the device.</summary>
    public static string Envelope(string packet)
    {
        var text = Convert.ToBase64String(Encoding.ASCII.GetBytes(packet));
        return "{\"sdkBytes\":\"" + text + "\",\"sdkTextUtf8\":\"" + text + "\"}";
    }

    /// <summary>Printed records follow each other in about 33 ms, as a Timy sends them.</summary>
    public async Task SendAsync(string device, DateOnly day, string at, IReadOnlyList<string> packets, bool waitForProcessing = false)
    {
        if (!_open.TryGetValue(UsbId(device), out var source) || source.Receive is not { } receive)
        { throw new InvalidOperationException($"The application is not listening to device {device}."); }
        var received = new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(at, CultureInfo.InvariantCulture)), s_offset);
        for (var i = 0; i < packets.Count; i++)
        {
            // Only step-by-step replay waits for the writer. Keep benchmark bursts and input during switches asynchronous.
            var last = waitForProcessing && i == packets.Count - 1
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            await receive(new("alge-timy-sdk/v1", "Timy:1", "1", Encoding.UTF8.GetBytes(Envelope(packets[i])), received.AddMilliseconds(33 * i))
                { Processed = last });
            if (last is not null) { await last.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        }
    }

    private sealed class Source(ScriptedTimingDevices owner, string id) : ITimingSource, IOrderedTimingSource
    {
        // Everything that was sent has been given to the application already.
        public Task DeliverReceivedAsync(CancellationToken ct)
        {
            if (id == UsbId(TimingA)) { var before = owner.BeforeRunChange; owner.BeforeRunChange = null; before?.Invoke(); }
            return Task.CompletedTask;
        }

        public Func<TransportPacket, ValueTask>? Receive { get; private set; }

        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        {
            Receive = receive;
            owner._open[id] = this;
            status("Connected · Timy");
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { owner._open.TryRemove(new(id, this)); Receive = null; }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
