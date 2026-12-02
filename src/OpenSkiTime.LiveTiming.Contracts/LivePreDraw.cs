using System.Text.Json.Serialization;

namespace OpenSkiTime.LiveTiming;

public enum LiveSessionStatusV2 { Live, Deleted, Awaiting, PreDraw }

public sealed record LiveSyncStateV2([property: JsonRequired] LiveSessionStatusV2 Status, string? Generation, long Revision, LiveSnapshot? State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LivePreDraw? PreDraw = null);

public sealed record LiveSyncBeaconV2(LiveSessionStatusV2 Status, string? Generation, long Revision);

public sealed record LiveSessionSummaryV2(Guid SessionId, string Name, string Place, string Discipline, DateOnly Date,
    string Gender, string Category, bool IsFis, string Codex, DateTimeOffset UpdatedAt, bool Paused, LiveSessionStatusV2 Status);

public sealed record LivePreDrawEntry(string Id, string LastName, string FirstName, string Nation, string Club, string FisCode,
    string Category = "");

public sealed record LivePreDraw(long Version, LiveCompetition Competition, LivePreDrawEntry[] Entries,
    DateTimeOffset UpdatedAt, bool EntriesPublished = false, bool Paused = false)
{
    public const string Capability = "preDraw";
    public const string InstanceHeader = "X-OpenSkiTime-Live-Instance";
    public const string SequenceHeader = "X-OpenSkiTime-Live-PreDraw-Sequence";
    public const string TransitionHeader = "X-OpenSkiTime-Live-Transition-From";
    public const string InstanceChanged = "Server instance changed.";
    public const string StaleWrite = "Stale pre-draw write.";
    public const string AlreadyPublished = "Pre-draw is not accepted after the first run was published.";
    public const string TransitionNotApplicable = "Transition not applicable.";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LiveAnnouncement[]? Announcements { get; init; }

    public void Validate()
    {
        if (Version < 0 || UpdatedAt == default || Entries is null || Entries.Length > 2000
            || (!EntriesPublished && Entries.Length != 0)
            || Entries.Any(e => e is null || e.Id is not { Length: >= 1 and <= 64 })
            || Entries.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count() != Entries.Length)
        { throw new LiveValidationException("Invalid pre-draw entries."); }

        LiveSnapshot.ValidateCompetition(Competition);
        LiveSnapshot.ValidateAnnouncements(Announcements);
        foreach (var entry in Entries)
        {
            foreach (var text in new[] { entry.Id, entry.LastName, entry.FirstName, entry.Nation, entry.Club, entry.FisCode, entry.Category })
            { LiveSnapshot.ValidateText(text); }
        }
    }
}

public enum LivePublicationAction { ReservePreDraw, PrepareLive, ConfirmLive, Read }

public sealed record LivePublicationRequest(Guid CompetitionId, Guid SessionId, bool NewSession, LivePublicationAction Action,
    string? QualifyingSnapshot = null);

public sealed record LivePublicationState(long Sequence, bool FirstRunPublished, string? PendingTransition);

public sealed record LivePublicationReply(LivePublicationState? State);
