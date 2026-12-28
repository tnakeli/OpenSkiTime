using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OpenSkiTime.AiControl;

/// <summary>Reads and writes messages, one JSON value on each line. The length of a message is limited while it is read.</summary>
public sealed class MessageChannel(Stream stream)
{
    private byte[] _buffer = new byte[4096];
    private int _start;
    private int _end;

    /// <summary>The next message, or null when the other end closed the connection.</summary>
    /// <param name="type">The type of the message.</param>
    /// <param name="maxBytes">The longest message that is accepted.</param>
    /// <param name="partTimeout">How long the rest of a message may take after its first byte.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <exception cref="ControlException">The message is too long, incomplete or not valid.</exception>
    public async Task<T?> ReadAsync<T>(JsonTypeInfo<T> type, int maxBytes, TimeSpan partTimeout, CancellationToken ct) where T : class
    {
        using var part = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanned = 0;
        var started = false;
        while (true)
        {
            var line = Array.IndexOf(_buffer, (byte)'\n', _start + scanned, _end - _start - scanned);
            if (line >= 0)
            {
                var message = _buffer.AsMemory(_start, line - _start);
                _start = line + 1;
                if (message.Length > maxBytes) { throw TooLong(maxBytes); }
                try
                {
                    return JsonSerializer.Deserialize(message.Span, type)
                        ?? throw new ControlException(ControlErrors.Invalid, "The message is empty.");
                }
                catch (JsonException ex) { throw new ControlException(ControlErrors.Invalid, "The message is not valid JSON for this protocol.", ex); }
            }
            scanned = _end - _start;
            if (scanned > maxBytes) { throw TooLong(maxBytes); }
            if (scanned > 0 && !started) { started = true; part.CancelAfter(partTimeout); }
            MakeRoom();
            var read = await stream.ReadAsync(_buffer.AsMemory(_end), part.Token);
            if (read == 0)
            {
                return scanned == 0 ? null : throw new ControlException(ControlErrors.Invalid, "The connection ended in the middle of a message.");
            }
            _end += read;
        }
    }

    public async Task WriteAsync<T>(T message, JsonTypeInfo<T> type, int maxBytes, CancellationToken ct) where T : class
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (bytes.Length > maxBytes) { throw TooLong(maxBytes); }
        Array.Resize(ref bytes, bytes.Length + 1);
        bytes[^1] = (byte)'\n'; // JSON text has no line break of its own: they are escaped in strings.
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static ControlException TooLong(int maxBytes)
        => new(ControlErrors.Invalid, $"The message is longer than {maxBytes / 1024} KB. Ask for less at a time.");

    private void MakeRoom()
    {
        if (_start > 0)
        {
            Array.Copy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        if (_end == _buffer.Length) { Array.Resize(ref _buffer, _buffer.Length * 2); }
    }
}
