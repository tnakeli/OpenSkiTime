using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using OpenSkiTime.Diagnostics;

namespace OpenSkiTime.Desktop;

// Keep one exclusive marker per process. Other windows may start and exit independently.
// The last heartbeat gives a lower bound when native code, power loss or a kill bypasses .NET.
internal sealed class DesktopSession(string directory) : IDisposable
{
    private FileStream? _marker;
    private DateTimeOffset _last;
    private bool _timing;
    private bool _ended;

    internal string Start(DateTimeOffset now)
    {
        var notices = new List<string>();
        try
        {
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { return "The diagnostics folder is a link. Session tracking is unavailable."; }
            FailureReports.Prune(directory, now);
            Devices.TimyDisplayLog.Prune(directory, now);
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("desktop-*.active"))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name)[8..], "N", out _)) { continue; }
                try
                {
                    using var prior = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                    var last = new DateTimeOffset(file.LastWriteTimeUtc).ToLocalTime();
                    using var reader = new StreamReader(prior, leaveOpen: true);
                    var fields = prior.Length <= 128 ? reader.ReadToEnd().Split('|') : [];
                    if (fields.Length == 3 && fields[2] == "ended") { file.Delete(); continue; }
                    var notice = $"OpenSkiTime closed unexpectedly. Last active {last:g}.";
                    notice += fields.Length == 3 && fields[2] == "timing" ? " Check device memory for missing impulses."
                        : " If timing was active, check device memory for missing impulses.";
                    notices.Add(notice);
                    if (!FailureReports.Save("Desktop", "Interrupted session", null, notice, last, directory))
                    {
                        notices.Add("Could not save the interruption report. Check local storage. Recovery will retry at the next start.");
                        continue;
                    }
                    if (fields.Length == 3 && int.TryParse(fields[0], out var pid) && DateTimeOffset.TryParseExact(fields[1], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var started))
                    { _ = ReadWindowsEventsAsync(directory, pid, started, now); }
                    file.Delete();
                }
                catch (IOException) { } // A running instance owns its marker.
                catch (UnauthorizedAccessException) { }
            }
            _marker = new FileStream(Path.Combine(directory, $"desktop-{Guid.NewGuid():N}.active"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            _start = $"{Environment.ProcessId}|{now.ToString("O", CultureInfo.InvariantCulture)}|";
            Heartbeat(now, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { notices.Add("Session tracking is unavailable. Check the local diagnostics folder."); }
        return string.Join(" ", notices.Distinct());
    }

    private string _start = "";
    internal void Heartbeat(DateTimeOffset now, bool timing)
    {
        if (_marker is null || (_timing == timing && now - _last < TimeSpan.FromSeconds(15))) { return; }
        if (Write(timing ? "timing" : "idle")) { _last = now; _timing = timing; }
    }

    private bool Write(string state)
    {
        try
        {
            if (_marker is null) { return false; }
            var bytes = Encoding.ASCII.GetBytes(_start + state);
            _marker.Position = 0;
            _marker.Write(bytes);
            _marker.SetLength(bytes.Length);
            _marker.Flush(true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { return false; }
    }

    internal void End()
    {
        _ended = Write("ended");
        Dispose();
    }

    public void Dispose()
    {
        try
        {
            if (_marker is null) { return; }
            var file = _marker.Name;
            _marker.Dispose();
            _marker = null;
            if (_ended) { File.Delete(file); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Only keep event metadata. Windows fault text can contain absolute paths or device data.
    private static async Task ReadWindowsEventsAsync(string directory, int pid, DateTimeOffset start, DateTimeOffset end)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.Unicode };
            info.ArgumentList.Add("qe");
            info.ArgumentList.Add("Application");
            info.ArgumentList.Add("/q:*[System[(Provider[@Name='.NET Runtime'] or Provider[@Name='Application Error'] or Provider[@Name='Application Hang']) and TimeCreated[@SystemTime >= '" + start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) + "']]]");
            foreach (var option in new[] { "/c:64", "/rd:true", "/f:xml", "/e:Events", "/uni:true" }) { info.ArgumentList.Add(option); }
            using var process = Process.Start(info);
            if (process is null) { return; }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var cancel = deadline.Token.Register(() =>
            {
                try { process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            var xml = await process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode == 0) { RecordWindowsEvents(xml, directory, pid, start, end); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException or OperationCanceledException or System.Xml.XmlException or NotSupportedException) { }
    }

    internal static void RecordWindowsEvents(string xml, string directory, int pid, DateTimeOffset start, DateTimeOffset end)
    {
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        foreach (var item in XDocument.Parse(xml).Descendants(ns + "Event"))
        {
            var system = item.Element(ns + "System");
            var provider = (string?)system?.Element(ns + "Provider")?.Attribute("Name");
            if (provider is not (".NET Runtime" or "Application Error" or "Application Hang")
                || !DateTimeOffset.TryParse((string?)system?.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                || at < start || at > end || !int.TryParse(system?.Element(ns + "EventID")?.Value, out var id)) { continue; }
            var data = item.Descendants(ns + "Data").ToArray();
            if (!data.Any(x => x.Value.Contains("OpenSkiTime.Desktop.exe", StringComparison.OrdinalIgnoreCase))) { continue; }
            var processId = data.FirstOrDefault(x => string.Equals((string?)x.Attribute("Name"), "ProcessId", StringComparison.OrdinalIgnoreCase))?.Value
                ?? (string?)system?.Element(ns + "Execution")?.Attribute("ProcessID");
            if (processId is null || !int.TryParse(processId.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? processId[2..] : processId,
                processId.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? NumberStyles.HexNumber : NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var actual) || actual != pid) { continue; }
            FailureReports.Save("Desktop", provider, null, $"Windows event {id} · process {pid}", at, directory);
        }
    }
}
