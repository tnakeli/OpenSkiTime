using System.ComponentModel;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private readonly IAlgeDriverSetup? _algeDriverSetup = algeDriverSetup;
    private bool _algeDriverOffered;

    /// <summary>The last offer to install the ALGE driver (tests).</summary>
    internal Task AlgeDriverOfferTask { get; private set; } = Task.CompletedTask;

    // Timing with a Timy over USB on a computer without ALGE's driver: offer the setup this copy ships, once per session.
    // Capture does not wait for the answer; the Timy source keeps retrying until the driver and device are there.
    private void OfferAlgeDriverWhenMissing(IEnumerable<TimingSourceType> sources)
    {
        if (_algeDriverOffered || _algeDriverSetup is not { } setup || !sources.Contains(TimingSourceType.TimyUsb)
            || setup.IsDriverInstalled || setup.BundledSetupPath is not { } path) { return; }
        _algeDriverOffered = true;
        AlgeDriverOfferTask = OfferAlgeDriverAsync(setup, path);
    }

    private async Task OfferAlgeDriverAsync(IAlgeDriverSetup setup, string path)
    {
        if (!await dialogs.ConfirmInstallAlgeDriverAsync())
        {
            SetStatus("The ALGE Timy USB driver is not installed. Timy USB times arrive after it is installed.", error: true);
            return;
        }
        try
        {
            setup.Launch(path);
            SetStatus("ALGE driver setup started. Timing starts receiving when the driver is installed and the Timy is connected.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // Refusing the administrator prompt also ends here.
            SetStatus("The ALGE driver setup did not run: " + ex.Message, error: true);
        }
    }
}
