using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.AiControl;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private ControlHost? _control;
    private DispatcherTimer? _controlTimer;
    private volatile LiveChannelStatus[] _controlChannels = [];
    private bool _controlDisposed;
    private bool _retryDisable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiControlAction), nameof(AiControlInstance))]
    private bool _aiControlEnabled;
    [ObservableProperty] private string _aiControlStatus = "Read access is off.";
    public string AiControlAction => _retryDisable ? "Save off setting again" : AiControlEnabled ? "Turn off access" : "Allow read access";
    public string AiControlInstance => _control is { } host ? $"Instance {host.Record.Instance}" : "";

    private void StartAiControl()
    {
        if (_control is not null || _controlDisposed) { return; }
        try
        {
            var dispatcher = new ReadDispatcher(workspace, new AlgeDecoderFactory(), new SqliteAuditTrailReader(),
                ReadControlStatus, ReportStatusService.GetStatus);
            _control = new ControlHost(_uiPreferences.LocalDirectory, dispatcher);
            AiControlEnabled = true;
            UpdateControlStatus();
            _controlTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _controlTimer.Tick += ControlStatusTick;
            _controlTimer.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _retryDisable = true;
            OnPropertyChanged(nameof(AiControlAction));
            AiControlStatus = "Could not start read access. Turn off the saved setting or check local application data permissions.";
        }
    }

    private void ControlStatusTick(object? sender, EventArgs args) => UpdateControlStatus();

    private void UpdateControlStatus()
    {
        if (_control is not { } host) { return; }
        AiControlStatus = host.Connections > 0 ? $"Connected clients: {host.Connections}" :
            host.LastConnection is { } at ? "Listening · Last connection " + at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                : "Listening for local clients.";
    }

    [RelayCommand]
    private async Task ToggleAiControlAsync()
    {
        var enable = !_retryDisable && !AiControlEnabled;
        if (!enable) { await StopAiControlAsync(); }
        try
        {
            await Task.Run(() => _uiPreferences.SaveAiControl(enable));
            _retryDisable = false;
            OnPropertyChanged(nameof(AiControlAction));
            if (enable)
            {
                StartAiControl();
                if (_retryDisable)
                {
                    // The discovery directory can be unavailable even when preferences are writable.
                    enable = false;
                    await Task.Run(() => _uiPreferences.SaveAiControl(false));
                    _retryDisable = false;
                    OnPropertyChanged(nameof(AiControlAction));
                    AiControlStatus = "Could not start read access. Access is off. Check local application data permissions.";
                }
            }
            else { AiControlStatus = "Read access is off."; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _retryDisable = !enable;
            OnPropertyChanged(nameof(AiControlAction));
            AiControlStatus = enable ? "Could not save the setting. Read access is off." :
                "Access is off in this window. Saving failed. Retry before restarting or opening another window.";
        }
    }

    private ValueTask StopAiControlAsync()
    {
        if (_controlTimer is { } timer) { timer.Stop(); timer.Tick -= ControlStatusTick; _controlTimer = null; }
        var host = _control;
        _control = null;
        AiControlEnabled = false;
        return host?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private void DisposeAiControl()
    {
        _controlDisposed = true;
        StopAiControlAsync().AsTask().GetAwaiter().GetResult();
    }

    private static string? PublicLink(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0
            ? url.GetLeftPart(UriPartial.Path) : null;

    // Called off the UI thread. Only read saved preferences and immutable snapshots, never controls or edit buffers.
    private DesktopStatus ReadControlStatus(string command)
    {
        if (command == "series.recent") { return new() { RecentFiles = _recentSeriesStore.RecordedPaths() }; }
        if (command == "live.status") { return new() { Channels = _controlChannels }; }
        if (command == "competitions.checklist")
        {
            var saved = _reportDefaultsStore.Load();
            string[] names = ["Timer A", "Timer B", "Start gate", "Start clock", "Finish cells A", "Finish cells B"];
            var devices = ReportDevices(saved).Take(names.Length).Select((d, i) => (names[i], d.Brand, d.Model)).ToArray();
            return new() { TimingReportSetup = RaceSetupChecklist.TimingReport(saved.ChiefOfTiming.LastName, saved.Timekeeper.LastName, devices) };
        }
        var assignments = timingPreferencesStore?.Load()?.Assignments ?? [];
        return new()
        {
            // Enumerating serial ports does not open a device. The UI cache may never have been populated.
            Ports = _deviceCatalog.SerialPorts().Select(x => x.Name).ToArray(),
            Devices = assignments.Select(DescribeDevice).ToArray()
        };
    }

    private DeviceStatus DescribeDevice(TimingSourceAssignment assignment)
    {
        var role = assignment.Role;
        var connection = assignment.Connection;
        var support = role.IsPrimary ? null : workspace.Auxiliary?.State(role.IsBackup ? AuxiliaryTimingRole.B :
            role.Kind == TimingRoleKind.HandStart ? AuxiliaryTimingRole.HandStart : AuxiliaryTimingRole.HandFinish);
        var options = role.IsPrimary ? workspace.Timing?.ActiveCaptureOptions : support?.AllOptions;
        var key = TimingSignals.DeviceKey(connection);
        var deviceId = connection.AlgeDeviceId.Trim();
        var mapped = options?.Any(o => TimingSignals.DeviceKey(o, deviceId) == key &&
            o.Position(assignment.Channel, deviceId) == TimingRoleConfiguration.Position(role)) == true;
        var signals = role.IsPrimary ? workspace.Timing?.RecentSignals : support?.Signals;
        var last = signals?.Where(x => mapped && x.Channel == assignment.Channel && x.Device == key)
            .Max(x => (DateTimeOffset?)x.ReceivedAt);
        var receiving = mapped && (role.IsPrimary ? workspace.Timing?.IsReceiving == true : support?.IsReceiving == true);
        var endpoint = connection.Source switch
        {
            TimingSourceType.Mt1Serial => connection.Port,
            TimingSourceType.TimyUsb => "USB",
            TimingSourceType.AlgeResults => "ALGE Results",
            _ => connection.SourceLabel
        };
        return new(role.Label, connection.SourceLabel, endpoint, assignment.Channel, receiving, last);
    }
}
