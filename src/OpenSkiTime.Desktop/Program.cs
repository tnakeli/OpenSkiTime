using Avalonia;

namespace OpenSkiTime.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var failures = new DesktopFailures(Diagnostics.FailureReports.DirectoryPath);
        Diagnostics.FailureReports.Install("Desktop", failures.Report);
        App.Failures = failures;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
