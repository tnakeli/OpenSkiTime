namespace OpenSkiTime.Devices;

/// <summary>Which Timy one capture source receives from the shared USB host.</summary>
/// <remarks>IDs are Windows device instance IDs, which follow the USB port (Timy3 has no USB serial number). Automatic
/// selection (an empty requested ID) takes the first connected Timy and may resume on another one after a disconnect; the
/// receiver starts a new clock context for it. An explicit ID never switches.</remarks>
public sealed class TimyUsbSelection(string requestedId)
{
    private readonly string _requested = TimyUsbIds.Normalize(requestedId ?? "");

    public string SelectedId { get; private set; } = "";
    public bool IsAutomatic => _requested.Length == 0;
    public string RequestedId => _requested;
    public string WaitingFor => _requested.Length == 0 ? "the next connected Timy" : "Timy " + _requested;

    public bool Connect(string id)
    {
        if (SelectedId.Length == 0 && (_requested.Length == 0 || Same(_requested, id))) { SelectedId = id; }
        return Same(SelectedId, id);
    }

    public bool Disconnect(string id)
    {
        if (!Accepts(id)) { return false; }
        SelectedId = "";
        return true;
    }

    public bool Accepts(string id) => SelectedId.Length != 0 && Same(SelectedId, id);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
