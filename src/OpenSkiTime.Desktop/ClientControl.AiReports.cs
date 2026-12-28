using System.Security.Cryptography;
using Avalonia.Threading;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;

namespace OpenSkiTime.Desktop;

public sealed partial class ClientControl
{
    // Only the UI thread starts a read. Cleanup releases the reservation after disposing the device,
    // without waiting for the UI thread that may be shutting down the control host.
    internal volatile TimingDeviceRead? _clientReportRead;

    internal void CheckReportEndpoint(CaptureOptions options)
    {
        if (_clientReportRead is { } temporary && TimingViewModel.SameLocalTimingEndpoint(temporary.Options, options) ||
            Views.TimingReport._reportDeviceRead is { IsRunning: true } manual && TimingViewModel.SameLocalTimingEndpoint(manual.Options, options))
        { throw new DomainValidationException("Finish the temporary timing report device read first."); }
    }

    private async Task<IReadOnlyList<EvidenceTimestamp>> ReadReportEvidenceFromClientAsync(
        ReportDeviceRequest request, Task finish, CancellationToken ct)
    {
        var connection = request.Connection;
        var options = request.Options;
        Views.Timing.CheckClientReplay(connection);
        await using var replay = connection.Source == TimingSourceType.ReplayFile
            ? new FileStream(connection.ReplayPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous) : null;
        if (replay is not null && (replay.Length > TimingDeviceRead.DefaultMaxBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(replay, ct)) != request.ReplayHash))
        { throw new SeriesConflictException(); }
        var read = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            CheckWindowForClient(request.Target, leaving: false);
            Views.Timing.CheckDeviceEditors();
            if (_clientReportRead is not null || Views.TimingReport.IsReportDeviceReading || !Views.TimingReport._reportDeviceStopping.IsCompleted ||
                !Views.TimingReport.ReportDeviceReadTask.IsCompleted || !Views.TimingSettings.TimyIdentificationTask.IsCompleted || Views.Timing._openingTimingRun ||
                Views.Timing._signalMonitor is not null || Views.Timing._backupSignalMonitor is not null || Views.Timing._handSignalMonitor is not null ||
                Enum.GetValues<CaptureRole>().Select(Views.Timing.Capture.RoleStatus).Any(x => x.Connecting || x.Stopping || x.SwitchPending))
            { throw new TimingBlockedException("Wait for the other device operation to finish."); }
            Views.TimingReport.ValidateReportDeviceEndpoint(options);
            var source = TimingSourceFactory.Create(connection, options, Views.Timing._timingHttp, TimingViewModel.SavedAlgePassword, Views.TimingSettings.TimyName);
            try
            {
                var job = new TimingDeviceRead(source, request.Role, options, Views.Window.Clock);
                job.Start();
                return _clientReportRead = job;
            }
            catch { _ = source.DisposeAsync().AsTask(); throw; }
        }, DispatcherPriority.Normal, ct);
        try
        {
            await using (read)
            {
                await Task.WhenAny(read.Completion, finish, Task.Delay(TimeSpan.FromSeconds(90), ct)).ConfigureAwait(false);
                await read.StopAsync();
                ct.ThrowIfCancellationRequested();
                if (read.Fault is not null || read.Truncated) { throw new TimingBlockedException("Incomplete timing device read."); }
                var endpoint = request.ReplayHash is { } hash ? "replay-sha256-" + hash : options.Endpoint;
                return DeviceEvidence.ToEvidence(read.Decode(new AlgeDecoderFactory()), DeviceEvidence.Provenance(options.Device, endpoint)).Evidence;
            }
        }
        finally { _clientReportRead = null; }
    }

    private async Task SetReportDefaultsFromClientAsync(ReportSettingsChange change, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            CheckWindowForClient(change.Target, leaving: false);
            Views.Settings.EnsureReportSettingsLoaded();
            var editing = SettingsViewModel.WithReportDevices(new() { ChiefOfTiming = Views.Settings.ReportDefaultChief.Values, Timekeeper = Views.Settings.ReportDefaultTimekeeper.Values,
                ConnectionA = Views.Settings.ReportDefaultConnectionA, ConnectionB = Views.Settings.ReportDefaultConnectionB, Voice = Views.Settings.ReportDefaultVoice },
                Views.Settings.ReportDefaultDevices.Select(x => x.Values).ToArray());
            if (Views.Settings.IsTimingDeviceLookupBusy || editing != Views.Settings._reportDefaults || Views.Settings._reportDefaults != change.Before)
            { throw new ControlException(ControlErrors.Blocked, "Finish editing timing report settings in OpenSkiTime first."); }
            Views.Settings._reportDefaults = Views.Settings._reportDefaultsStore.Save(change.After, change.Before);
            Views.Settings.LoadReportDefaultsEditors(Views.Settings._reportDefaults);
            // The preference is local. Never trigger a desktop autosave of an agent's change into an event file.
            if (Views.TimingReport._reportDraft is not null)
            {
                Views.TimingReport._reportLoading = true;
                try
                {
                    Views.TimingReport._reportDraft = Views.TimingReport._reportDraft with { Defaults = Views.Settings._reportDefaults, Reviewed = false, CertifyFis = false };
                    Views.TimingReport.ReportReviewed = false; Views.TimingReport.ReportCertified = false;
                    Views.TimingReport.NotifyReportDefaults();
                }
                finally { Views.TimingReport._reportLoading = false; }
            }
        });
    }

    private async Task<ReportCatalogue> RefreshReportCatalogueAsync(CancellationToken ct)
    {
        var devices = await new FisTimingDeviceClient(Views.RaceSetup._informationHttp).GetAsync(Views.Competitors._fisStore.ReadApiKey() ?? "", ct);
        var catalogue = new FisTimingDeviceCatalogue(Views.Window.Clock.GetUtcNow(), devices.ToArray());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (Views.Edits._disposed || Requests is null || Views.Settings.IsTimingDeviceLookupBusy) { throw new SeriesConflictException(); }
            Views.Settings._timingDeviceCache.Save(catalogue);
            Views.Settings.ShowTimingDeviceCatalogue(catalogue);
        });
        return new(catalogue.RetrievedAt, catalogue.Devices);
    }
}
