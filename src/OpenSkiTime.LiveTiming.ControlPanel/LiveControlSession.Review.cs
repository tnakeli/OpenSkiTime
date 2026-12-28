using System.Globalization;
using OpenSkiTime.LiveTiming.Client;

namespace OpenSkiTime.LiveTiming.ControlPanel;

public sealed partial class LiveControlSession
{
    private sealed record Form(LiveConnectionSettings Settings, bool RadioEditing);
    private volatile Form? _form;
    private volatile LiveReview? _lastReview;
    private readonly Guid _panel = Guid.NewGuid();
    private Guid? _series;
    private long? _detachedThrough;

    // Written by the panel's UI thread. The password stays in this process on client requests.
    internal void SetForm(LiveConnectionSettings settings, bool radioEditing) => _form = new(settings, radioEditing);

    private LiveReview? CurrentReview()
    {
        if (!_gate.Wait(0)) { return _lastReview; }
        try { return _lastReview = Describe(_form); }
        finally { _gate.Release(); }
    }

    private static string? Address(string endpoint, bool tcp, int port)
    {
        if (tcp)
        {
            return Uri.CheckHostName(endpoint) == UriHostNameType.Unknown || port is < 1 or > 65535
                ? null : FormattableString.Invariant($"tcp://{endpoint}:{port}");
        }
        // Never put credentials, query strings or fragments on a card or a client connection.
        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            !endpoint.Any(char.IsControl) ? endpoint : null;
    }

