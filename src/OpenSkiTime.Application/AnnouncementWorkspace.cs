using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public interface IAnnouncementStore
{
    Task<CompetitionAnnouncement[]> ReadAnnouncementsAsync(Guid competitionId, CancellationToken ct);
    Task<CompetitionAnnouncement[]> ChangeAnnouncementsAsync(Guid competitionId, AnnouncementChange change, CommandContext context, CancellationToken ct);
}

public enum AnnouncementAction { Post, Clear, ClearAll }

public sealed record AnnouncementChange(AnnouncementAction Action, string Operator, DateTimeOffset At,
    string? Text = null, long? Id = null)
{
    public IReadOnlyList<long>? ExpectedActive { get; init; }
}

public sealed partial class SeriesWorkspace
{
    public Task<CompetitionAnnouncement[]> ReadAnnouncementsAsync(Guid competitionId, CancellationToken ct = default)
        => WithSessionAsync(s => s is IAnnouncementStore announcements
            ? announcements.ReadAnnouncementsAsync(competitionId, ct)
            : Task.FromResult(Array.Empty<CompetitionAnnouncement>()), ct);

    public Task<CompetitionAnnouncement[]> ChangeAnnouncementsAsync(Guid competitionId, AnnouncementChange change, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(s =>
        {
            CheckTarget(context);
            return (s as IAnnouncementStore ?? throw new SeriesFileException("Announcement storage is unavailable."))
                .ChangeAnnouncementsAsync(competitionId, change, context, ct);
        }, ct);
}
