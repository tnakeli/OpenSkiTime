using OpenSkiTime.Application;

namespace OpenSkiTime.Devices;

/// <summary>Which Timy one capture source receives from the shared USB host.</summary>
/// <remarks>Connections carry Windows device instance IDs, which follow the USB port (a Timy has no USB serial number).
/// Automatic selection (an empty requested ID) takes the first connected Timy and may resume on another one after a
/// disconnect; the receiver starts a new clock context for it. An explicit choice never switches: a serial number
/// (<see cref="TimyUsbIdentity"/>) connects the Timy that reports it, in any USB port, and never one that has not reported
/// its number; a Windows instance ID (USB\...) connects the Timy in that port. A connection number (an older ALGE library,
/// or a choice saved by an earlier OpenSkiTime) follows enumeration order, not a device, so it never connects.</remarks>
public sealed class TimyUsbSelection(string requestedId)
{
    private readonly string _requested = TimyUsbIds.Normalize(requestedId ?? "");

    public string SelectedId { get; private set; } = "";
    public bool IsAutomatic => _requested.Length == 0;
    public string RequestedId => _requested;
    public bool IsSerialChoice => TimyUsbIdentity.IsSerial(_requested);

    /// <summary>A Timy was chosen, but as a connection number that names no USB device.</summary>
    public bool IsLegacyChoice => _requested.Length != 0 && !IsInstanceId(_requested) && !IsSerialChoice;

    public static bool IsInstanceId(string id) => TimyUsbIdentity.IsPort(id);

    /// <param name="id">The connection's Windows instance ID.</param>
    /// <param name="serial">The serial number the Timy reported, when known.</param>
    public bool Connect(string id, string? serial = null)
    {
        if (SelectedId.Length == 0 && Matches(id, serial)) { SelectedId = id; }
        return Same(SelectedId, id);
    }

    private bool Matches(string id, string? serial) => IsAutomatic
        || (IsSerialChoice ? IsSameSerial(id, serial) : !IsLegacyChoice && Same(_requested, id));

    /// <summary>Whether this Timy reported the chosen serial number.</summary>
    public bool IsSameSerial(string id, string? serial) => IsSerialChoice && !string.IsNullOrEmpty(serial) && IsInstanceId(id)
        && Same(_requested, TimyUsbIdentity.ForSerial(id, serial));

    public bool Disconnect(string id)
    {
        if (!Accepts(id)) { return false; }
        SelectedId = "";
        return true;
    }

    public bool Accepts(string id) => SelectedId.Length != 0 && Same(SelectedId, id);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