    private LiveReview? Describe(Form? form)
    {
        if (form is null || _series is not { } series || _competitionId is not { } race ||
            RadioConfiguration is not { } radio || _disposed) { return null; }
        var settings = form.Settings;
        var codex = _snapshot?.Competition.Codex.Trim();
        LiveBinding Binding(PublisherKind kind, string endpoint, bool tcp = false)
        {
            var channel = _channels.Single(x => x.Kind == kind);
            var active = channel.Options;
            var fis = kind == PublisherKind.FisHttps;
            var nextCodex = string.IsNullOrWhiteSpace(settings.FisCodex) ? codex :
                settings.FisCodexCompetitionId == race ? settings.FisCodex.Trim() : null;
            return new(Address(endpoint, tcp, settings.FisTcpPort),
                active is null ? null : Address(active.Endpoint, active.Kind == PublisherKind.FisTcp, active.TcpPort),
                channel.Publishing, channel.Process.ResumeSession?.SessionId,
                fis && _detachedThrough is null && int.TryParse(nextCodex, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? nextCodex : null,
                fis && active is not null ? active.FisCodex ?? codex : null);
        }
        return new(_panel, series, race, _preDraw is not null, _preDraw?.EntriesPublished == true, settings.TimeZone,
            Binding(PublisherKind.Local, settings.LocalEndpoint), Binding(PublisherKind.Cloud, settings.CloudEndpoint),
            Binding(PublisherKind.FisHttps, settings.FisUseTcp ? settings.FisTcpHost : settings.FisHttpsEndpoint, settings.FisUseTcp),
            radio, form.RadioEditing);
    }

    // Runs inside the same gate as panel clicks, worker starts, automatic race switches and radio changes.
    // Review before offering ANY state. In particular a rejected entry list must never reach an existing worker.
    private async Task<ControlPanelOutput> ReviewedAsync(ControlPanelInput input)
    {
        var form = _form;
        var current = Describe(form);
        ControlPanelOutput Changed() => ReadState(input.RequestId) with
        { Error = "Live settings changed. Check the current race and channels.", ReviewChanged = true, Review = current };
        if (input.Instruction is not { } command || current is null || current != command.Expected ||
            input.CompetitionId != current.Competition || input.Settings is not null ||
            input.PdfSelection is not null || input.PreDraw is not null && command.Action is not (LiveAction.Entries or LiveAction.Start or LiveAction.Refresh))
        { return Changed(); }

        if (input.Snapshot is { } snapshot)
        {
            if (command.Action is not (LiveAction.Start or LiveAction.Refresh) || input.PreDraw is not null ||
                _snapshot is null || snapshot.Version <= _lastSnapshotVersion ||
                snapshot.Competition.Codex != _snapshot.Competition.Codex || snapshot.Competition.IsFis != _snapshot.Competition.IsFis)
            { return Changed(); }
            snapshot.Validate();
        }
        if (input.PreDraw is { } entries)
        {
            var visibility = command.Action == LiveAction.Entries ? command.Entries : current.Entries;
            if (_preDraw is null || entries.Version <= _lastSnapshotVersion || entries.Competition != _preDraw.Competition ||
                visibility != entries.EntriesPublished || !entries.EntriesPublished && entries.Entries.Length != 0) { return Changed(); }
            entries.Validate();
        }
        void OfferProjection()
        {
            if (input.Snapshot is { } timed) { OfferSnapshot(timed); }
            if (input.PreDraw is not { } state) { return; }
            _lastSnapshotVersion = state.Version;
            _preDraw = state;
            foreach (var channel in _channels.Where(c => c.Kind is PublisherKind.Local or PublisherKind.Cloud))
            { channel.Process.OfferPreDraw(state); }
        }
        switch (command.Action)
        {
            case LiveAction.Check:
                break;
            case LiveAction.DetachFis:
                // Release the old official feed before committing a change to its destination.
                // A fresh start is required even if the codex correction itself later fails.
                var fis = _channels.Single(x => x.Kind == PublisherKind.FisHttps);
                _detachedThrough = Math.Max(input.DetachThrough ?? -1, _lastSnapshotVersion);
                fis.Publishing = false;
                await fis.Process.DisposeAsync().ConfigureAwait(false);
                fis.Process = new PublisherProcess();
                fis.Settings = null;
                fis.Options = null;
                break;
            case LiveAction.Entries:
                if (input.PreDraw is null) { return Changed(); }
                OfferProjection();
                break;
            case LiveAction.Radio:
                if (current.RadioEditing || command.Radio is not { } radio || radio.TtsRegion != current.Radio.TtsRegion)
                { return Changed(); }
                radio.ValidateModels();
                var error = await SaveRadioUnderGateAsync(current.Competition, radio, reviewed: true).ConfigureAwait(false);
                if (error.Length > 0) { throw new LiveValidationException(error); }
                break;
            default:
                var selected = _channels.SingleOrDefault(x => x.Kind == command.Channel);
                if (selected is null) { return Changed(); }
                var binding = current.Binding(selected.Kind);
                if (command.Action == LiveAction.Start)
                {
                    if (binding.Address is null || selected.Kind == PublisherKind.FisHttps && binding.Codex is null)
                    { return Changed(); }
                    // Snapshot, form and destination are exactly those read above. A later change of race
                    // may carry results forward, never this competition's radio budget.
                    OfferProjection();
                    await StartChannelAsync(selected, form!.Settings).ConfigureAwait(false);
                    selected.RadioRace = current.Competition;
                }
                else
                {
                    if (binding.ActiveAddress is null || command.Action == LiveAction.Refresh && !selected.Publishing ||
                        command.Action is LiveAction.Delete or LiveAction.DeleteAll && (selected.Kind == PublisherKind.FisHttps || binding.Session is null))
                    { return Changed(); }
                    if (command.Action == LiveAction.Refresh)
                    {
                        OfferProjection();
                        await selected.Process.CommandAsync("refresh").ConfigureAwait(false);
                    }
                    else if (command.Action == LiveAction.Stop)
                    {
                        selected.Publishing = false;
                        await selected.Process.CommandAsync("stop").ConfigureAwait(false);
                    }
                    else if (command.Action is LiveAction.Delete or LiveAction.DeleteAll && binding.Session is { } id)
                    {
                        selected.Publishing = false;
                        await selected.Process.DeleteSessionAsync(id, command.Action == LiveAction.DeleteAll).ConfigureAwait(false);
                    }
                    else { return Changed(); }
                }
                break;
        }
        _error = "";
        return ReadState(input.RequestId) with { Review = _lastReview = Describe(_form) };
    }
}
