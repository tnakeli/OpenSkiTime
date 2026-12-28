using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingSettingsViewModel(DesktopViewModels views, SeriesWorkspace workspace, TimingPreferencesStore? timingPreferencesStore, IAlgeDriverSetup? algeDriverSetup, Devices.ITimingDeviceCatalog? deviceCatalog) : WorkspaceViewModel(views)
{
    private readonly IAlgeDriverSetup? _algeDriverSetup = algeDriverSetup;
    private bool? _algeDriverInstalled; // read again when Settings → Timing opens and after the setup ends
    private bool _algeDriverHintShown;

    private bool UsesTimyUsb => AllTimingRoles.Any(x => x.EffectiveSourceType == TimingSourceType.TimyUsb);

    // Only a copy that ships the driver setup (the installed and portable packages) offers to install it.
    private bool AlgeDriverMissing => _algeDriverSetup is { BundledSetupPath: not null } setup && !(_algeDriverInstalled ??= setup.IsDriverInstalled);

    /// <summary>Settings → Timing: a role uses a Timy over USB and the ALGE driver is not installed.</summary>
    public bool ShowAlgeDriverInstall => UsesTimyUsb && AlgeDriverMissing;

    internal void RefreshAlgeDriver()
    {
        _algeDriverInstalled = null;
        OnPropertyChanged(nameof(ShowAlgeDriverInstall));
    }

    // Drivers are installed where devices are configured and tested, never from Timing.
    [RelayCommand]
    private async Task InstallAlgeDriverAsync()
    {
        if (_algeDriverSetup is not { BundledSetupPath: { } path } setup) { return; }
        Views.Window.SetStatus("ALGE driver setup started. Windows asks for administrator rights.");
        try { await setup.RunAsync(path); }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // Refusing the administrator prompt also ends here.
            Views.Window.SetStatus("The ALGE driver setup did not run: " + ex.Message, error: true);
            return;
        }
        RefreshAlgeDriver();
        if (AlgeDriverMissing) { Views.Window.SetStatus("The ALGE Timy USB driver is still not installed.", error: true); }
        else { Views.Window.SetStatus("ALGE Timy USB driver installed. Connect the Timy in PC Timer mode."); }
    }

    // Timing with a Timy over USB on a computer without the driver: point to Settings → Timing once per session.
    // Capture does not wait; the Timy source keeps retrying until the driver and device are there.
    internal void HintAlgeDriverWhenMissing(IEnumerable<TimingSourceType> sources)
    {
        if (_algeDriverHintShown || !sources.Contains(TimingSourceType.TimyUsb)) { return; }
        RefreshAlgeDriver();
        if (!AlgeDriverMissing) { return; }
        _algeDriverHintShown = true;
        Views.Window.SetStatus("The ALGE Timy USB driver is not installed. Install it in Settings → Timing.", error: true);
    }
}
