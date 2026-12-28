using System.Security.Cryptography;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public interface IFisSubmission
{
    Task<FisSubmissionResponse> UploadAsync(string fileName, byte[] xml, string token, bool testMode, CancellationToken ct);
    Task<FisSubmissionResponse> PollAsync(Guid uuid, string token, CancellationToken ct);
}

// Only fixed values and identifiers from a response belong in the command history. Never the token or answer text.
public sealed record FisDeliveryResult(Guid? SubmissionId, bool Test, FisSubmissionSummary? Summary, string? Failure);
public sealed record FisDelivery(Guid ApprovalId, int Revision, int? DraftRevision, string FileName,
    string Digest, string Destination, bool Test, string? Scenario)
{
    public string Key => $"{Destination}|{(Test ? "test" : "live")}|{Digest}";
}

public sealed record FisSendRecord(Guid RequestId, Guid CompetitionId, DateTimeOffset Started,
    FisDelivery Delivery, RequestEvent Last, FisDeliveryResult? Result);

public interface IFisSendStore
{
    Task<IReadOnlyList<FisSendRecord>> ReadFisSendsAsync(Guid competitionId, CancellationToken ct);
    Task FinishFisSendAsync(Guid requestId, string key, RequestEvent transition, DateTimeOffset at, string actor,
        FisDeliveryResult? result, string? reason, CancellationToken ct);
}

public sealed class FisSendBlockedException() : SeriesFileException(Recovery)
{
    public const string Recovery = "This file is already being sent or its previous outcome is unknown. Check the submission at FIS and resolve it in OpenSkiTime.";
}

/// <summary>
/// One use of a saved XML revision. The store binds the actual revision (including reuse) while approving it.
/// Only a committed claim can issue a POST. Neither the series gate nor a database lock spans the network call.
/// </summary>
public sealed class FisDispatch : IDisposable
{
    public const string BaseUrl = "https://profile.fis-ski.com/api/results/competition-files/";
    private readonly SeriesWorkspace _workspace;
    private readonly long _generation;
    private readonly Mutex _lease;
    private readonly FisUploadTestScenario? _scenario;
    private FisTestPayload? _payload;
    private int _state;
    private const int Created = 0, Saving = 1, Ready = 2, Sending = 3, Closed = 4;
    public CommandContext Context { get; }
    public FisDelivery? Delivery { get; private set; }
    public bool BlockedBySimulation { get; private set; }

    internal FisDispatch(SeriesWorkspace workspace, CommandContext context, FisUploadTestScenario? scenario)
    {
        _workspace = workspace;
        _generation = workspace.Session.Generation;
        _scenario = scenario;
        Context = context with { Dispatch = this };
        _lease = Reserve(context.RequestId);
    }

    // The existence of this handle excludes reconciliation while a process can still issue the POST.
    // No thread owns it. A process exit releases it, even when the last saved event is SendStarted.
    internal static Mutex Reserve(Guid requestId)
    {
        var prefix = OperatingSystem.IsWindows() ? @"Global\" : "";
        var handle = new Mutex(false, $"{prefix}OpenSkiTime.FisSend.{requestId:N}", out var created);
        if (created) { return handle; }
        handle.Dispose();
        throw new FisSendBlockedException();
    }

    internal void Check(CommandContext context, RaceSession session)
    {
        if (!ReferenceEquals(Context, context) || !ReferenceEquals(_workspace.Session, session) ||
            session.Generation != _generation || Interlocked.CompareExchange(ref _state, Saving, Created) != Created)
        { throw new SeriesConflictException(); }
    }

