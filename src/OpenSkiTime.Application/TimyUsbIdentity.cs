namespace OpenSkiTime.Application;

/// <summary>Which Timy a USB connection uses, as stored in <see cref="TimingConnection.UsbId"/>: empty for the first
/// connected Timy, a serial number (<c>SN\TIMY3\9A848</c>, the hardware number the Timy reports), which follows the device
/// to any USB port, or a USB port (the Windows device instance ID <c>USB\VID_0C4A&amp;PID_088B\…</c>) for a Timy that
/// reports no number and for choices saved by earlier versions.</summary>
public static class TimyUsbIdentity
{
    private const string PortPrefix = @"USB\", SerialPrefix = @"SN\", Timy3Product = "&PID_088B";

    public static bool IsPort(string id) => id is not null && id.Trim().StartsWith(PortPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsSerial(string id) => id is not null && id.Trim().Split('\\') is [var prefix, { Length: > 0 }, { Length: > 0 }]
        && string.Equals(prefix + "\\", SerialPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The stored form of a Timy's serial number. The USB port ID only gives the model.</summary>
    public static string ForSerial(string portId, string serial)
    {
        ArgumentNullException.ThrowIfNull(serial);
        return SerialPrefix + Model(portId).ToUpperInvariant() + "\\" + serial.Trim().ToUpperInvariant();
    }

    /// <summary>"Timy3" or "Timy" (Timy and Timy2 share one USB product ID).</summary>
    public static string Model(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return (IsSerial(id) ? id.Trim().Split('\\')[1].Equals("TIMY3", StringComparison.OrdinalIgnoreCase)
            : id.Contains(Timy3Product, StringComparison.OrdinalIgnoreCase)) ? "Timy3" : "Timy";
    }

    /// <summary>The operator's name of a chosen Timy: "Timy3 - 567890" with the number printed under the device, which a Timy3
    /// reports and the operator enters for a Timy that does not; "Timy3 - HW_SN 9A848" without it; "Timy 5&amp;D8F94E&amp;0&amp;13" for
    /// a USB port.</summary>
    public static string Name(string id, string printedNumber = "")
    {
        ArgumentNullException.ThrowIfNull(id); ArgumentNullException.ThrowIfNull(printedNumber);
        var trimmed = id.Trim();
        return IsSerial(trimmed) ? Model(trimmed) + " - " + (printedNumber.Length == 0 ? "HW_SN " + trimmed.Split('\\')[2] : printedNumber)
            : "Timy " + trimmed[(trimmed.TrimEnd('\\').LastIndexOf('\\') + 1)..];
    }

    /// <summary>A printed number as stored and shown: trimmed, with its leading zeros. Empty when it cannot be one.</summary>
    public static string PrintedNumber(string? text)
    {
        var number = text?.Trim() ?? "";
        return number.Length > MaximumPrintedNumber || number.Any(char.IsControl) ? "" : number;
    }

    public const int MaximumPrintedNumber = 20;

    /// <summary>One Timy is chosen by serial number and the other by USB port, so they may be the same device. Different
    /// models are different devices.</summary>
    public static bool IsAmbiguous(string a, string b) => (IsPort(a) && IsSerial(b) || IsSerial(a) && IsPort(b)) && Model(a) == Model(b);

    /// <summary>Whether two choices may name one device. Automatic selection may take any Timy.</summary>
    public static bool MayBeSame(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a); ArgumentNullException.ThrowIfNull(b);
        return a.Trim().Length == 0 || b.Trim().Length == 0 || string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase) || IsAmbiguous(a, b);
    }
}
