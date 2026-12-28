using System.Globalization;
using System.Security.Cryptography;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed record ReportDeviceRequest(CommandTarget Target, TimingConnection Connection, CaptureOptions Options,
    AuxiliaryTimingRole Role, string? ReplayHash);

internal sealed record ReportProposal(int Bib, int Channel, TimingReportStamp? Proposed, long? DifferenceTicks, string State,
    TimingReportStamp? Existing);

internal sealed record ReportMatches(ReadBasis Basis, string DraftHash, FilePreview? File, int Run, TimingReportImageRole Role,
    ReportProposal[] Rows) : LookupData
{
    internal override ControlReply Page(ReadQuery query) => query.Page(Rows.Select((x, i) => new
    {
        item = i + 1, x.Bib, x.Channel, x.State, x.DifferenceTicks, x.Proposed, x.Existing
    }), new { Run, Role, File?.ContentHash });

    internal async Task<TimingReportAssociation[]> SelectAsync(CommandArguments args, ControlFiles files, ReadBasis basis,
        TimingReportDraft draft, CancellationToken ct)
    {
        if (basis != Basis || ReportReview.Digest(draft) != DraftHash) { throw ReadQuery.Conflict(); }
        if (File is not null) { await files.RecheckAsync(File, ct); }
        var selected = new List<TimingReportAssociation>();
        var seen = new HashSet<int>();
        foreach (var item in args.Text("items")!.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ||
                i <= 0 || i > Rows.Length || !seen.Add(i) || Rows[i - 1].Proposed is not { } stamp)
            { throw CommandArguments.Invalid("Give distinct item numbers with proposed times from lookups.show."); }
            var row = Rows[i - 1];
            selected.Add(new(Run, row.Bib, row.Channel, Role, stamp));
        }
        return selected.ToArray();
    }

    internal static TimingReportDraft Apply(TimingReportDraft draft, TimingReportAssociation[] selected, ChangeOrigin origin)
    {
        var retained = draft.Associations.Where(x => !selected.Any(y =>
            x.Run == y.Run && x.Bib == y.Bib && x.Channel == y.Channel && x.Role == y.Role));
        var accepted = selected.Select(x => x with
        {
            Stamp = x.Stamp with { Source = x.Stamp.Source! with { EnteredBy = $"{origin.Channel} · {origin.Client}" } }
        });
        return ReportTimes.WithAssociations(draft, retained.Concat(accepted).ToArray());
    }
}

