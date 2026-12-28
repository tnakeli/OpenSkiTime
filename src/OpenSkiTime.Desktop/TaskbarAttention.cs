using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OpenSkiTime.Desktop;

[SupportedOSPlatform("windows")]
internal static class TaskbarAttention
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    // FLASHW_TRAY only. Never activate the application or move focus.
    public static void Flash(nint window)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = 2, Count = 3 };
        _ = FlashWindowEx(ref info);
    }
}
