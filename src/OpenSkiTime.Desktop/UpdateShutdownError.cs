using System.Runtime.InteropServices;

namespace OpenSkiTime.Desktop;

internal static class UpdateShutdownError
{
    internal static void Show(string message)
    {
        // The Avalonia desktop lifetime is exiting, so report the handoff failure in a native Windows dialog.
        _ = MessageBox(IntPtr.Zero, message, "OpenSkiTime update", 0x10);
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);
}