    public void Bind(ApprovedResult approval, bool simulated)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (simulated && _scenario is null)
        {
            // The desktop also saves a local XML when a live send is refused.
            if (Context.Origin.Channel != ChangeChannel.Desktop)
            { throw new DomainValidationException("Simulator or replay timing cannot be sent as official results."); }
            BlockedBySimulation = true;
            return;
        }
        Bind(approval.Id, approval.Revision, null, approval.XmlFileName, approval.Xml);
    }

    public void Bind(ApprovedTimingReport approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        Bind(approval.Id, approval.Revision, approval.DraftRevision, approval.XmlFileName, approval.Xml);
    }

    private void Bind(Guid id, int revision, int? draft, string name, byte[] xml)
    {
        if (_state != Saving || Delivery is not null || id == Guid.Empty) { throw new SeriesConflictException(); }
        // Detached even in ValidateOnly mode. No editor or collection displaying the saved XML owns these bytes.
        var bytes = xml.ToArray();
        _payload = _scenario is { } scenario ? FisTestPayloads.Prepare(name, bytes, scenario) : new(name, bytes, null, null);
        Delivery = new(id, revision, draft, _payload.FileName, Convert.ToHexString(SHA256.HashData(_payload.Xml)),
            BaseUrl + "upload", _scenario is not null, _scenario?.ToString());
    }

    internal void Committed() => Interlocked.CompareExchange(ref _state, Ready, Saving);

    public async Task<FisSubmissionResponse> SendAsync(IFisSubmission client, string token, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Delivery is not { } delivery || _payload is null || Interlocked.CompareExchange(ref _state, Sending, Ready) != Ready)
        { throw new SeriesConflictException(); }
        try
        {
            FisSubmissionResponse response;
            try
            {
                if (_workspace.Session.Generation != _generation) { throw new SeriesConflictException(); }
                ct.ThrowIfCancellationRequested();
                response = await client.UploadAsync(_payload.FileName, _payload.Xml, token, delivery.Test, ct);
                if (response.Submission.Uuid == Guid.Empty || response.Submission.IsTest != delivery.Test)
                { throw new FisSubmissionException("FIS did not confirm the submission mode.", "", true, FisSubmissionFailure.Unsupported); }
            }
            catch (Exception ex)
            {
                // A definite refusal or local validation failure releases this content. Timeouts, lost replies and
                // cancellation after dispatch never do. Even a failed outcome write leaves the original claim in force.
                var refusal = ex as FisSubmissionException;
                var known = ex is DomainValidationException or SeriesConflictException || refusal is { UploadMayHaveCompleted: false };
                await FinishAsync(known ? RequestEvent.ResponseReceived : RequestEvent.OutcomeUnknown,
                    known ? new(refusal?.ExistingUuid, delivery.Test, null, refusal?.Kind.ToString() ?? "NotSent") : null);
                throw;
            }
            var value = response.Submission;
            await FinishAsync(RequestEvent.ResponseReceived, new(value.Uuid, delivery.Test, value.Summary, null));
            return response;
        }
        finally { Interlocked.Exchange(ref _state, Closed); _lease.Dispose(); }
    }

    private async Task FinishAsync(RequestEvent transition, FisDeliveryResult? result)
    {
        try { await _workspace.FinishFisSendAsync(_generation, Context, Delivery!.Key, transition, result); }
        catch (Exception ex) when (ex is SeriesFileException or SeriesConflictException or IOException or ObjectDisposedException)
        {
            var id = result?.SubmissionId is { } uuid ? $" Keep submission ID {uuid:D}." : "";
            throw new FisSubmissionException("The outcome could not be saved in the original event." + id, "", true);
        }
    }

    public void Dispose()
    {
        // Once the call has started only its finally block may release the lease.
        if (Interlocked.Exchange(ref _state, Closed) is not (Sending or Closed)) { _lease.Dispose(); }
    }
}

public sealed partial class SeriesWorkspace
{
    public FisDispatch BeginFisSend(CommandContext context, FisUploadTestScenario? testScenario)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new(this, context, testScenario);
    }

    private static IFisSendStore Sends(ISeriesFileSession session) => session as IFisSendStore
        ?? throw new SeriesFileException("The event file has no FIS submission history.");

    public Task<IReadOnlyList<FisSendRecord>> ReadFisSendsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => Sends(s).ReadFisSendsAsync(competitionId, ct), ct);

    internal Task FinishFisSendAsync(long generation, CommandContext context, string key, RequestEvent transition, FisDeliveryResult? result)
        => WithSessionAsync(async s =>
        {
            if (generation != Session.Generation) { throw new SeriesConflictException(); }
            await Sends(s).FinishFisSendAsync(context.RequestId, key, transition, Environment.Clock.GetUtcNow(),
                context.Operator, result, null, CancellationToken.None);
            return true;
        }, CancellationToken.None);

    public Task ResolveFisSendAsync(long generation, FisSendRecord send, string reason, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            ArgumentNullException.ThrowIfNull(send);
            if (generation != Session.Generation) { throw new SeriesConflictException(); }
            if (string.IsNullOrWhiteSpace(reason)) { throw new DomainValidationException("Record how you verified the outcome at FIS."); }
            using var lease = FisDispatch.Reserve(send.RequestId);
            await Sends(s).FinishFisSendAsync(send.RequestId, send.Delivery.Key, RequestEvent.Reconciled,
                Environment.Clock.GetUtcNow(), Session.Operator, null, reason.Trim(), ct);
            return true;
        }, ct);
}
