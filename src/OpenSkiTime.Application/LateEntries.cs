using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public sealed record AddLateCompetitor(Guid ListId, long ExpectedRevision, Guid? CompetitorId, CompetitorValues Athlete,
    string Category, int Bib, int Position, string Operator, string Reason, DateTimeOffset At,
    string? JuryReference, bool MissingPointsAcknowledged, CompetitorFisPoints? Points = null, FisPointsListInfo? PointsList = null);

public sealed record LateEntryTimingState(TimingSnapshot Snapshot, int SessionCount, long? StoppedPacketCount);

public interface ILateEntryStore
{
    Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(AddLateCompetitor request, LateEntryTimingState? timing,
        CommandContext context, CancellationToken ct = default);
}

public sealed partial class SeriesWorkspace
{
    public Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(AddLateCompetitor request,
        CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ChangeAsync(context, request.ExpectedRevision, async session =>
        {
            var lateEntries = session as ILateEntryStore ?? throw new SeriesFileException("Late entry storage is unavailable.");
            return Timing is { } timing
                ? await timing.AddLateCompetitorAsync(request.ListId, context, (snapshot, token) => lateEntries.AddLateCompetitorAsync(request, snapshot, context, token), ct)
                : await lateEntries.AddLateCompetitorAsync(request, null, context, ct);
        }, ct);
    }
}
