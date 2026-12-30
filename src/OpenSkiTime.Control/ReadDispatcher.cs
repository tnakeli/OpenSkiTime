using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public sealed record DeviceStatus(string Role, string Device, string Connection, int Channel, bool Receiving, DateTimeOffset? LastImpulse);
public sealed record BackupAlerts(Guid ListId, Guid? SessionId, OpenSkiTime.Timing.BackupMonitorSnapshot Comparison)
{
    public string Key => ReadQuery.Digest(new { ListId, SessionId, rows = Comparison.Rows.Where(row => row.Warning.Length != 0) });
}

public sealed record LiveChannelStatus(string Channel, string State, string? PublicAddress, bool HasError);

/// <summary>Saved settings and operational indicators only. No pending edits, credentials or diagnostic text.</summary>
public sealed record DesktopStatus
{
    public BackupAlerts? Warnings { get; init; }
    public IReadOnlyList<string> RecentFiles { get; init; } = [];
    public IReadOnlyList<DeviceStatus> Devices { get; init; } = [];
    public IReadOnlyList<CaptureRoleStatus> Clocks { get; init; } = [];
    public string? DeviceVersion { get; init; }
    public IReadOnlyList<string> UsbIds { get; init; } = [];
    public IReadOnlyList<string> Ports { get; init; } = [];
    public IReadOnlyList<LiveChannelStatus> Channels { get; init; } = [];
    public LiveTiming.LiveReview? Live { get; init; }
    public IReadOnlyList<SetupItem> TimingReportSetup { get; init; } = [];
}

