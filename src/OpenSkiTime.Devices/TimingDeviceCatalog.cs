using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using OpenSkiTime.Application;

namespace OpenSkiTime.Devices;

/// <summary>A Timy that Windows lists as connected over USB. Nothing is opened to find it.</summary>
/// <param name="InstanceId">Windows device instance ID, for example <c>USB\VID_0C4A&amp;PID_088B\5&amp;D8F94E&amp;0&amp;11</c>.
/// A Timy has no USB serial number, so Windows builds this ID from the USB port: it stays the same while the Timy is
/// plugged into the same port, and another Timy in that port gets the same ID.</param>
/// <param name="Name">Device name shown by Windows, for example "Timy3 USB Device".</param>
/// <param name="Location">Windows location of the port, for example "Port_#0011.Hub_#0001", or empty.</param>
public sealed record TimyUsbDeviceInfo(string InstanceId, string Name, string Location)
{
    /// <summary>The serial number the Timy itself reported, or empty when it is not known.</summary>
    public string Serial { get; init; } = "";

    /// <summary>The serial number printed under the Timy, when the Timy reports it (Timy3, newer Timy2 programs), or empty.</summary>
    public string PrintedNumber { get; init; } = "";

    /// <summary>The program version the Timy reported, for example "V24.C1", or empty.</summary>
    public string Firmware { get; init; } = "";

    /// <summary>What a role stores to use this Timy: its serial number, or its USB port while that is not known.</summary>
    public string Id => Serial.Length == 0 ? InstanceId : TimyUsbIdentity.ForSerial(InstanceId, Serial);

    /// <summary>Short operator label, for example "Timy3 - 567890", or "Timy3 · port 11, hub 1" without a serial number.</summary>
    public string Label => Serial.Length == 0 ? PortLabel : TimyUsbIdentity.Name(Id, PrintedNumber);

    /// <summary>The Timy by its USB port, for example "Timy3 · port 11, hub 1".</summary>
    public string PortLabel
    {
        get
        {
            var name = Name.Replace(" USB Device", "", StringComparison.OrdinalIgnoreCase).Trim();
            var port = TimyUsbIds.PortLabel(Location);
            return (name.Length == 0 ? "Timy" : name) + " · " + (port.Length != 0 ? port : TimyUsbIds.ShortLabel(InstanceId));
        }
    }
}

/// <summary>A COM port of this computer, for example an MT1's virtual COM port.</summary>
/// <param name="Name">Port name, for example "COM5".</param>
/// <param name="Description">Windows device name without the port, for example "USB Serial Port", or empty.</param>
public sealed record SerialPortInfo(string Name, string Description)
{
    public string Label => Description.Length == 0 ? Name : Name + " · " + Description;
}

/// <summary>Connected timing devices that Settings offers in its lists.</summary>
public interface ITimingDeviceCatalog
{
    IReadOnlyList<SerialPortInfo> SerialPorts();
    /// <summary>The Timys in the Windows device list, by USB port. Nothing is opened.</summary>
    IReadOnlyList<TimyUsbDeviceInfo> TimyUsbDevices();
    /// <summary>The same Timys with the serial numbers they report. Each is asked, which takes a moment.</summary>
    Task<IReadOnlyList<TimyUsbDeviceInfo>> IdentifyTimysAsync(CancellationToken ct) => Task.FromResult(TimyUsbDevices());
}

/// <summary>What a Timy reports about itself when asked: its serial number (<c>HW_SN</c>), the number printed under it and
/// its program version, the last two empty when it does not know them.</summary>
internal sealed record TimyReport(string Serial, string PrintedNumber = "", string Firmware = "");

/// <summary>Serial port names as stored and compared.</summary>
public static partial class SerialPortNames
{
    /// <summary>Windows COM names are case-insensitive and stored as "COM3"; other names (for example /dev/ttyUSB0) are kept.</summary>
    public static string Normalize(string port)
    {
        ArgumentNullException.ThrowIfNull(port);
        var trimmed = port.Trim();
        return ComPattern().IsMatch(trimmed) ? trimmed.ToUpperInvariant() : trimmed;
    }

