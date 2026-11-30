using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public sealed record AddLateCompetitor(Guid ListId, long ExpectedRevision, Guid? CompetitorId, CompetitorValues Athlete,
    string Category, int Bib, int Position, string Operator, string Reason, DateTimeOffset At,
    string? JuryReference, bool MissingPointsAcknowledged, CompetitorFisPoints? Points = null, FisPointsListInfo? PointsList = null);

public interface ILateEntryStore
{
    Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(AddLateCompetitor request, TimingSnapshot? activeTiming,
        CancellationToken ct = default);
}

public sealed partial class SeriesWorkspace
{
    public Task<DeskMutationResult<StartListRevision>> AddLateCompetitorAsync(AddLateCompetitor request,
        CancellationToken ct = default)
        => WithSessionAsync(async session =>
        {
            var lateEntries = session as ILateEntryStore ?? throw new SeriesFileException("Late entry storage is unavailable.");
            return Timing is { } timing
                ? await timing.AddLateCompetitorAsync(request.ListId, (snapshot, token) => lateEntries.AddLateCompetitorAsync(request, snapshot, token), ct)
                : await lateEntries.AddLateCompetitorAsync(request, null, ct);
        }, ct);
}
