namespace OpenSkiTime.LiveTiming;

public enum ControlPanelAction { State, Activate, Start, Stop, Refresh, Delete, DeleteAll, Reset }
public sealed record LiveConnectionSettings(string LocalEndpoint, string CloudEndpoint, string FisHttpsEndpoint,
    string FisTcpHost, int FisTcpPort, string FisPassword, bool FisUseTcp, string TimeZone, bool EntriesPublished = false,
    // The FIS codex typed in the control panel. Empty, or the competition's own codex, publishes to the competition's codex;
    // another number (a FIS test event) replaces it for the FIS channel only.
    string FisCodex = "");
public sealed record ControlPanelInput(Guid RequestId, ControlPanelAction Action, Guid? CompetitionId = null,
    LiveSnapshot? Snapshot = null, PublisherKind? Channel = null, LiveConnectionSettings? Settings = null, string? PreparationError = null, LivePreDraw? PreDraw = null, string? LedgerPipe = null, LivePdfSelection? PdfSelection = null);
public sealed record LiveChannelHealth(PublisherKind Kind, PublisherHealth Health, int? ProcessId);
// AnnouncementRequests counts the panel's Announcements… presses since it started; the desktop opens its announcement
// dialog when the count grows, so a repeated status line never opens it twice.
public sealed record ControlPanelOutput(Guid RequestId, LiveChannelHealth[] Channels, string Error = "",
    Guid? SnapshotRequestId = null, LiveConnectionSettings? RequestedSettings = null, RadioHealth? Radio = null,
    int AnnouncementRequests = 0);