    [GeneratedRegex(@"^com\d{1,3}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ComPattern();
}

/// <summary>Timy USB IDs as the operator sees and chooses them.</summary>
public static partial class TimyUsbIds
{
    /// <summary>ALGE's USB vendor ID; ALGE's library opens only devices with it.</summary>
    public const string VendorPrefix = @"USB\VID_0C4A&";

    /// <summary>Windows instance IDs are case-insensitive; the stored and compared form is upper case.</summary>
    public static string Normalize(string id) { ArgumentNullException.ThrowIfNull(id); return id.Trim().ToUpperInvariant(); }

    /// <summary>The last part of an instance ID, which differs between ports, for example "5&amp;D8F94E&amp;0&amp;11".</summary>
    public static string ShortLabel(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var trimmed = id.Trim();
        var slash = trimmed.LastIndexOf('\\');
        return slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
    }

    /// <summary>Whether a host data line's text (the SDK capture, base64) leaves its device inside a line: true when text
    /// follows the last line end, false when it ends at one, null when it is padding only or cannot be read.</summary>
    public static bool? EndsInsideLine(string base64Capture)
    {
        try
        {
            var text = CaptureText(base64Capture);
            if (text is null) { return false; } // the decoder rejects the chunk and ends the line there
            var end = text.LastIndexOfAny(['\r', '\n']);
            // As the decoder reads it: spaces, tabs and framing controls (NUL, STX/ETX, …) are no device text.
            foreach (var c in text.AsSpan(end + 1)) { if (c > ' ' && c != '\x7f') { return true; } }
            return end >= 0 ? false : null;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>Whether a host data line's text holds a line end.</summary>
    public static bool EndsLine(string base64Capture)
    {
        try { return CaptureText(base64Capture) is not { } text || text.AsSpan().IndexOfAny('\r', '\n') >= 0; }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { return true; }
    }

    // The chunk's text as AlgeTimySdkDecoder accepts it; null when the decoder rejects the chunk (it then ends the line,
    // so framing counts it as a line end). Unreadable envelopes throw.
    private static string? CaptureText(string base64Capture)
    {
        using var json = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(base64Capture ?? ""));
        try
        {
            _ = Convert.FromBase64String(json.RootElement.GetProperty("sdkBytes").GetString()!);
            var text = new System.Text.UTF8Encoding(false, true).GetString(Convert.FromBase64String(json.RootElement.GetProperty("sdkTextUtf8").GetString()!));
            return text.Any(c => c > 127) ? null : text;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return null; }
    }

    /// <summary>The name of a chosen Timy that is not in the device list: "Timy3 - HW_SN 9A848", or "Timy 5&amp;D8F94E&amp;0&amp;13" for a
    /// USB port.</summary>
    public static string FallbackLabel(string id) => TimyUsbIdentity.Name(id);

    /// <summary>"Port_#0011.Hub_#0001" as "port 11, hub 1"; another form is returned unchanged.</summary>
    public static string PortLabel(string location)
    {
        ArgumentNullException.ThrowIfNull(location);
        var match = LocationPattern().Match(location.Trim());
        if (!match.Success) { return location.Trim(); }
        return $"port {int.Parse(match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture)}, hub {int.Parse(match.Groups[2].ValueSpan, System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>A Windows Ports class name such as "USB Serial Port (COM5)" as ("COM5", "USB Serial Port"); null without a port.</summary>
    public static (string Name, string Description)? SplitPortName(string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(friendlyName);
        var match = PortNamePattern().Match(friendlyName.Trim());
        return match.Success ? (match.Groups[2].Value.ToUpperInvariant(), match.Groups[1].Value.Trim()) : null;
    }

    [GeneratedRegex(@"^Port_#(\d{1,4})\.Hub_#(\d{1,4})$", RegexOptions.CultureInvariant)]
    private static partial Regex LocationPattern();

    [GeneratedRegex(@"^(.*?)\s*\((COM\d{1,3})\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PortNamePattern();
}

/// <summary>The devices of this computer: serial ports from .NET and ALGE USB devices from the Windows device list.</summary>
public sealed class SystemTimingDeviceCatalog : ITimingDeviceCatalog
{
    // Ports from .NET (the SERIALCOMM device map, which USB serial adapters such as the MT1's join) and from the Windows
    // Ports device class, which also names the device behind each port.
    public IReadOnlyList<SerialPortInfo> SerialPorts()
    {
        var names = new List<string>();
        try { names.AddRange(SerialTimingSource.PortNames()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or PlatformNotSupportedException) { }
        var described = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var name in WindowsUsbDevices.PortNames())
                {
                    if (TimyUsbIds.SplitPortName(name) is { } port) { described.TryAdd(port.Name, port.Description); }
                }
            }
            catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException) { }
        }
        return names.Concat(described.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x => new SerialPortInfo(x, described.GetValueOrDefault(x, "")))
            .OrderBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>A Timy's name as the Settings list shows it, while Windows lists it; otherwise <see cref="TimyUsbIds.FallbackLabel"/>.</summary>
    public static string TimyLabel(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (TimyUsbIdentity.IsSerial(id)) { return TimyUsbIdentity.Name(id); }
        return new SystemTimingDeviceCatalog().TimyUsbDevices().FirstOrDefault(x => string.Equals(x.InstanceId, id, StringComparison.OrdinalIgnoreCase))?.Label
            ?? TimyUsbIds.FallbackLabel(id);
    }

    public IReadOnlyList<TimyUsbDeviceInfo> TimyUsbDevices()
    {
        if (!OperatingSystem.IsWindows()) { return []; }
        try { return WindowsUsbDevices.Present(TimyUsbIds.VendorPrefix).OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    // A quiet Timy is asked 1.5 s after it connects and has 3 s to answer, then at most 4 s for the details
    // (TimyIdentification); starting the helper adds to it.
    private static readonly TimeSpan s_identification = TimeSpan.FromSeconds(11);

    // Off the calling thread: starting the helper process and reading the Windows device list both take a moment.
    public Task<IReadOnlyList<TimyUsbDeviceInfo>> IdentifyTimysAsync(CancellationToken ct) => Task.Run(async () =>
    {
        var timys = TimyUsbDevices();
        if (timys.Count == 0 || !Environment.Is64BitProcess) { return timys; }
        try { return WithReports(timys, await TimyUsbSource.ReadTimysAsync([.. timys.Select(x => x.InstanceId)], s_identification, ct)); }
        // Without ALGE's library or driver the Timys are still listed by USB port; the connection itself reports the problem.
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException) { return timys; }
    }, ct);

    // Two Timys reporting one number cannot be told apart by it: they keep their USB ports.
    internal static IReadOnlyList<TimyUsbDeviceInfo> WithReports(IReadOnlyList<TimyUsbDeviceInfo> timys, IReadOnlyDictionary<string, TimyReport> reports)
    {
        var named = timys.Select(x => reports.GetValueOrDefault(x.InstanceId) is { } r
            ? x with { Serial = r.Serial, PrintedNumber = r.PrintedNumber, Firmware = r.Firmware } : x).ToArray();
        return named.Select(x => named.Count(y => y.Id == x.Id) > 1 ? x with { Serial = "", PrintedNumber = "" } : x).ToArray();
    }
}

// SetupAPI lists present devices from the Windows device tree. It does not open them, so it cannot disturb a capture that
// is reading the same Timy.
internal static class WindowsUsbDevices
{
    private const int DigcfPresent = 0x2, DigcfAllClasses = 0x4;
    private const int SpdrpDeviceDesc = 0x0, SpdrpFriendlyName = 0xC, SpdrpLocationInformation = 0xD;
    private const int ErrorNoMoreItems = 259;
    private static readonly IntPtr s_invalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoData
    {
        public int Size;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    // GUID_DEVCLASS_PORTS: COM and LPT ports. Windows names each COM device "<device> (COMn)".
    private static readonly Guid s_portsClass = new("4d36e978-e325-11ce-bfc1-08002be10318");

    public static List<string> PortNames()
    {
        var names = new List<string>();
        var guid = s_portsClass;
        var list = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DigcfPresent);
        if (list == s_invalidHandle) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        try
        {
            for (var index = 0; ; index++)
            {
                var data = new DeviceInfoData { Size = Marshal.SizeOf<DeviceInfoData>() };
                if (!SetupDiEnumDeviceInfo(list, index, ref data))
                {
                    if (Marshal.GetLastWin32Error() == ErrorNoMoreItems) { break; }
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                var name = Property(list, ref data, SpdrpFriendlyName);
                if (name.Length != 0) { names.Add(name); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(list); }
        return names;
    }

    public static List<TimyUsbDeviceInfo> Present(string prefix)
    {
        var devices = new List<TimyUsbDeviceInfo>();
        var list = SetupDiGetClassDevsW(IntPtr.Zero, "USB", IntPtr.Zero, DigcfPresent | DigcfAllClasses);
        if (list == s_invalidHandle) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        try
        {
            for (var index = 0; ; index++)
            {
                var data = new DeviceInfoData { Size = Marshal.SizeOf<DeviceInfoData>() };
                if (!SetupDiEnumDeviceInfo(list, index, ref data))
                {
                    if (Marshal.GetLastWin32Error() == ErrorNoMoreItems) { break; }
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                var id = InstanceId(list, ref data);
                if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { continue; }
                var name = Property(list, ref data, SpdrpFriendlyName);
                if (name.Length == 0) { name = Property(list, ref data, SpdrpDeviceDesc); }
                devices.Add(new(TimyUsbIds.Normalize(id), name, Property(list, ref data, SpdrpLocationInformation)));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(list); }
        return devices;
    }

    private static string InstanceId(IntPtr list, ref DeviceInfoData data)
    {
        var buffer = new char[512];
        return SetupDiGetDeviceInstanceIdW(list, ref data, buffer, buffer.Length, out _) ? new string(buffer).TrimEnd('\0') : "";
    }

    private static string Property(IntPtr list, ref DeviceInfoData data, int property)
    {
        var buffer = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(list, ref data, property, out _, buffer, buffer.Length, out var size)) { return ""; }
        return Encoding.Unicode.GetString(buffer, 0, Math.Clamp(size, 0, buffer.Length)).TrimEnd('\0').Trim();
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, int flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr parent, int flags);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr list, int index, ref DeviceInfoData data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr list, ref DeviceInfoData data, [Out] char[] id, int size, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr list, ref DeviceInfoData data, int property, out int type, byte[] buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr list);
}
