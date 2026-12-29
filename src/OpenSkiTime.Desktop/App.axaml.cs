using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Desktop;

public sealed class App : Avalonia.Application, IDisposable
{
    private SeriesWorkspace? _workspace;
    private DesktopViewModels? _viewModel;
    private UpdateRestart? _updateRestart;
    internal static DesktopFailures? Failures { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var installedCopy = UpdateClient.IsInstalledCopy();
            if (UpdateRestart.IsSupported(installedCopy))
            {
                _updateRestart = new UpdateRestart(UpdateClient.UpdatesDirectory, ProductInfo.Version,
                    WindowsInstallerVerifier.Verify, StartInstaller);
                _ = DesktopFailures.ObserveAsync(Task.Run(() => UpdateDownloader.CleanStaleFiles(UpdateClient.UpdatesDirectory, DateTimeOffset.UtcNow)));
            }

            _workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new Devices.AlgeDecoderFactory()), new Devices.AlgeDecoderFactory());
            var window = new MainWindow();
            _viewModel = new DesktopViewModels(_workspace, new AvaloniaFileDialogs(window),
                new AvaloniaEntryExchange(window), timingPreferencesStore: new TimingPreferencesStore(),
                updateClient: CreateUpdateClient(), installedCopy: installedCopy,
                algeDriverSetup: OperatingSystem.IsWindows() ? new WindowsAlgeDriverSetup() : null,
                deviceCatalog: new Devices.SystemTimingDeviceCatalog());
            _viewModel.TimingSettings.LoadTimingPreferences();
            _viewModel.AuditTrail.LoadUiPreferences();
            if (_updateRestart is { } restart)
            {
                _viewModel.Settings.UpdateRestartHandler = restart;
                _viewModel.Settings.RequestUpdateClose = window.CloseForUpdate;
                if (desktop.Args?.Contains(UpdateRestart.AfterUpdateArgument, StringComparer.Ordinal) == true)
                {
                    var viewModel = _viewModel;
                    window.Opened += async (_, _) => await RestoreAfterUpdateAsync(viewModel, restart, desktop.Args);
                }
            }
            window.DataContext = _viewModel;
            desktop.MainWindow = window;
            Failures?.Attach(_viewModel, _workspace);
            desktop.Exit += OnExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    // OPENSKITIME_UPDATE_MANIFEST=off (tests, automation) means no client and therefore no update request at all.
    private static UpdateClient? CreateUpdateClient()
        => UpdateEndpoint.FromEnvironment() is { } endpoint
            ? new UpdateClient(UpdateClient.CreateHttpClient(), endpoint, ProductInfo.Version) : null;

    private static async Task RestoreAfterUpdateAsync(DesktopViewModels viewModel, UpdateRestart restart, string[]? args)
    {
        PendingUpdate? pending;
        try { pending = restart.Consume(args); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            viewModel.Settings.ReportInvalidUpdateState();
            return;
        }
        if (pending is null) { viewModel.Settings.ReportInvalidUpdateState(); }
        else { await viewModel.Settings.RestoreAfterUpdateAsync(restart, pending); }
    }

    private static int StartInstaller(ProcessStartInfo start)
    {
        // Use the ordinary Windows launcher so Inno Setup can request elevation and outlive our owned workers.
        using var installer = Process.Start(start) ?? throw new InvalidOperationException("Windows did not start the installer.");
        return installer.Id;
    }

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_updateRestart is not { HasPendingRestart: true } restart)
        {
            Dispose();
            return;
        }

        try { restart.CompleteShutdown(Dispose, _viewModel?.Settings.CurrentUpdateOffer); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UpdateShutdownError.Show($"Could not complete the update handoff. {ex.Message}\n\nCheck the local Updates folder for the installer log. To retry, reopen OpenSkiTime and check Settings > About.");
        }
    }

    public void Dispose()
    {
        _viewModel?.Dispose();
        _viewModel = null;
        if (_workspace is not null)
        {
            _workspace.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _workspace = null;
        }
        Failures?.Dispose();
        Failures = null;
    }
}
