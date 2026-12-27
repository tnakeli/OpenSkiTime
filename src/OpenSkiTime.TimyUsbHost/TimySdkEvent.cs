#if NETFRAMEWORK
using System;
#endif
using System.Reflection;
using System.Text;

namespace OpenSkiTime.TimyUsbHost;

// Kept independent of WinForms/native loading so the exact SDK event boundary can be tested.
internal static class TimySdkEvent
{
    // The Windows device instance ID (USB\VID_0C4A&PID_...\...) that Settings lists and the operator chooses. It depends on the
    // USB port, not on the connection order. ALGE's library (2026.10.1) keeps TimyUsbDevice.InstanceId internal; it is the
    // SetupDiGetDeviceInstanceId value the library opened the device with. A library without it falls back to the
    // sequential connection number, which only automatic selection can use.
    public static string DeviceId(object e)
    {
        var device = Device(e);
        var instance = device.GetType().GetProperty("InstanceId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(device, null) as string;
        if (!string.IsNullOrWhiteSpace(instance)) { return instance!.Trim().ToUpperInvariant(); }
        // ALGE exposes TimyUsbDevice.Id as a public field, not a property.
        var id = device.GetType().GetField("Id") ?? throw new MissingFieldException(device.GetType().FullName, "Id");
        return id.GetValue(device)!.ToString()!;
    }

    public static object Device(object e) => Property(e, "Device");

    public static string Text(object e) => (string)Property(e, "Text");

    // To this Timy only: the library's own Send goes to every connected Timy. A question that cannot be sent stays
    // unanswered; it never stops receiving.
    public static void Send(object device, string command)
    {
        try { device.GetType().GetMethod("Send", new[] { typeof(string) })?.Invoke(device, new object[] { command }); }
        catch (TargetInvocationException) { }
    }

    public static byte[] Capture(object e)
    {
        // The current vendor x64 SDK's Data array copy is defective. Text contains the
        // untrimmed native ASCII chunk. Preserve BOTH fields before any interpretation.
        var bytes = Convert.ToBase64String((byte[])Property(e, "Data"));
        var text = Convert.ToBase64String(Encoding.UTF8.GetBytes(Text(e)));
        return Encoding.UTF8.GetBytes("{\"sdkBytes\":\"" + bytes + "\",\"sdkTextUtf8\":\"" + text + "\"}");
    }

    private static object Property(object value, string name)
    {
        var property = value.GetType().GetProperty(name) ?? throw new MissingMemberException(value.GetType().FullName, name);
        return property.GetValue(value, null) ?? throw new InvalidOperationException("Missing Timy SDK event value: " + name);
    }
}
