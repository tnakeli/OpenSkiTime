using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;

namespace OpenSkiTime.Desktop.E2E;

// A Microsoft Edge of its own for recordings: an empty profile in the demonstration folder and full screen, so no
// address bar, account or history is on screen. It can wait behind the application until its page is shown.
internal sealed class KioskBrowser : IDisposable
{
    private readonly Process _process;
    private readonly nint _handle;
    public AutomationElement Window { get; }

    private KioskBrowser(Process process, AutomationElement window)
    {
        _process = process; Window = window; _handle = window.Properties.NativeWindowHandle.Value;
    }

    // Edge pauses a page that it takes for covered or inactive; a recording needs it running also while another window
    // has the focus.
    public static KioskBrowser Open(DesktopApp app, string profileName, string url, string title)
    {
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
        var profile = Path.Combine(app.Root, profileName);
        if (Directory.Exists(profile)) { Directory.Delete(profile, true); }
        Directory.CreateDirectory(profile);
        var process = Process.Start(edge, $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --disable-features=msEdgeSidebarV2,CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling --kiosk \"{url}\" --edge-kiosk-type=fullscreen")
            ?? throw new InvalidOperationException("Microsoft Edge did not start.");
        try
        {
            return new(process, app.Retry(() => app.Automation.GetDesktop().FindAllChildren()
                .FirstOrDefault(x => (x.Name ?? "").Contains(title, StringComparison.Ordinal) && x.BoundingRectangle.Width > 1800), TimeSpan.FromSeconds(40)));
        }
        catch { Stop(process); throw; }
    }

    // Moves a window to this place and returns the place it had. Typing into an application through UI Automation activates its window,
    // which then covers even a topmost browser; beside the screen it can be driven while the page is shown.
    public static System.Drawing.Point Park(AutomationElement window, System.Drawing.Point place)
    {
        // Not the UI Automation rectangle: that leaves out the invisible frame of a maximized window.
        var handle = window.Properties.NativeWindowHandle.Value;
        GetWindowRect(handle, out var before);
        SetWindowPos(handle, 0, place.X, place.Y, 0, 0, 0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        return new(before.Left, before.Top);
    }

    // Above every window, also above the application while its controls are driven behind the page.
    public void Show()
    {
        SetWindowPos(_handle, -1, 0, 0, 1920, 1080, 0x0040); // HWND_TOPMOST, SWP_SHOWWINDOW
        SetForegroundWindow(_handle);
    }

    public void Hide()
    {
        SetWindowPos(_handle, -2, 0, 0, 0, 0, 0x0013); // HWND_NOTOPMOST, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
        SetWindowPos(_handle, 1, 0, 0, 0, 0, 0x0013); // HWND_BOTTOM
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited) { process.Kill(entireProcessTree: true); }
        process.Dispose();
    }

    public void Dispose() => Stop(_process);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out Rect rectangle);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint handle);
}
