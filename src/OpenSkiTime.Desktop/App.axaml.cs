using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Desktop;

public sealed class App : Avalonia.Application, IDisposable
{
    private SeriesWorkspace? _workspace;
    private MainViewModel? _viewModel;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var installedCopy = UpdateClient.IsInstalledCopy();
            if (OperatingSystem.IsWindows() && installedCopy)
            {
                _ = Task.Run(() => UpdateDownloader.CleanStaleFiles(UpdateClient.UpdatesDirectory, DateTimeOffset.UtcNow));
            }

            _workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new Devices.AlgeDecoderFactory()), new Devices.AlgeDecoderFactory());
            var window = new MainWindow();
            _viewModel = new MainViewModel(_workspace, new AvaloniaFileDialogs(window),
                new AvaloniaEntryExchange(window), timingPreferencesStore: new TimingPreferencesStore(),
                updateClient: CreateUpdateClient(), installedCopy: installedCopy);
            _viewModel.LoadTimingPreferences();
            _viewModel.LoadUiPreferences();
            window.DataContext = _viewModel;
            desktop.MainWindow = window;
            desktop.Exit += OnExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    // OPENSKITIME_UPDATE_MANIFEST=off (tests, automation) means no client and therefore no update request at all.
    private static UpdateClient? CreateUpdateClient()
        => UpdateEndpoint.FromEnvironment() is { } endpoint
            ? new UpdateClient(UpdateClient.CreateHttpClient(), endpoint, ProductInfo.Version) : null;

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_workspace is not null)
        {
            Dispose();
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
    }
}
