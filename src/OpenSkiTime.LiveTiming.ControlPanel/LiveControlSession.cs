using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenSkiTime.LiveTiming.Client;

namespace OpenSkiTime.LiveTiming.ControlPanel;

public sealed partial class LiveControlSession : IAsyncDisposable
{
    private sealed class ChannelState(PublisherKind kind)
    {
        public PublisherKind Kind { get; } = kind;
        public PublisherProcess Process { get; set; } = new();
        public PublisherOptions? Options { get; set; }
        public string? CredentialTarget { get; set; }
        public string? SavedToken { get; set; }
        // The settings the channel was last started with; a race switch restarts a running channel with them.
        public LiveConnectionSettings? Settings { get; set; }
        // What the operator asked for, set under the gate: Start makes it true, Stop and Delete false. Health arrives
        // later from the worker, so a race switch right after Stop must not read Running from it.
        public bool Publishing { get; set; }
        public Guid? RadioRace { get; set; }
    }
    private readonly ChannelState[] _channels = [new(PublisherKind.Local), new(PublisherKind.Cloud), new(PublisherKind.FisHttps)];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid? _competitionId;
    private LiveSnapshot? _snapshot;
    private LivePreDraw? _preDraw;
    private string? _ledgerPipe;
    private LivePdfSelection? _pdfSelection;
    private long _lastSnapshotVersion = -1;
    private string _error = "";
    private int _announcementRequests;
    private bool _disposed;
    private readonly RadioSettingsStore _radioStore;
    private RadioProcess _radio = new();
    private RadioCompetitionSettings? _radioSettings;
    private RadioTarget[] _radioTargets = [];
    private bool _radioStarted;
    private Task? _radioStart;
    private bool _radioRestart;
    private IDisposable? _radioOwner;
    private string _radioError = "";
    private DateTimeOffset _radioRetry;
    private decimal _radioSaved;
    private DateTimeOffset _radioSavedAt;
    public LiveControlSession(RadioSettingsStore? radioStore = null) => _radioStore = radioStore ?? new(RadioSettingsStore.DefaultPath);
    /// <summary>Radio provider keys; Windows Credential Manager unless a test supplies another store.</summary>
    public Func<string, ICredentialStore> CredentialStore { get; init; } = target => new WindowsCredentialStore(target);
    public LiveSnapshot? Snapshot => Volatile.Read(ref _snapshot);
    public LivePreDraw? PreDraw => Volatile.Read(ref _preDraw);
    public Guid? CompetitionId => _competitionId;
    public RadioConfiguration? RadioConfiguration => Volatile.Read(ref _radioSettings)?.Configuration;
    /// <summary>A radio worker start is still connecting; the status loop applies settings saved meanwhile once it has.</summary>
    public bool RadioStartPending => Volatile.Read(ref _radioStart) is { IsCompleted: false };
    public ControlPanelOutput ReadState(Guid requestId = default) => new(requestId,
        _channels.Select(x => new LiveChannelHealth(x.Kind, x.Process.Health, x.Process.ProcessId)).ToArray(), _error, Radio: RadioHealth(),
        AnnouncementRequests: Volatile.Read(ref _announcementRequests), Review: CurrentReview());
    // Asks OpenSkiTime to open its announcement dialog; the next status line carries the request.
    public void RequestAnnouncements() => Interlocked.Increment(ref _announcementRequests);
    private RadioHealth RadioHealth()
    {
        var health = _radio.Health;
        return _radioError.Length > 0 ? health with { Error = _radioError } : health;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional live controls return a redacted error instead of crashing or exposing credentials.")]
    public async Task<ControlPanelOutput> ApplyAsync(ControlPanelInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) { throw new IOException("Live timing control panel is closing."); }
            if (input.SeriesId is { } series)
            {
                if (_series is not null && _series != series) { throw new LiveValidationException("The open series changed."); }
                _series = series;
            }
            if (input.Action == ControlPanelAction.Reviewed) { return await ReviewedAsync(input).ConfigureAwait(false); }
            // Activation must never move a running feed or change entry visibility. The desktop
            // also offers its fresh run through State, which may have arrived just before Activate.
            if (input.Action == ControlPanelAction.Activate && input.CompetitionId is { } target)
            {
                var same = target == _competitionId;
                var alreadyOffered = same && input.PreDraw is null && input.Snapshot is { } run &&
                    _snapshot?.Version == run.Version && _snapshot.Competition == run.Competition;
                if (!same && _channels.Any(x => x.Publishing) ||
                    !alreadyOffered && (input.Snapshot?.Version ?? input.PreDraw?.Version ?? -1) <= _lastSnapshotVersion ||
                    input.PreDraw is { } draw && (draw.EntriesPublished != (same && _preDraw?.EntriesPublished == true) ||
                        !draw.EntriesPublished && draw.Entries.Length != 0 || same && _snapshot is not null))
                { return ReadState(input.RequestId) with { ReviewChanged = true, Review = Describe(_form) }; }
            }
            if (input.Action is ControlPanelAction.Start or ControlPanelAction.Refresh && input.CompetitionId is { } prepared &&
                _competitionId != prepared && (input.Snapshot?.Version ?? input.PreDraw?.Version ?? -1) <= _lastSnapshotVersion)
            { throw new LiveValidationException("The selected live competition changed. Review it and try again."); }
            if (input.Action == ControlPanelAction.State && input.Settings is { } initial && _form is null)
            { SetForm(initial, false); }
            var restart = Array.Empty<(ChannelState Channel, LiveConnectionSettings Settings)>();
            if (input.PreDraw is { } preDraw && preDraw.Version > _lastSnapshotVersion)
            {
                preDraw.Validate();
                if (input.CompetitionId is not { } id) { throw new LiveValidationException("Competition identity missing."); }
                if (_competitionId != id) { restart = await SwitchCompetitionAsync(id).ConfigureAwait(false); }
                _ledgerPipe = input.LedgerPipe ?? _ledgerPipe;
                _preDraw = preDraw; _snapshot = null; _lastSnapshotVersion = preDraw.Version;
                foreach (var channel in _channels.Where(c => c.Kind is PublisherKind.Local or PublisherKind.Cloud))
                { channel.Process.OfferPreDraw(preDraw); }
            }
            if (input.Snapshot is { } snapshot && snapshot.Version > _lastSnapshotVersion)
            {
                snapshot.Validate();
                if (input.CompetitionId is null) { throw new LiveValidationException("Competition identity missing."); }
                if (_competitionId != input.CompetitionId) { restart = await SwitchCompetitionAsync(input.CompetitionId.Value).ConfigureAwait(false); }
                _ledgerPipe = input.LedgerPipe ?? _ledgerPipe;
                OfferSnapshot(snapshot);
            }
            if (restart.Length > 0) { await RestartAsync(restart).ConfigureAwait(false); }
            if (input.PdfSelection is { } documents && documents.CompetitionId == _competitionId)
            {
                _pdfSelection = documents;
                foreach (var channel in _channels.Where(x => x.Kind is PublisherKind.Local or PublisherKind.Cloud))
                { channel.Process.OfferDocuments(documents); }
            }
            if (input.Action == ControlPanelAction.Reset) { await ResetAsync().ConfigureAwait(false); _competitionId = null; _snapshot = null; _preDraw = null; _ledgerPipe = null; _error = ""; }
            // A prepared Start can have been queued before a client detached this feed. Only
            // an explicit reopen or operator Start with a newer projection lifts the fence.
            if (_detachedThrough is { } through && input.Snapshot is { } fresh && fresh.Version > through &&
                _competitionId == input.CompetitionId && (input.Action == ControlPanelAction.Activate ||
                input.Action == ControlPanelAction.Start && input.Channel == PublisherKind.FisHttps))
            { _detachedThrough = null; }
            if (input.Action is ControlPanelAction.State or ControlPanelAction.Activate or ControlPanelAction.Reset)
            { return ReadState(input.RequestId) with { Review = _lastReview = Describe(_form) }; }
            var selected = _channels.SingleOrDefault(x => x.Kind == input.Channel) ?? throw new LiveValidationException("Choose a live channel.");
            if (input.Action == ControlPanelAction.Start)
            {
                await StartChannelAsync(selected, input.Settings ?? throw new LiveValidationException("Connection settings missing.")).ConfigureAwait(false);
                selected.RadioRace = null;
            }
            else
            {
                var command = input.Action switch
                {
                    ControlPanelAction.Stop => "stop", ControlPanelAction.Refresh => "refresh",
                    ControlPanelAction.Delete => "delete", ControlPanelAction.DeleteAll => "delete-all",
                    _ => throw new LiveValidationException("Unknown live command.")
                };
                if (command != "refresh") { selected.Publishing = false; }
                await selected.Process.CommandAsync(command).ConfigureAwait(false);
            }
            _error = "";
        }
        catch (LiveValidationException ex) { _error = ex.Message; }
        catch (Exception) { _error = "Live timing control failed. Check settings and installed components, then press Start. Timing capture continues."; }
        finally { _gate.Release(); }
        return ReadState(input.RequestId);
    }
    private void OfferSnapshot(LiveSnapshot snapshot)
    {
        _snapshot = snapshot; _preDraw = null;
        _lastSnapshotVersion = snapshot.Version;
        foreach (var channel in _channels) { channel.Process.Offer(snapshot); }
        _radio.Offer(snapshot);
    }

    private async Task StartChannelAsync(ChannelState selected, LiveConnectionSettings settings)
    {
        var state = _snapshot;
        if (state is null && (_preDraw is null || selected.Kind == PublisherKind.FisHttps))
        { throw new LiveValidationException("Open a saved timing run in OpenSkiTime first."); }
        _ = TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone);
        if (selected.Kind == PublisherKind.FisHttps && _detachedThrough is not null)
        { throw new LiveValidationException("The competition changed. Reopen Live and start FIS again."); }
        if (selected.Kind == PublisherKind.FisHttps && state?.Competition.IsFis != true)
        { throw new LiveValidationException("FIS Live Timing requires a FIS competition."); }
        var options = Options(selected.Kind, settings, state?.Competition.Codex ?? "", _competitionId) with { LedgerPipe = _ledgerPipe, CompetitionId = _competitionId };
        if (selected.Options is not null && selected.Options != options)
        {
            await selected.Process.DisposeAsync().ConfigureAwait(false);
            selected.Process = new(); selected.SavedToken = null;
        }
        selected.Options = options;
        if (state is not null) { selected.Process.Offer(state); }
        else if (_preDraw is { } beforeDraw) { selected.Process.OfferPreDraw(beforeDraw); }
        if (selected.Kind is PublisherKind.Local or PublisherKind.Cloud && _pdfSelection is { } documentsForRace)
        { selected.Process.OfferDocuments(documentsForRace); }
        if (selected.Kind == PublisherKind.Cloud && OperatingSystem.IsWindows())
        {
            selected.CredentialTarget = "OpenSkiTime.LiveTiming:" + _competitionId!.Value.ToString("N") + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Endpoint)))[..16];
            if (selected.Process.ResumeSession is null && new WindowsCredentialStore(selected.CredentialTarget).Read() is { } saved)
            { selected.Process.ResumeSession = JsonSerializer.Deserialize<LiveSession>(saved, LiveJson.Options); }
            options = options with { PublisherKey = new WindowsCredentialStore(PublisherKeyCredential.Target(options.Endpoint)).Read() };
        }
        await selected.Process.StartAsync(Artifact("Worker"), options).ConfigureAwait(false);
        selected.Settings = settings;
        selected.Publishing = true;
    }
    // Switching the race keeps live timing on: the Local and Cloud channels that were publishing the previous race are
    // started again for the new one once its state has arrived. FIS Live Timing is an official feed, so it never moves to
    // another codex on its own: it stops and waits for Start.
    private async Task<(ChannelState Channel, LiveConnectionSettings Settings)[]> SwitchCompetitionAsync(Guid id)
    {
        var running = _competitionId is null ? [] : _channels
            .Where(x => x.Publishing && x.Settings is not null).ToArray();
        await ResetAsync().ConfigureAwait(false);
        if (running.Any(x => x.Kind == PublisherKind.FisHttps))
        { _error = "FIS Live Timing stopped with the race change. Press Start on the FIS card to publish this race."; }
        _competitionId = id;
        LoadRadio(id);
        return running.Where(x => x.Kind is PublisherKind.Local or PublisherKind.Cloud).Select(x => (x, x.Settings!)).ToArray();
    }
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "One channel that cannot follow the race must not stop the others.")]
    private async Task RestartAsync((ChannelState Channel, LiveConnectionSettings Settings)[] channels)
    {
        foreach (var (channel, settings) in channels)
        {
            try { await StartChannelAsync(channel, settings).ConfigureAwait(false); }
            catch (LiveValidationException ex) { _error = $"{Name(channel.Kind)} stopped with the race change: {ex.Message}"; }
            catch (Exception) { _error = $"{Name(channel.Kind)} could not follow the race change. Check settings and press Start."; }
        }
    }
    private static string Name(PublisherKind kind) => kind == PublisherKind.Local ? "Local" : "Cloud";
    private static PublisherOptions Options(PublisherKind kind, LiveConnectionSettings settings, string competitionCodex, Guid? competitionId)
    {
        if (kind is PublisherKind.Local or PublisherKind.Cloud || !settings.FisUseTcp)
        {
            var endpoint = kind == PublisherKind.Local ? settings.LocalEndpoint : kind == PublisherKind.Cloud ? settings.CloudEndpoint : settings.FisHttpsEndpoint;
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            { throw new LiveValidationException("Enter an HTTP or HTTPS endpoint without credentials in the URL."); }
            if (kind == PublisherKind.Local && (!uri.IsLoopback || uri.Scheme != "http")) { throw new LiveValidationException("Local URL must use loopback HTTP."); }
            if (kind == PublisherKind.FisHttps && uri.Scheme != "https") { throw new LiveValidationException("FIS HTTPS URL must use HTTPS."); }
        }
        if (settings.FisTcpPort is < 1 or > 65535) { throw new LiveValidationException("TCP port must be between 1 and 65535."); }
        if (kind == PublisherKind.FisHttps && settings.FisUseTcp && (string.IsNullOrWhiteSpace(settings.FisTcpHost) || settings.FisTcpHost.Any(char.IsWhiteSpace)))
        { throw new LiveValidationException("Enter a FIS TCP host name."); }
        return kind switch
        {
            PublisherKind.Local => new(kind, settings.LocalEndpoint, LocalServerAssembly: Artifact("Server")),
            PublisherKind.Cloud => new(kind, settings.CloudEndpoint),
            _ => new(settings.FisUseTcp ? PublisherKind.FisTcp : PublisherKind.FisHttps, settings.FisUseTcp ? settings.FisTcpHost : settings.FisHttpsEndpoint, settings.FisPassword, settings.FisTcpPort,
                FisCodex: FisCodexOverride(settings, competitionCodex, competitionId))
        };
    }
    // A codex typed in the panel (a FIS test event) replaces the competition's own for the FIS channel only. It is refused for
    // another competition than the one it was typed for: OpenSkiTime may switch the race while the panel starts, and its
    // results must not reach the previous race's codex. The competition's own codex is not passed on, so the publisher keeps
    // following the competition when its codex is corrected.
    private static string? FisCodexOverride(LiveConnectionSettings settings, string competitionCodex, Guid? competitionId)
    {
        var codex = settings.FisCodex?.Trim() ?? "";
        if (codex.Length == 0) { return null; }
        // Checked first, also when the other race's own codex is the one typed: the operator meant another race.
        if (settings.FisCodexCompetitionId is null || settings.FisCodexCompetitionId != competitionId)
        { throw new LiveValidationException("The live competition changed. Check the FIS codex and press Start again."); }
        if (codex == competitionCodex.Trim()) { return null; }
        if (!int.TryParse(codex, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
        { throw new LiveValidationException("Enter the FIS codex as a positive whole number."); }
        return codex;
    }
    public void RetainCredentials()
    {
        if (!_gate.Wait(0)) { return; }
        try
        {
            foreach (var channel in _channels)
            {
                if (channel.CredentialTarget is not { } target || !OperatingSystem.IsWindows()) { continue; }
                try
                {
                    if (channel.Process.ResumeSession is { } session && session.PublisherToken != channel.SavedToken)
                    { new WindowsCredentialStore(target).Save(JsonSerializer.Serialize(session, LiveJson.Options)); channel.SavedToken = session.PublisherToken; }
                    else if (channel.Process.ResumeSession is null && channel.SavedToken is not null)
                    { new WindowsCredentialStore(target).Remove(); channel.SavedToken = null; }
                }
                catch (IOException) { _error = "Cloud credential could not be retained. Publishing continues; restart may create a new URL."; }
            }
        }
        finally { _gate.Release(); }
    }
    private async Task ResetAsync()
    {
        _detachedThrough = null;
        _pdfSelection = null;
        await ResetRadioAsync().ConfigureAwait(false);
        _ledgerPipe = null;
        Volatile.Write(ref _radioSettings, null);
        foreach (var channel in _channels)
        {
            await channel.Process.DisposeAsync().ConfigureAwait(false);
            channel.Process = new(); channel.Options = null; channel.CredentialTarget = null; channel.SavedToken = null; channel.Publishing = false;
        }
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) { return; }
            _disposed = true;
            await ResetRadioAsync().ConfigureAwait(false);
            foreach (var channel in _channels) { await channel.Process.DisposeAsync().ConfigureAwait(false); }
        }
        finally { _gate.Release(); }
    }
    private void LoadRadio(Guid competitionId)
    {
        var settings = _radioStore.Read(competitionId);
        Volatile.Write(ref _radioSettings, settings);
        _radioSaved = settings.SpentUsd; _radioError = ""; _radioRetry = default;
    }
    private async Task ResetRadioAsync()
    {
        SaveSpend(force: true);
        await _radio.DisposeAsync().ConfigureAwait(false);
        SaveSpend(force: true);
        _radio = new(); _radioStarted = false; _radioStart = null; _radioRestart = false; _radioTargets = []; _radioError = "";
        _radioOwner?.Dispose(); _radioOwner = null;
    }
    // Spend survives panel restarts, so the hard budget stop cannot be bypassed by reopening the panel.
    private void SaveSpend(bool force)
    {
        var spent = _radio.Health.SpentUsd;
        if (_competitionId is not { } id || spent <= _radioSaved) { return; }
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _radioSavedAt < TimeSpan.FromSeconds(5) && _radio.Health.State != RadioState.BudgetExhausted) { return; }
        try { _radioStore.SaveSpend(id, spent); _radioSaved = spent; _radioSavedAt = now; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _radioError = "Radio spend could not be saved. " + ex.Message; }
    }

    /// <summary>Saves this competition's radio settings and restarts the radio with them.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional radio settings report a redacted error instead of crashing.")]
    public async Task<string> SaveRadioAsync(Guid competitionId, RadioConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await SaveRadioUnderGateAsync(competitionId, configuration, reviewed: false).ConfigureAwait(false);
        }
        catch (LiveValidationException ex) { return ex.Message; }
        catch (IOException ex) { return ex.Message; }
        catch (Exception) { return "Radio settings could not be saved. Timing capture and live publishing continue."; }
        finally { _gate.Release(); }
    }

    private async Task<string> SaveRadioUnderGateAsync(Guid competitionId, RadioConfiguration configuration, bool reviewed)
    {
        if (_competitionId is not { } id) { return "Open a saved timing run in OpenSkiTime first."; }
        // The form belongs to the competition it was loaded for; the race may have changed meanwhile.
        if (id != competitionId) { return "The competition changed. Check the radio settings of the current competition and save again."; }
        configuration.Validate();
        _radioStore.Save(id, configuration, reviewed ? RadioConfiguration : null);
        foreach (var channel in _channels) { channel.RadioRace = reviewed ? id : null; }
        SaveSpend(force: true);
        Volatile.Write(ref _radioSettings, new RadioCompetitionSettings(configuration, _radioSaved));
        _radioError = ""; _radioRetry = default;
        // A start still connecting is stopped by the status loop once it has connected, never awaited under the lock.
        if (_radioStart is { IsCompleted: false }) { _radioRestart = true; return ""; }
        if (_radio.IsConnected) { await _radio.StopAsync().ConfigureAwait(false); }
        _radioStarted = false; _radioTargets = [];
        return "";
    }

    /// <summary>
    /// Runs on the panel status loop. Radio runs while it is enabled for a channel whose publisher is running with a
    /// session. It never delays the publishers, and its failure leaves them untouched.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional radio control reports a redacted error instead of crashing.")]
    public async Task SyncRadioAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) { return; }
        try
        {
            if (_disposed || _competitionId is null || _snapshot is null || Volatile.Read(ref _radioSettings) is not { } settings) { return; }
            SaveSpend(force: false);
            var now = DateTimeOffset.UtcNow;
            var targets = RadioTargets.Select(settings.Configuration,
                _channels.Where(x => x.RadioRace is null || x.RadioRace == _competitionId)
                    .Select(x => (x.Kind, x.Process.Health, x.Options?.Endpoint, x.Process.ResumeSession)), now);
            // Starting a worker can take seconds; it runs outside the panel lock so channel commands are never delayed.
            if (_radioStart is { IsCompleted: false }) { return; }
            if (_radioStart is { } started)
            {
                _radioStart = null;
                if (started.Exception is not null) { _radioStarted = false; _radioError = "Race radio could not start. Check installed components; timing capture and live publishing continue."; }
            }
            if (_radioRestart)
            {
                // Settings were saved while this start was connecting: stop it, then start again with the saved settings.
                _radioRestart = false;
                if (_radio.IsConnected) { await _radio.StopAsync().ConfigureAwait(false); }
                _radioStarted = false; _radioTargets = [];
            }
            if (_radioStarted && !_radio.IsConnected) { _radioStarted = false; }
            if (targets.Length == 0)
            {
                // Also stops a worker that is still generating although no flag says so (for example after a failed save).
                if (_radioStarted || (_radio.IsConnected && _radio.Health.State is RadioState.Running or RadioState.Starting))
                { await _radio.StopAsync().ConfigureAwait(false); _radioStarted = false; }
                _radioTargets = [];
                // Ownership is released only after the worker reported its stop and that final spend is saved, so another
                // window taking over starts from the full spend.
                if (_radioOwner is not null && (!_radio.IsConnected || _radio.Health.State is RadioState.Stopped or RadioState.Error))
                { SaveSpend(force: true); _radioOwner.Dispose(); _radioOwner = null; }
                return;
            }
            if (!_radioStarted)
            {
                if (now < _radioRetry) { return; }
                _radioRetry = now + TimeSpan.FromSeconds(30);
                var config = settings.Configuration;
                // One radio per competition on this computer: two OpenSkiTime windows would otherwise share one budget twice.
                _radioOwner ??= _radioStore.TryOwn(_competitionId.Value)
                    ?? throw new LiveValidationException("Race radio for this competition is already running in another OpenSkiTime window on this computer.");
                // Under ownership, the saved spend is current: another window may have spent and saved since this one loaded it.
                _radioSaved = Math.Max(_radioSaved, _radioStore.Read(_competitionId.Value).SpentUsd);
                var llmKey = config.LlmProvider == RadioProviders.Simulation ? null : Key(config.LlmProvider);
                var ttsKey = config.TtsProvider == RadioProviders.Simulation ? null : Key(config.TtsProvider);
                var radio = _radio; var worker = Artifact("RadioWorker"); var options = new RadioWorkerOptions(config, _radioSaved, llmKey, ttsKey);
                _radioStart = Task.Run(() => radio.StartAsync(worker, options, targets));
                _radioStarted = true; _radioTargets = targets; _radioError = "";
            }
            else if (!targets.SequenceEqual(_radioTargets)) { await _radio.TargetsAsync(targets).ConfigureAwait(false); _radioTargets = targets; }
        }
        catch (LiveValidationException ex) { _radioError = ex.Message; }
        catch (PlatformNotSupportedException) { _radioError = "Race radio keys need Windows Credential Manager."; }
        catch (Exception) { _radioError = "Race radio could not start. Check installed components; timing capture and live publishing continue."; }
        finally { _gate.Release(); }
    }
    private string Key(string provider) => RadioKeyCredential.Read(provider, CredentialStore) is { Length: > 0 } key ? key
        : throw new LiveValidationException($"Save the {RadioKeyCredential.Label(provider)} key in OpenSkiTime Settings → Live timing to use the race radio.");

    private static string Artifact(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "LiveTiming", name, $"OpenSkiTime.LiveTiming.{name}.dll");
        if (!File.Exists(path)) { throw new IOException("Live timing component missing."); }
        return path;
    }
}
