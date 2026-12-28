using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.LiveTiming.Radio;

namespace OpenSkiTime.LiveTiming.ControlPanel;

public sealed partial class PanelViewModel(LiveControlSession session, PanelConnection? connection = null) : ObservableObject
{
    public PanelChannel[] Channels { get; } = [new("LOCAL", PublisherKind.Local), new("CLOUD", PublisherKind.Cloud), new("FIS", PublisherKind.FisHttps)];
    [ObservableProperty] private string _competition = "Waiting for a timing run";
    private string _operationError = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] private string _error = "";
    public bool HasError => !string.IsNullOrEmpty(Error);
    [ObservableProperty] private string _localEndpoint = "http://localhost:5078";
    [ObservableProperty] private string _cloudEndpoint = "https://live.openskiti.me";
    [ObservableProperty] private string _fisHttpsEndpoint = "https://livedata.fis-ski.com/al/";
    [ObservableProperty] private string _fisTcpHost = "livedata.fis-ski.com";
    [ObservableProperty] private int _fisTcpPort = 1550;
    [ObservableProperty] private string _fisPassword = "";
    [ObservableProperty] private bool _fisUseTcp;
    [ObservableProperty] private string _fisCodex = "";
    [ObservableProperty] private string _fisCodexNote = "";
    private Guid? _codexCompetition;
    private string _competitionCodex = "";
    [ObservableProperty] private string _timeZone = TimeZoneInfo.Local.Id;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _entriesPublished;
    [ObservableProperty] private bool _preDrawActive;
    [ObservableProperty] private bool _canRequestAnnouncements;
    private Guid? _entrySettingsCompetition;
    private bool _entryVisibilityPending;
    private bool _restoringEntryVisibility;

    partial void OnEntriesPublishedChanged(bool value)
    {
        if (_restoringEntryVisibility || !PreDrawActive || connection is null) { return; }
        _entryVisibilityPending = true;
        if (!Busy) { _ = ApplyEntryVisibilityAsync(); }
    }

    private async Task ApplyEntryVisibilityAsync()
    {
        Busy = true;
        try
        {
            while (_entryVisibilityPending && session.PreDraw is not null && _entrySettingsCompetition == session.CompetitionId)
            {
                _entryVisibilityPending = false;
                var competition = _entrySettingsCompetition;
                var settings = Settings();
                try
                {
                    var prepared = await connection!.PrepareAsync(settings with { ForCompetition = competition });
                    if (prepared.CompetitionId == competition && session.CompetitionId == competition)
                    {
                        var result = await session.ApplyAsync(prepared);
                        _operationError = result.Error;
                    }
                    else { _operationError = "The live competition changed. Check entry visibility for the current competition."; }
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or LiveValidationException)
                { _operationError = "Could not update entry visibility. Check the connection to OpenSkiTime and try again."; }

                if (!_entryVisibilityPending && session.PreDraw is { } current && current.EntriesPublished != settings.EntriesPublished)
                {
                    if (_operationError.Length == 0) { _operationError = "Could not update entry visibility. Try again."; }
                    RestoreEntryVisibility();
                }
                Update();
            }
        }
        finally { _entryVisibilityPending = false; Busy = false; }
    }

    private void RestoreEntryVisibility()
    {
        _restoringEntryVisibility = true;
        try { EntriesPublished = session.PreDraw?.EntriesPublished == true; }
        finally { _restoringEntryVisibility = false; }
    }
    public Window? Window { get; set; }
    // Race radio: optional, off by default and configured per competition.
    public RadioChoice[] RadioLlmChoices { get; } = RadioPrices.Llm.Select(x => new RadioChoice(x.Provider, x.Model, x.Provider switch
    {
        RadioProviders.OpenAi => "OpenAI " + x.Model, RadioProviders.Gemini => "Gemini " + x.Model, _ => "Simulation (offline, no cost)"
    })).ToArray();
    public RadioChoice[] RadioTtsChoices { get; } =
    [
        new(RadioProviders.Azure, "neural", "Azure AI Speech · fi-FI neural"), new(RadioProviders.Google, "chirp3-hd", "Google Chirp 3: HD · fi-FI"),
        new(RadioProviders.GoogleGemini, "gemini-3.8-flash-tts", "Google Gemini 3.8 Flash TTS (Vertex AI)"),
        new(RadioProviders.ElevenLabs, "eleven_v4", "ElevenLabs Eleven v4"),
        new(RadioProviders.ElevenLabs, "eleven_v4_turbo", "ElevenLabs Eleven v4 Turbo (faster)"),
        new(RadioProviders.OpenAi, "gpt-4o-mini-tts", "OpenAI gpt-4o-mini-tts"), new(RadioProviders.Simulation, "simulation", "Simulation (offline tones, no cost)")
    ];
    [ObservableProperty] private bool _radioLocal;
    [ObservableProperty] private bool _radioCloud;
    [ObservableProperty] private decimal? _radioBudget = 5m;
    [ObservableProperty] private RadioChoice? _radioLlm;
    [ObservableProperty] private bool _radioCuration = true;
    [ObservableProperty] private RadioChoice? _radioTts;
    [ObservableProperty] private string _radioRegion = "westeurope";
    [ObservableProperty] private string _radioVoiceA = "";
    [ObservableProperty] private string _radioVoiceB = "";
    [ObservableProperty] private string _radioContext = "";
    [ObservableProperty] private string _radioNotes = "";
    [ObservableProperty] private string _radioLexicon = "";
    [ObservableProperty] private string _radioMusicFolder = "";
    [ObservableProperty] private string _radioMusic = "";
    [ObservableProperty] private string _radioStatus = "Off";
    [ObservableProperty] private string _radioDetail = "Enable the radio for Local or Cloud in Race radio settings.";
    [ObservableProperty] private string _radioSpend = "";
    [ObservableProperty] private string _radioIndicator = "#94A3B8";
    [ObservableProperty] private string _radioSaveStatus = "";
    [ObservableProperty] private bool _radioReady;
    // Not a competition ID, so the first update shows the defaults.
    private Guid? _radioCompetition = Guid.Empty;
    private RadioConfiguration? _loadedRadio;
    private bool _radioEditing;
    private bool _loadingRadio;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(RadioLocal) or nameof(RadioCloud) or nameof(RadioBudget) or nameof(RadioLlm) or
            nameof(RadioTts) or nameof(RadioCuration) or nameof(RadioRegion) or nameof(RadioVoiceA) or nameof(RadioVoiceB) or
            nameof(RadioContext) or nameof(RadioNotes) or nameof(RadioLexicon) or nameof(RadioMusicFolder))
        {
            if (_loadingRadio) { return; }
            _radioEditing = true;
        }
        else if (e.PropertyName is not (nameof(LocalEndpoint) or nameof(CloudEndpoint) or nameof(FisHttpsEndpoint) or
            nameof(FisTcpHost) or nameof(FisTcpPort) or nameof(FisPassword) or nameof(FisUseTcp) or nameof(FisCodex) or
            nameof(TimeZone) or nameof(EntriesPublished))) { return; }
        session.SetForm(Settings(), _radioEditing);
    }

    public void Initialize(LiveConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LocalEndpoint = settings.LocalEndpoint; CloudEndpoint = settings.CloudEndpoint; FisHttpsEndpoint = settings.FisHttpsEndpoint;
        FisTcpHost = settings.FisTcpHost; FisTcpPort = settings.FisTcpPort; FisPassword = settings.FisPassword; FisUseTcp = settings.FisUseTcp; TimeZone = settings.TimeZone;
        session.SetForm(Settings(), _radioEditing);
    }
    // Only a codex the operator typed travels, as a test codex tied to its competition. The codex shown from the competition
    // is not sent: Start reads it from the fresh snapshot, so a correction or another race that arrives meanwhile is followed.
    private LiveConnectionSettings Settings()
    {
        var codex = FisCodex.Trim();
        var test = codex == _competitionCodex ? "" : codex;
        return new(LocalEndpoint, CloudEndpoint, FisHttpsEndpoint, FisTcpHost, FisTcpPort, FisPassword, FisUseTcp, TimeZone, EntriesPublished,
            test, test.Length == 0 ? null : _codexCompetition);
    }
    // The codex comes from the competition. A typed codex (a FIS test event) stays until another competition opens, which
    // starts from its own codex again, so a test codex never carries over to the next race.
    private void UpdateFisCodex()
    {
        var codex = session.Snapshot?.Competition.Codex ?? session.PreDraw?.Competition.Codex ?? "";
        if (_codexCompetition != session.CompetitionId) { _codexCompetition = session.CompetitionId; FisCodex = codex; }
        else if (codex != _competitionCodex && FisCodex.Trim() == _competitionCodex) { FisCodex = codex; }
        _competitionCodex = codex;
        UpdateFisCodexNote();
    }
    partial void OnFisCodexChanged(string value) => UpdateFisCodexNote();
    private void UpdateFisCodexNote()
    {
        var codex = FisCodex.Trim();
        FisCodexNote = codex.Length == 0 || codex == _competitionCodex ? ""
            : _competitionCodex.Length == 0 ? "Test codex: the competition has no codex."
            : $"Test codex: publishes to {codex}, not to the competition's codex {_competitionCodex}.";
    }
    public void Update()
    {
        var state = session.ReadState(); Error = connection is null && session.Snapshot is null
            ? "Open a saved timing run in OpenSkiTime and use its Live timing button to connect this panel."
            : _operationError.Length > 0 ? _operationError : state.Error;
        if (_entrySettingsCompetition != session.CompetitionId)
        {
            _entrySettingsCompetition = session.CompetitionId;
            _entryVisibilityPending = false;
            RestoreEntryVisibility();
        }
        else if (!Busy) { RestoreEntryVisibility(); }
        PreDrawActive = session.PreDraw is not null;
        CanRequestAnnouncements = connection is not null && session.CompetitionId is not null;
        UpdateFisCodex();
        Competition = session.Snapshot is { } snapshot ? $"{snapshot.Competition.Name}  /  Run {snapshot.CurrentRun}" : session.PreDraw is { } preDraw ? $"{preDraw.Competition.Name}  /  Start list not drawn yet" : "Waiting for a timing run";
        foreach (var channel in Channels)
        {
            channel.CanPublish = !PreDrawActive || channel.IsStandalone;
            channel.Update(state.Channels.Single(x => x.Kind == channel.Kind));
        }
        // Identity and settings are taken together: a competition whose settings are still loading is retried next tick.
        if ((session.CompetitionId != _radioCompetition || !_radioEditing && session.RadioConfiguration != _loadedRadio)
            && (session.CompetitionId is null || session.RadioConfiguration is not null))
        { _radioCompetition = session.CompetitionId; LoadRadio(session.RadioConfiguration); }
        session.SetForm(Settings(), _radioEditing);
        UpdateRadio(state.Radio ?? new RadioHealth(RadioState.Stopped));
    }
    private void LoadRadio(RadioConfiguration? configuration)
    {
        _loadingRadio = true;
        _loadedRadio = configuration;
        _radioEditing = false;
        RadioReady = configuration is not null;
        var c = configuration ?? new RadioConfiguration();
        RadioLocal = c.LocalEnabled; RadioCloud = c.CloudEnabled; RadioBudget = c.BudgetUsd; RadioCuration = c.Curation;
        RadioLlm = RadioLlmChoices.FirstOrDefault(x => x.Provider == c.LlmProvider && (x.Model == c.LlmModel || c.LlmProvider == RadioProviders.Simulation)) ?? RadioLlmChoices[0];
        RadioTts = RadioTtsChoices.FirstOrDefault(x => x.Provider == c.TtsProvider && x.Model == c.TtsModel)
            ?? RadioTtsChoices.FirstOrDefault(x => x.Provider == c.TtsProvider) ?? RadioTtsChoices[0];
        RadioRegion = c.TtsRegion; RadioVoiceA = c.VoiceA; RadioVoiceB = c.VoiceB;
        RadioContext = c.EventContext; RadioNotes = c.CurationNotes; RadioLexicon = c.Lexicon; RadioMusicFolder = c.MusicFolder; RadioSaveStatus = "";
        _loadingRadio = false;
    }
    private void UpdateRadio(RadioHealth health)
    {
        var enabled = session.RadioConfiguration is { } c && (c.LocalEnabled || c.CloudEnabled);
        RadioStatus = !enabled ? "Off" : health.State switch
        {
            RadioState.Stopped => "Waiting", RadioState.BudgetExhausted => "Budget reached", _ => health.State.ToString()
        };
        RadioIndicator = !enabled || health.State == RadioState.Stopped ? "#94A3B8" : health.State == RadioState.Running ? "#16A34A" : "#DC2626";
        var last = health.LastClipAt is { } at ? $"Last clip {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · {health.LastClipHost}" : "No clips yet";
        RadioDetail = !enabled ? "Enable the radio for Local or Cloud in Race radio settings."
            : health.Error is { Length: > 0 } error ? error
            : health.State == RadioState.Stopped ? "Starts when an enabled Local or Cloud channel is running."
            : $"{last} · queue {health.QueueDepth.ToString(CultureInfo.InvariantCulture)}" + (health.Mode.Length > 0 ? " · " + health.Mode : "")
                + (health.Phase is { } phase ? " · " + phase : "");
        var folder = session.RadioConfiguration?.MusicFolder ?? "";
        RadioMusic = !enabled || folder.Length == 0 || health.State == RadioState.Stopped ? ""
            : health.MusicTracks > 0 ? $"Music: {health.MusicTracks.ToString(CultureInfo.InvariantCulture)} tracks"
            : "Music: no playable MP3 files in the music folder (see the radio log).";
        RadioSpend = health.BudgetUsd > 0 || health.SpentUsd > 0
            ? $"Spent {health.SpentUsd.ToString("0.000", CultureInfo.InvariantCulture)} of {health.BudgetUsd.ToString("0.00", CultureInfo.InvariantCulture)} USD"
            : "";
    }
    [RelayCommand]
    private async Task SaveRadioAsync()
    {
        var configuration = new RadioConfiguration
        {
            LocalEnabled = RadioLocal, CloudEnabled = RadioCloud, BudgetUsd = RadioBudget ?? 0m, Curation = RadioCuration,
            LlmProvider = RadioLlm?.Provider ?? RadioProviders.Simulation, LlmModel = RadioLlm?.Model ?? "simulation",
            TtsProvider = RadioTts?.Provider ?? RadioProviders.Simulation, TtsModel = RadioTts?.Model ?? "", TtsRegion = RadioRegion.Trim(),
            VoiceA = RadioVoiceA.Trim(), VoiceB = RadioVoiceB.Trim(), EventContext = RadioContext, CurationNotes = RadioNotes, Lexicon = RadioLexicon,
            MusicFolder = RadioMusicFolder.Trim()
        };
        if (_radioCompetition is not { } competition || competition == Guid.Empty) { RadioSaveStatus = "Open a saved timing run in OpenSkiTime first."; return; }
        var error = await Task.Run(() => session.SaveRadioAsync(competition, configuration));
        if (error.Length == 0) { _radioEditing = false; _loadedRadio = configuration; session.SetForm(Settings(), false); }
        RadioSaveStatus = error.Length == 0 ? "Radio settings saved for this competition." : error;
    }
    [RelayCommand]
    private async Task ControlAsync(PanelChannelAction action)
    {
        if (Busy) { return; }
        Busy = true; _operationError = "";
        try
        {
            var settings = Settings();
            ControlPanelInput? prepared = null;
            if (action.Action is ControlPanelAction.Start or ControlPanelAction.Refresh && connection is not null)
            { prepared = await connection.PrepareAsync(settings with { ForCompetition = _entrySettingsCompetition }); }
            var result = await Task.Run(() => session.ApplyAsync(new(Guid.NewGuid(), action.Action, prepared?.CompetitionId,
                prepared?.Snapshot, action.Kind, settings, PreDraw: prepared?.PreDraw, LedgerPipe: prepared?.LedgerPipe)));
            _operationError = result.Error; Update();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or LiveValidationException)
        { _operationError = "Could not obtain current timing state. Check the selected run and time zone, then try again."; Error = _operationError; }
        finally
        {
            if (_entryVisibilityPending) { await ApplyEntryVisibilityAsync(); }
            else { Busy = false; }
        }
    }
    // OpenSkiTime owns the announcement history in the series file, so it opens the dialog and saves the changes.
    [RelayCommand]
    private void RequestAnnouncements()
    {
        if (CanRequestAnnouncements) { session.RequestAnnouncements(); }
    }
    [RelayCommand]
    private async Task CopyUrlAsync(PanelChannel channel)
    {
        if (Window?.Clipboard is { } clipboard && !string.IsNullOrEmpty(channel.PublicUrl)) { await clipboard.SetTextAsync(channel.PublicUrl); }
    }
    [RelayCommand]
    private static void OpenUrl(PanelChannel channel)
    {
        if (Uri.TryCreate(channel.PublicUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
    }
}
public sealed record PanelChannelAction(PublisherKind Kind, ControlPanelAction Action);
public sealed record RadioChoice(string Provider, string Model, string Label)
{
    public override string ToString() => Label;
}
public sealed partial class PanelChannel(string label, PublisherKind kind) : ObservableObject
{
    public string Label { get; } = label;
    public PublisherKind Kind { get; } = kind;
    public bool IsStandalone => Kind is PublisherKind.Local or PublisherKind.Cloud;
    public bool HasPublicUrl => IsStandalone && !string.IsNullOrEmpty(PublicUrl);
    public PanelChannelAction Start { get; } = new(kind, ControlPanelAction.Start);
    public PanelChannelAction Stop { get; } = new(kind, ControlPanelAction.Stop);
    public PanelChannelAction Refresh { get; } = new(kind, ControlPanelAction.Refresh);
    public PanelChannelAction Delete { get; } = new(kind, ControlPanelAction.Delete);
    public PanelChannelAction DeleteAll { get; } = new(kind, ControlPanelAction.DeleteAll);
    [ObservableProperty] private bool _canPublish = true;
    [ObservableProperty] private string _status = "Stopped";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPublicUrl))] private string _publicUrl = "";
    [ObservableProperty] private string _expiration = "";
    [ObservableProperty] private string _indicatorColor = "#94A3B8";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasServerLoad))] private string _serverLoad = "";
    public bool HasServerLoad => ServerLoad.Length > 0;
    public void Update(LiveChannelHealth channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var h = channel.Health;
        ServerLoad = h.Server is { } server ? Load(server, h.RoundTripMs) : "";
        Status = h.State.ToString(); PublicUrl = h.PublicUrl ?? "";
        Expiration = h.ExpiresAt is { } expiry ? "Expires " + expiry.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) : "";
        Detail = h.Error ?? h.Notice ?? (h.LastSuccessfulPublish is { } last ? "Last published " + last.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "Ready to start");
        IndicatorColor = h.State == PublisherState.Stopped ? "#94A3B8" : h.State == PublisherState.Running ? "#16A34A" : "#DC2626";
    }
    /// <summary>Viewers, server response times and resources, so the operator sees the bottleneck when many people follow.</summary>
    public static string Load(LiveServerStats s, int? roundTripMs)
    {
        ArgumentNullException.ThrowIfNull(s);
        var c = CultureInfo.InvariantCulture;
        string Ms(double value) => value.ToString(value < 10 ? "0.0" : "0", c) + " ms";
        static string Size(long bytes) => bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture) + " MB";
        var v = s.Viewers; var r = s.Responses; var m = s.Resources;
        return string.Join(Environment.NewLine,
            $"Viewers {v.Current.ToString(c)} now · last {v.WindowMinutes.ToString(c)} min: min {v.Min.ToString(c)}, avg {v.Average.ToString("0.0", c)}, max {v.Max.ToString(c)} · {s.ServerViewers.ToString(c)} on the server",
            (r.Count == 0 ? $"No requests in the last {r.WindowMinutes.ToString(c)} min"
                : $"Response avg {Ms(r.AverageMs)}, p95 {Ms(r.P95Ms)}, max {Ms(r.MaxMs)} ({r.Count.ToString(c)} requests, {r.WindowMinutes.ToString(c)} min)")
                + (roundTripMs is { } trip ? $" · round trip {trip.ToString(c)} ms" : ""),
            $"CPU {m.CpuPercent.ToString("0.0", c)} % of {m.Processors.ToString(c)} cores · memory {Size(m.WorkingSetBytes)} (heap {Size(m.GcHeapBytes)}) of {Size(m.MemoryLimitBytes)}"
                + $" · queued work {m.ThreadPoolQueue.ToString(c)} · {s.At.ToLocalTime().ToString("HH:mm:ss", c)}");
    }
}
