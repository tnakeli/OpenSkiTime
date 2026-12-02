using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenSkiTime.LiveTiming.Publishing;

public sealed partial class StandalonePublisher
{
    public const string PreDrawUnsupported = "This server cannot publish before the draw. Update the live timing server or publish after saving the start list.";
    private bool _newSession;
    private Func<Guid, bool, LivePublicationAction, string?, CancellationToken, Task<LivePublicationState>>? _ledger;

    public void UsePublicationLedger(Func<Guid, bool, LivePublicationAction, string?, CancellationToken, Task<LivePublicationState>> ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        _ledger = ledger;
    }

    private Task<LivePublicationState> RecordAsync(LivePublicationAction action, string? snapshot, CancellationToken ct)
        => (_ledger ?? throw new LiveValidationException("Open live timing from the competition to publish before the draw."))
            (Session!.SessionId, _newSession, action, snapshot, ct);

    private sealed record ServerHealth(string[]? Capabilities, string? InstanceId);

    public async Task<bool> PublishPreDrawAsync(LivePreDraw state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Validate();
        using var health = await SendAsync(token => _http.GetAsync("health", token), ct);
        if (health.StatusCode == HttpStatusCode.NotFound) { throw new LiveValidationException(PreDrawUnsupported); }
        Ensure(health);
        var capability = await health.Content.ReadFromJsonAsync<ServerHealth>(LiveJson.Options, ct);
        if (capability?.InstanceId is not { Length: > 0 } instance || capability.Capabilities?.Contains(LivePreDraw.Capability) != true)
        { throw new LiveValidationException(PreDrawUnsupported); }

        await EnsureSessionAsync(ct);
        var ledger = await RecordAsync(LivePublicationAction.ReservePreDraw, null, ct);
        if (ledger.FirstRunPublished) { return false; }
        var id = Session!.SessionId;
        var published = state with
        {
            Entries = state.Entries.Select(e =>
                e with { Id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{id:N}:{e.Id}"))) }).ToArray()
        };
        using var request = new HttpRequestMessage(HttpMethod.Put, $"api/sessions/{id}/pre-draw")
        { Content = JsonContent.Create(published, options: LiveJson.Options) };
        request.Headers.Add(LivePreDraw.InstanceHeader, instance);
        request.Headers.Add(LivePreDraw.SequenceHeader, ledger.Sequence.ToString(CultureInfo.InvariantCulture));
        using var response = await SendAsync(token => _http.SendAsync(request, token), ct);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var reason = await response.Content.ReadAsStringAsync(ct);
            if (reason == LivePreDraw.AlreadyPublished)
            {
                await RecordAsync(LivePublicationAction.ConfirmLive, null, ct);
                return false;
            }
            if (reason == LivePreDraw.StaleWrite)
            {
                using var read = await SendAsync(token => _http.GetAsync($"api/sessions/{id}/state?api=2", token), ct);
                if (read.IsSuccessStatusCode)
                {
                    var current = await ReadStateV2Async(read, ct);
                    if (current.Status == LiveSessionStatusV2.Live)
                    {
                        await RecordAsync(LivePublicationAction.ConfirmLive, null, ct);
                        return false;
                    }
                    if (current.PreDraw is { } served && served == (published with { Entries = served.Entries, Announcements = served.Announcements })
                        && served.Entries.SequenceEqual(published.Entries)
                        && (served.Announcements ?? []).SequenceEqual(published.Announcements ?? []))
                    { return true; }
                }
            }
        }
        Ensure(response);
        return true;
    }

    private async Task<bool> PrepareFirstLiveAsync(LiveSnapshot latest, CancellationToken ct)
    {
        var qualifying = latest.Runs.Any(run => run.Number == latest.CurrentRun && run.StartOrder.Length != 0)
            ? JsonSerializer.Serialize(latest, LiveJson.Options) : null;
        var ledger = await RecordAsync(LivePublicationAction.PrepareLive, qualifying, ct);
        if (ledger.PendingTransition is not { } retained) { return false; }

        var path = $"api/sessions/{Session!.SessionId}/state";
        // A delayed copy or a restart can change the state between the read and the write.
        // Re-read after rejection and keep the retained snapshot until the transition is confirmed.
        var latestPublished = false;
        for (var attempt = 0; ; attempt++)
        {
            using var read = await SendAsync(token => _http.GetAsync(path + "?api=2", token), ct);
            LiveSyncStateV2? current = null;
            if (read.StatusCode != HttpStatusCode.NotFound)
            {
                Ensure(read);
                current = await ReadStateV2Async(read, ct);
            }
            if (read.StatusCode == HttpStatusCode.NotFound || current?.Status == LiveSessionStatusV2.Awaiting)
            {
                using var ordinary = await SendAsync(token => _http.PutAsJsonAsync(path, latest, LiveJson.Options, token), ct);
                if (ordinary.StatusCode == HttpStatusCode.BadRequest)
                {
                    if (attempt < 2) { continue; }
                    throw new IOException("Retry live transition after reading server state.");
                }
                Ensure(ordinary);
                latestPublished = true;
                break;
            }

            if (current?.Status == LiveSessionStatusV2.Live) { break; }
            if (current is not { Status: LiveSessionStatusV2.PreDraw, Generation: { } generation })
            { throw new IOException("The current live session state could not be determined."); }

            using var transition = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent(retained, Encoding.UTF8, "application/json") };
            transition.Headers.Add(LivePreDraw.TransitionHeader, generation);
            using var response = await SendAsync(token => _http.SendAsync(transition, token), ct);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var reason = await response.Content.ReadAsStringAsync(ct);
                if (reason == LivePreDraw.AlreadyPublished) { break; }
                if (reason == LivePreDraw.TransitionNotApplicable && attempt < 2) { continue; }
            }
            Ensure(response);
            latestPublished = retained == qualifying;
            break;
        }
        await RecordAsync(LivePublicationAction.ConfirmLive, null, ct);
        return latestPublished;
    }

    private static async Task<LiveSyncStateV2> ReadStateV2Async(HttpResponseMessage response, CancellationToken ct)
    {
        const string invalidResponse = "Invalid Live API v2 session state response.";
        if (!response.Headers.TryGetValues("X-OpenSkiTime-Live-Api", out var versions)
            || !versions.SelectMany(value => value.Split(',')).Any(version => version.Trim() == "2"))
        { throw new IOException(invalidResponse); }

        LiveSyncStateV2? current;
        try { current = await response.Content.ReadFromJsonAsync<LiveSyncStateV2>(LiveJson.Options, ct); }
        catch (JsonException ex) { throw new IOException(invalidResponse, ex); }

        return current switch
        {
            { Status: LiveSessionStatusV2.Live, State: not null, PreDraw: null, Generation.Length: > 0, Revision: >= 1 } => current,
            { Status: LiveSessionStatusV2.PreDraw, State: null, PreDraw.Entries: not null, Generation.Length: > 0, Revision: >= 1 } => current,
            { Status: LiveSessionStatusV2.Awaiting or LiveSessionStatusV2.Deleted, State: null, PreDraw: null, Generation: null, Revision: 0 } => current,
            _ => throw new IOException(invalidResponse)
        };
    }
}
