using System.IO.Ports;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Devices;

public sealed class SerialTimingSource(string portName, int baudRate = 38400) : ITimingSource
{
    public static string[] PortNames() => SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(status);
        var connection = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                { Handshake = Handshake.None, ReadTimeout = 200, WriteTimeout = 1000, DtrEnable = true, RtsEnable = false };
                port.Open();
                status($"Connected · {portName} · {baudRate} 8N1");
                var stream = (++connection).ToString(CultureInfo.InvariantCulture);
                var buffer = new byte[4096];
                while (!ct.IsCancellationRequested)
                {
                    int length;
                    try { length = port.Read(buffer, 0, buffer.Length); }
                    catch (TimeoutException) { continue; }
                    if (length > 0) { await receive(new("alge-ascii/v1", portName, stream, buffer.AsSpan(0, length).ToArray())); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                status("Disconnected · retrying serial connection");
                await receive(new("transport-status", portName, "disconnect", Encoding.UTF8.GetBytes("Serial connection lost/unavailable. Check cable and port; recover missed impulses from the device.")));
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SimulatorTimingSource : ITimingSource, IOrderedTimingSource
{
    private sealed record Input(byte[]? Bytes, TaskCompletionSource? Completion);
    private readonly Channel<Input> _input = Channel.CreateBounded<Input>(128);
    private int _sequence;

    public ValueTask PulseAsync(int channel, long ticks, int? explicitBib = null)
        => _input.Writer.WriteAsync(new(Encode(channel, ticks, explicitBib), null));

    public async Task PulseAndSaveAsync(int channel, long ticks, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _input.Writer.WriteAsync(new(Encode(channel, ticks, null), done), ct);
        await done.Task.WaitAsync(ct);
    }

    public async Task DeliverReceivedAsync(CancellationToken ct)
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await _input.Writer.WriteAsync(new(null, delivered), ct); }
        catch (ChannelClosedException ex) { throw new IOException("The simulator stopped.", ex); }
        await delivered.Task.WaitAsync(ct);
    }

    private byte[] Encode(int channel, long ticks, int? explicitBib)
    {
        var number = explicitBib ?? Interlocked.Increment(ref _sequence);
        var time = new TimeOnly(ticks).ToString(TimingTime.TimeOfDayFormat, CultureInfo.InvariantCulture);
        var text = string.Create(CultureInfo.InvariantCulture,
            $" {number:0000}{(explicitBib is not null ? "*" : "")} C{channel} {time}\r");
        return Encoding.ASCII.GetBytes(text);
    }
    public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receive); ArgumentNullException.ThrowIfNull(status);
        status("SIMULATION · no physical device");
        using var stop = ct.Register(() => _input.Writer.TryComplete());
        await foreach (var input in _input.Reader.ReadAllAsync(CancellationToken.None))
        {
            if (input.Bytes is null) { input.Completion!.TrySetResult(); }
            else { await receive(new("alge-ascii/v1", "Simulator", "1", input.Bytes) { Processed = input.Completion }); }
        }
    }
    public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
}

// Reads a raw ALGE ASCII file. With follow (live capture), the end of the file is not the end of the source: bytes
// appended later by another process are delivered as they arrive, like a device line, until capture stops. A device
// read never follows, so it completes at the end of the file.
public sealed class ReplayFileTimingSource(string path, bool follow = false, TimeSpan? pollInterval = null) : ITimingSource
{
    public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receive); ArgumentNullException.ThrowIfNull(status);
        status(follow ? "REPLAY · test data · following file" : "REPLAY · test data");
        // The writer of a followed file keeps it open for appending.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        var buffer = new byte[257]; // Deliberately arbitrary; framing must survive packet boundaries.
        while (true)
        {
            var read = await file.ReadAsync(buffer, ct);
            if (read > 0) { await receive(new("alge-ascii/v1", "Replay", "1", buffer.AsSpan(0, read).ToArray())); continue; }
            if (!follow) { return; }
            await Task.Delay(pollInterval ?? TimeSpan.FromMilliseconds(100), ct);
        }
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