public sealed partial class ReadDispatcher(SeriesWorkspace workspace, ITimingDecoderFactory decoders,
    IControlAuditReader audit, Func<string, DesktopStatus> desktop,
    Func<PdfReportSource, PdfReportDescriptor, PdfReportStatus> pdfStatus, Func<ChangeRequests?>? changes = null,
    ControlFiles? files = null, ControlPreferences? preferences = null, SkiAlpProControl? skiAlpPro = null,
    ControlPoints? points = null, ControlDevices? devices = null, ControlReports? reports = null, IPdfOutput? pdf = null,
    bool pseudonymise = false) : IControlDispatcher
{
    internal ControlDevices Devices => devices ?? throw new ControlException(ControlErrors.Blocked, "Device settings are unavailable.");
    internal ControlPoints Points => points is not null && changes?.Invoke() is not null ? points
        : throw new ControlException(ControlErrors.Blocked, "Local FIS list access requires change access in OpenSkiTime.");
    internal SkiAlpProControl TestImport => skiAlpPro ?? throw new ControlException(ControlErrors.Blocked, "Test import is unavailable.");
    internal ControlPreferences Preferences => preferences ?? throw new ControlException(ControlErrors.Blocked, "Local preferences are unavailable.");
    public string? SeriesName => pseudonymise ? null : workspace.Session.Series?.Values.Name;
    internal SeriesAliases? Aliases => pseudonymise ? workspace.Session.Aliases : null;
    internal async Task<ControlReply> RespondAsync(ControlRequest request, Func<Task<ControlReply>> execute)
    {
        if (Aliases is not { } aliases) { return await execute(); }
        var reply = await ProtectedReplies.ExecuteAsync(request, aliases, execute);
        if (!request.CanChange && request.Command != "requests.wait" && Aliases != aliases) { throw ReadQuery.Conflict(); }
        return reply;
    }
    internal ControlFiles Files => files is not null && changes?.Invoke() is not null ? files
        : throw new ControlException(ControlErrors.Blocked, "Local file access requires change access in OpenSkiTime.");
    private int _reading;

    public Task<ControlReply> ExecuteAsync(ControlHello client, ControlRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RespondAsync(request, () => ReadRequestAsync(client, request, ct));
    }

    private async Task<ControlReply> ReadRequestAsync(ControlHello client, ControlRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id == Guid.Empty || CommandCatalogue.Find(request.Command) is not { Risk: RiskClass.Read } command)
        { throw CommandArguments.Invalid("Give a request ID and a known read command."); }

        var args = new CommandArguments(command, request.Arguments);
        if (pseudonymise && (request.Command == "competitors.find" && args.Text("category") is not null ||
            request.Command == "timing.ranking" && args.Text("class") is not null))
        { throw CommandArguments.Invalid("Class filters are unavailable with pseudonyms."); }
        if (request.Command == "requests.wait")
        {
            if (request.Id != args.RequestId) { throw CommandArguments.Invalid("Give the original request ID."); }
            if (changes?.Invoke() is not { } coordinator) { throw new ControlException(ControlErrors.Blocked, "Change access is off."); }
            try { return await coordinator.WaitAsync(request.Id, TimeSpan.FromSeconds(args.Number("seconds") ?? 0), ct); }
            catch (SeriesFileException) { return ControlReply.Unknown(request.Id); }
        }
        var session = workspace.Session;
        var generation = session.Generation;
        var series = session.Series;
        var query = new ReadQuery(request, args, new(client.Instance, generation, series?.Id, series?.Revision));
        ct.ThrowIfCancellationRequested();

        try
        {
            var answer = await ReadAsync(query, session, ct);
            return generation == session.Generation ? answer : throw ReadQuery.Conflict();
        }
        catch (SeriesConflictException) { throw ReadQuery.Conflict(); }
        catch (DomainValidationException) { throw new ControlException(ControlErrors.Blocked, "Check the selected race and its saved data in OpenSkiTime."); }
        catch (SeriesFileException) { throw new ControlException(ControlErrors.Failed, "Could not read the open event file. Check storage in OpenSkiTime."); }
    }

    private async Task<ControlReply> ReadAsync(ReadQuery query, RaceSession session, CancellationToken ct)
    {
        if (query.Name == "app.status") { return Status(query, session); }
        if (query.Name == "lookups.show")
        { return changes?.Invoke()?.ReadLookup(query) ?? throw new ControlException(ControlErrors.Blocked, "Change access is off."); }
        if (query.Name == "points.search") { return Points.Search(query); }
        if (query.Name == "backups.settings")
        {
            var backup = Preferences.ReadBackup();
            query.Basis = query.Basis with { Evidence = ReadQuery.Digest(backup) };
            return query.Answer(backup);
        }
        if (query.Name == "series.recent") { return query.Answer(new { files = desktop(query.Name).RecentFiles }); }
        if (query.Name == "report.settings") { return Reports.ReadSettings(query); }
        if (query.Name == "devices.list")
        {
            var state = desktop(query.Name);
            var saved = devices?.Load();
            query.Basis = ControlDevices.Basis(query.Basis, saved);
            if (state.DeviceVersion is not null && state.DeviceVersion != query.Basis.Evidence) { throw ReadQuery.Conflict(); }
            return query.Answer(new { state.Devices, state.Ports, state.UsbIds, state.Clocks,
                assignments = saved?.Assignments.Select(ControlDevices.Describe), warnings = saved?.BackupWarnings });
        }
        if (query.Name == "live.status") { return await LiveStatusAsync(query, ct); }
        if (session.Series is null) { throw new ControlException(ControlErrors.Blocked, "Open an event series in OpenSkiTime first."); }
        var readers = Interlocked.Increment(ref _reading);
        try
        {
            if (readers > 2 || CaptureNeedsStorage())
            { throw new ControlException(ControlErrors.Blocked, "The application is busy. Check app.status and retry when storage has caught up."); }
            // Deliberately exhaustive. A new verb must not silently inherit another verb's handler.
            return query.Name switch
            {
                "import.preview" => await ImportTable.PreviewAsync(query, workspace, Files, ct),
                "points.preview" => await Points.ReadPreviewAsync(query, workspace, ct),
                "startlists.preview" => await PreviewStartListAsync(query, ct),
                "categories.presets" => query.Answer((await Preferences.ReadPresetsAsync()).Select(x => x.Name)),
                "categories.preset" => await PresetAsync(query, ct),
                "copy.sources" or "copy.preview" => await RaceCopies.ReadAsync(query, workspace, this, ct),
                "skialp.preview" => await TestImport.PreviewAsync(query, workspace, Files, ct),
                "series.show" or "competitions.list" or "competitors.find" or "competitors.show" or
                    "categories.list" or "points.lists" => await OverviewAsync(query, ct),
                "pdf.status" when query.Args.Text("competition") is null => await OverviewAsync(query, ct),
                "audit.search" or "audit.show" => await AuditAsync(query, ct),
                "competitions.show" or "competitions.checklist" or "raceinfo.show" or "announcements.list" or
                    "startlists.list" or "startlists.show" or "startlists.evidence" or
                    "timing.state" or "timing.ranking" or "timing.timestamps" or "timing.competitor" or "timing.clocks" or "timing.history" or "timing.eet-preview" or
                    "results.show" or "results.penalty" or "results.files" or "pdf.status" or
                    "report.show" or "report.files" or "report.missing" => await RaceAsync(query, ct),
                _ => throw new InvalidOperationException("Missing read handler.")
            };
        }
        finally { Interlocked.Decrement(ref _reading); }
    }

    internal bool CaptureNeedsStorage()
    {
        if (workspace.Timing is { Pending: >= 512 } or { Fault: not null }) { return true; }
        return workspace.Auxiliary is { } aux && Enum.GetValues<AuxiliaryTimingRole>()
            .Any(role => aux.State(role) is { Pending: >= 512 } or { Fault: not null });
    }

    private ControlReply Status(ReadQuery query, RaceSession session)
    {
        static string? Recovery(bool active, bool receiving, int pending, bool fault) =>
            fault && pending > 0 ? "Keep the application open. Check storage and retry saving in Timing." :
            fault ? "Check the device and its connection in Timing." :
            active && !receiving ? "Check the capture state in Timing before reconnecting." : null;
        var primary = workspace.Timing;
        var support = workspace.Auxiliary;
        var timing = new
        {
            active = primary?.IsActive ?? false, receiving = primary?.IsReceiving ?? false, stopping = primary?.IsStopping ?? false,
            pending = primary?.Pending ?? 0, fault = primary?.Fault is not null,
            recovery = primary is null || primary.IsStopping && primary.Fault is null ? null :
                Recovery(primary.IsActive, primary.IsReceiving, primary.Pending, primary.Fault is not null),
            roles = support is null ? [] : Enum.GetValues<AuxiliaryTimingRole>().Select(support.State)
                .Select(x => new
                {
                    x.Role, x.ListId, x.IsActive, x.IsReceiving, x.Pending, fault = x.Fault is not null,
                    recovery = Recovery(x.IsActive, x.IsReceiving, x.Pending, x.Fault is not null)
                }).ToArray()
        };
        var coordinator = changes?.Invoke();
        return query.Answer(new
        {
            query.Basis.Instance, version = ControlProtocol.Build, protocol = ControlProtocol.Version,
            pseudonymised = pseudonymise,
            access = coordinator is null ? "read" : "change", pendingApprovals = coordinator?.Count ?? 0,
            openEditors = coordinator is null ? [] : session.Edits.Kinds,
            series = session.Series is { } s ? new { s.Id, name = pseudonymise ? null : s.Values.Name,
                file = pseudonymise ? null : workspace.FilePath } : null,
            session.Viewed, session.Armed, session.Published, timing
        });
    }
}
