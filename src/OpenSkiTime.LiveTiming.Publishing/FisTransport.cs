using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace OpenSkiTime.LiveTiming.Publishing;

public interface IFisLiveTimingTransport : IAsyncDisposable
{
    Task SendAsync(string xml, long sequence, CancellationToken ct);
    void Disconnect();
}
public sealed class FisClearException(string message, Exception? inner = null, bool mayHaveApplied = false) : IOException(message, inner)
{
    public bool MayHaveApplied { get; } = mayHaveApplied;
}

public static class FisProtocol
{
    public static string Redact(string xml, string? password = null)
    {
        try
        {
            var document = XDocument.Parse(xml);
            foreach (var attribute in document.Descendants().Attributes("passwd")) { attribute.Value = "[REDACTED]"; }
            if (!string.IsNullOrEmpty(password))
            {
                foreach (var text in document.DescendantNodes().OfType<XText>()) { text.Value = text.Value.Replace(password,"[REDACTED]",StringComparison.Ordinal); }
                foreach (var attribute in document.Descendants().Attributes()) { attribute.Value = attribute.Value.Replace(password,"[REDACTED]",StringComparison.Ordinal); }
            }
            return document.ToString(SaveOptions.DisableFormatting);
        }
        catch (System.Xml.XmlException) { return "[Malformed protocol response omitted]"; }
    }
    // Default diagnostic form: message structure, bibs and FIS error text only. Racer names, nations and FIS codes
    // stay out of routine logs; the full redacted XML is written only when wire tracing is explicitly enabled.
    public static string Summarize(string xml, string? password = null)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root is null) { return "[Empty protocol message]"; }
            var parts = new List<string>();
            foreach (var element in root.Elements())
            {
                if (element.Name == "error")
                {
                    // Redact before truncating so a cut cannot leave a partial password behind.
                    var text = Scrub(element.Value);
                    parts.Add("error=\"" + (text.Length > 200 ? text[..200] + "…" : text) + "\"");
                }
                else if (element.Name == "raceevent")
                {
                    parts.Add("raceevent[" + string.Join(",", element.Elements().Select(e =>
                        e.Name.LocalName + ((string?)e.Attribute("bib") is { } bib ? "#" + bib : "") + ((string?)e.Attribute("correction") == "y" ? "(correction)" : ""))) + "]");
                }
                else
                {
                    var run = (string?)element.Attribute("runno");
                    var children = element.Elements().Count();
                    parts.Add(element.Name.LocalName + (run is null ? "" : " run=" + run) + (children == 0 ? "" : $" items={children}"));
                }
            }
            var summary = $"sequence={(string?)root.Attribute("sequence") ?? "-"} " + (parts.Count == 0 ? "(empty)" : string.Join("; ", parts));
            // A rejected response may echo the password in any field; scrub the complete summary.
            return Scrub(summary);
        }
        catch (System.Xml.XmlException) { return "[Malformed protocol message omitted]"; }
        string Scrub(string value) => string.IsNullOrEmpty(password) ? value : value.Replace(password, "[REDACTED]", StringComparison.Ordinal);
    }
    internal static string Describe(string xml, string? password, bool wireTrace) => wireTrace ? Redact(xml, password) : Summarize(xml, password);
    public static void ValidateAck(string xml, long sequence) => ValidateAck(xml, sequence, clear: false);

    internal static void ValidateAck(string xml, long sequence, bool clear)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root?.Name != "livetiming" || (string?)root.Attribute("sequence") != sequence.ToString(CultureInfo.InvariantCulture))
            { throw new IOException("FIS did not acknowledge the transmitted sequence (authentication, protocol or sequence error)."); }
            if (root.Element("error") is not null)
            {
                if (clear) { throw new FisClearException("FIS rejected the codex reset."); }
                throw new IOException("FIS did not acknowledge the transmitted sequence (authentication, protocol or sequence error).");
            }
        }
        catch (System.Xml.XmlException ex) { throw new IOException("Invalid FIS XML acknowledgement.", ex); }
    }
}
public sealed class FisHttpsTransport : IFisLiveTimingTransport
{
    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly bool _wireTrace;
    public FisHttpsTransport(string endpoint, Action<string> log, HttpMessageHandler? handler = null, bool wireTrace = false)
    {
        var uri = new Uri(endpoint);
        if (uri.Scheme != "https") { throw new LiveValidationException("FIS HTTPS requires TLS."); }
        _http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 65536 };
        _log = log; _wireTrace = wireTrace;
    }
    public async Task SendAsync(string xml, long sequence, CancellationToken ct)
    {
        var root = XDocument.Parse(xml).Root!;
        var password = (string?)root.Attribute("passwd");
        var announcement = root.Element("message") is not null;
        var clear = root.Element("command")?.Element("clear") is not null;
        _log("FIS HTTPS TX " + FisProtocol.Describe(xml, null, _wireTrace && !announcement));
        using var content = new StringContent(xml, Encoding.UTF8, "text/plain");
        using var response = await PostAsync();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 65536) { throw new IOException("Oversized FIS response."); }
        var reply = Encoding.UTF8.GetString(bytes);
        _log($"FIS HTTPS {(int)response.StatusCode} RX " + (announcement
            ? $"announcement reply for sequence {sequence}" : FisProtocol.Describe(reply, password, _wireTrace)));
        // The sequence-specific reply establishes whether a destructive reset was applied.
        // With no matching reply, the worker recovers by rebuilding without resetting again.
        if (!clear) { response.EnsureSuccessStatusCode(); }
        FisProtocol.ValidateAck(reply, sequence, clear);

        async Task<HttpResponseMessage> PostAsync()
        {
            try { return await _http.PostAsync("", content, ct); }
            catch (HttpRequestException ex) when (clear &&
                (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError
                    || ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused }))
            { throw new FisClearException("FIS could not be reached to reset the codex.", ex); }
        }
    }
    public void Disconnect() { }
    public ValueTask DisposeAsync() { _http.Dispose(); return ValueTask.CompletedTask; }
}
public sealed class FisTcpTransport(string host, int port, Action<string> log, bool wireTrace = false) : IFisLiveTimingTransport
{
    private TcpClient? _tcp;
    private string _pending = "";
    public async Task SendAsync(string xml, long sequence, CancellationToken ct)
    {
        var root = XDocument.Parse(xml).Root!;
        var password = (string?)root.Attribute("passwd");
        var announcement = root.Element("message") is not null;
        var clear = root.Element("command")?.Element("clear") is not null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            if (_tcp is null)
            {
                _tcp = new TcpClient { NoDelay = true };
                try { await _tcp.ConnectAsync(host, port, timeout.Token); }
                catch (Exception ex) when (clear && !ct.IsCancellationRequested && ex is SocketException or OperationCanceledException)
                { throw new FisClearException("FIS could not be reached to reset the codex.", ex); }
                log("FIS TCP connected");
            }
            log("FIS TCP TX " + FisProtocol.Describe(xml, null, wireTrace && !announcement));
            var stream = _tcp.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(xml), timeout.Token);
            var bytes = new byte[4096];
            while (true)
            {
                var start = _pending.IndexOf("<livetiming", StringComparison.Ordinal);
                var end = start < 0 ? -1 : _pending.IndexOf("</livetiming>", start, StringComparison.Ordinal);
                var self = start < 0 ? -1 : _pending.IndexOf("/>", start, StringComparison.Ordinal);
                var openEnd = start < 0 ? -1 : _pending.IndexOf('>', start);
                if (self >= 0 && openEnd == self + 1) { end = self + 2; }
                else if (end >= 0) { end += "</livetiming>".Length; }
                if (start >= 0 && end > start)
                {
                    var reply = _pending[start..end]; _pending = _pending[end..];
                    log("FIS TCP RX " + (announcement
                        ? $"announcement reply for sequence {sequence}" : FisProtocol.Describe(reply, password, wireTrace)));
                    FisProtocol.ValidateAck(reply, sequence, clear); return;
                }
                var count = await stream.ReadAsync(bytes, timeout.Token);
                if (count == 0) { throw new IOException("FIS TCP connection closed before acknowledgement."); }
                _pending += Encoding.UTF8.GetString(bytes, 0, count);
                if (_pending.Length > 65536) { throw new IOException("Oversized FIS acknowledgement."); }
            }
        }
        catch { Disconnect(); throw; }
    }
    public void Disconnect() { _tcp?.Dispose(); _tcp = null; _pending = ""; }
    public ValueTask DisposeAsync() { Disconnect(); return ValueTask.CompletedTask; }
}