public sealed partial class ReadDispatcher
{
    internal async Task<OnlineQuery> PrepareEvidenceAsync(Guid instance, ControlCommand command, CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var reading = await workspace.ReadRaceViewAsync(id, ReportParts, decoders, ct);
        var race = reading.Race;
        var basis = ResultsBasis(RaceBasis(new(instance, generation, null, null), reading, id, ReportParts), reading);
        if (ReadQuery.Resolve(race.Series, name).Id != id || ReadQuery.Digest(basis) != args.Text("basis"))
        { throw ReadQuery.Conflict(); }
        var number = args.Number("run")!.Value;
        var target = new CommandTarget(generation, race.Series.Id, id, number);
        var draft = race.TimingReport?.Values ?? throw CommandArguments.Invalid("Use report.refresh first.");
        var run = draft.Runs.SingleOrDefault(x => x.Run == number) ?? throw CommandArguments.Invalid("Choose a saved run.");
        var role = Enum.Parse<TimingReportImageRole>(args.Text("role")!);
        var targets = ReportEvidence.Samples(run, role);
        if (targets.Length == 0) { throw CommandArguments.Invalid("Refresh the report after recording the sample times."); }
        var tolerance = (args.Number("tolerance_ms") ?? (role == TimingReportImageRole.B ? 1000 : 2000)) * TimeSpan.TicksPerMillisecond;
        var file = args.Text("path") is { } path ? await Files.PreviewAsync(path,
            command.Name == "report.receipt" ? ControlFileKind.Receipt : ControlFileKind.Replay, true, ct) : null;
        var finish = command.Name == "report.device" ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var device = finish is null ? null : ControlReports.Device(target, role, draft.Header.Date, args, Devices, Files, file);
        var hash = ReportReview.Digest(draft);
        var date = draft.Header.Date;
        var existing = draft.Associations.Where(x => x.Run == number && x.Role == role).ToArray();
        return new(target, async token =>
        {
            var (observations, image) = await Reports.ReadEvidenceAsync(target, role, date, file, device, finish?.Task, token);
            var matches = TimingEvidenceMatching.Match(targets, observations, tolerance, allowAdjacentDay: true);
            ReportProposal Row(EvidenceMatch match)
            {
                var cell = match.Target;
                var before = existing.FirstOrDefault(x => x.Bib == cell.Bib && x.Channel == cell.Channel)?.Stamp;
                TimingReportStamp? stamp = null;
                if (match.Evidence is { } found)
                {
                    var value = new TimingReportStamp(found.Ticks, found.Precision, found.Key, false);
                    stamp = image is null ? ReportTimes.DeviceRead(value, "OpenSkiTime") : ReportTimes.Receipt(value, image, "OpenSkiTime");
                }
                return new(cell.Bib, cell.Channel, stamp, match.DifferenceTicks, match.State, before);
            }
            return new ReportMatches(basis, hash, file, number, role, matches.Select(Row).ToArray());
        }, finish);
    }
}

public sealed partial class ControlReports
{
    internal static ReportDeviceRequest Device(CommandTarget target, TimingReportImageRole role, DateOnly date, CommandArguments args,
        ControlDevices devices, ControlFiles files, FilePreview? file)
    {
        var start = args.Number("channel") ?? 0;
        var finish = args.Number("finish_channel");
        var second = args.Text("finish_device");
        var assignment = new ControlDevices.Assignment("Start", args.Text("source")!, start, args.Text("usb_id"), args.Text("port"),
            args.Number("baud_rate"), file?.Path, args.Text("account_from"), args.Text("device_id"));
        var connection = ControlDevices.Map(assignment, devices.Load(), files).Connection;
        if (role != TimingReportImageRole.B && (finish is not null || second is not null) ||
            second is not null && (connection.Source != TimingSourceType.AlgeResults || second.Length > 32 || !second.All(char.IsAsciiDigit)))
        { throw CommandArguments.Invalid("Finish settings apply only to B. A separate device ID requires ALGE Results."); }
        var clock = (AuxiliaryTimingRole)role;
        var options = ReportEvidence.DeviceOptions(connection, args.Date("date") ?? date, clock, start,
            role == TimingReportImageRole.B ? finish ?? 1 : start, second);
        return new(target, connection, options, clock, file?.ContentHash);
    }

    internal async Task<(IReadOnlyList<EvidenceTimestamp> Observations, TimingReportImage? Image)> ReadEvidenceAsync(
        CommandTarget target, TimingReportImageRole role, DateOnly date, FilePreview? file, ReportDeviceRequest? device,
        Task? finish, CancellationToken ct)
    {
        if (device is not null) { return (await readDevice(device, finish!, ct), null); }
        await using var stream = new FileStream(file!.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (stream.Length is 0 or > 20_000_000) { throw ReadQuery.Conflict(); }
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != file.ContentHash) { throw ReadQuery.Conflict(); }
        var text = await recognize(bytes, ct);
        var image = new TimingReportImage(Guid.NewGuid(), target.CompetitionId!.Value, role, Path.GetFileName(file.Path), "", bytes,
            string.Join("\n", text.Lines.Select(x => x.Text)), text.Engine, DateTimeOffset.UtcNow) { RunNumber = target.Run!.Value };
        return (ReportEvidence.Parse(image, date), image);
    }
}
