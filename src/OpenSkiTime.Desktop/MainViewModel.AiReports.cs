using System.Security.Cryptography;
using Avalonia.Threading;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    // Only the UI thread starts a read. Cleanup releases the reservation after disposing the device,
    // without waiting for the UI thread that may be shutting down the control host.
    private volatile TimingDeviceRead? _clientReportRead;

    private void CheckReportEndpoint(CaptureOptions options)
    {
        if (_clientReportRead is { } temporary && SameLocalTimingEndpoint(temporary.Options, options) ||
            _reportDeviceRead is { IsRunning: true } manual && SameLocalTimingEndpoint(manual.Options, options))
        { throw new DomainValidationException("Finish the temporary timing report device read first."); }
    }

    private async Task<IReadOnlyList<EvidenceTimestamp>> ReadReportEvidenceFromClientAsync(
        ReportDeviceRequest request, Task finish, CancellationToken ct)
    {
        var connection = request.Connection;
        var options = request.Options;
        CheckClientReplay(connection);
        await using var replay = connection.Source == TimingSourceType.ReplayFile
            ? new FileStream(connection.ReplayPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous) : null;
        if (replay is not null && (replay.Length > TimingDeviceRead.DefaultMaxBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(replay, ct)) != request.ReplayHash))
        { throw new SeriesConflictException(); }
        var read = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            CheckWindowForClient(request.Target, leaving: false);
            CheckDeviceEditors();
            if (_clientReportRead is not null || IsReportDeviceReading || !_reportDeviceStopping.IsCompleted ||
                !ReportDeviceReadTask.IsCompleted || !TimyIdentificationTask.IsCompleted || _openingTimingRun ||
                _signalMonitor is not null || _backupSignalMonitor is not null || _handSignalMonitor is not null ||
                Enum.GetValues<CaptureRole>().Select(Capture.RoleStatus).Any(x => x.Connecting || x.Stopping || x.SwitchPending))
            { throw new TimingBlockedException("Wait for the other device operation to finish."); }
            ValidateReportDeviceEndpoint(options);
            var source = TimingSourceFactory.Create(connection, options, _timingHttp, SavedAlgePassword, TimyName);
            try
            {
                var job = new TimingDeviceRead(source, request.Role, options, Clock);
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
            EnsureReportSettingsLoaded();
            var editing = WithReportDevices(new() { ChiefOfTiming = ReportDefaultChief.Values, Timekeeper = ReportDefaultTimekeeper.Values,
                ConnectionA = ReportDefaultConnectionA, ConnectionB = ReportDefaultConnectionB, Voice = ReportDefaultVoice },
                ReportDefaultDevices.Select(x => x.Values).ToArray());
            if (IsTimingDeviceLookupBusy || editing != _reportDefaults || _reportDefaults != change.Before)
            { throw new ControlException(ControlErrors.Blocked, "Finish editing timing report settings in OpenSkiTime first."); }
            _reportDefaults = _reportDefaultsStore.Save(change.After, change.Before);
            LoadReportDefaultsEditors(_reportDefaults);
            // The preference is local. Never trigger a desktop autosave of an agent's change into an event file.
            if (_reportDraft is not null)
            {
                _reportLoading = true;
                try
                {
                    _reportDraft = _reportDraft with { Defaults = _reportDefaults, Reviewed = false, CertifyFis = false };
                    ReportReviewed = false; ReportCertified = false;
                    NotifyReportDefaults();
                }
                finally { _reportLoading = false; }
            }
        });
    }

    private async Task<ReportCatalogue> RefreshReportCatalogueAsync(CancellationToken ct)
    {
        var devices = await new FisTimingDeviceClient(_informationHttp).GetAsync(_fisStore.ReadApiKey() ?? "", ct);
        var catalogue = new FisTimingDeviceCatalogue(Clock.GetUtcNow(), devices.ToArray());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || Requests is null || IsTimingDeviceLookupBusy) { throw new SeriesConflictException(); }
            _timingDeviceCache.Save(catalogue);
            ShowTimingDeviceCatalogue(catalogue);
        });
        return new(catalogue.RetrievedAt, catalogue.Devices);
    }
}
