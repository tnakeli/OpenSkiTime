using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

public enum EventFileAction { Create, Open, Upgrade, Close, Backup }

/// <summary>Only the running desktop may finish the current event and present the replacement.</summary>
public sealed record EventFileOperation(EventFileAction Action, CommandTarget Target,
    Func<CancellationToken, Task<SeriesDetails?>> Execute);

public sealed partial class ControlDispatcher
{
    private async Task<PreparedChange> PrepareFileAsync(ControlHello client, ControlCommand command, ControlRequest request, CancellationToken ct)
    {
        if (changeFile is null) { throw new ControlException(ControlErrors.Blocked, "File changes are unavailable in this window."); }
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        var action = command.Name switch
        {
            "series.create" or "fis.create" => EventFileAction.Create,
            "series.open" => EventFileAction.Open,
            "series.upgrade" => EventFileAction.Upgrade,
            "series.close" => EventFileAction.Close,
            "series.backup" => EventFileAction.Backup,
            _ => throw CommandArguments.Invalid("Unknown file operation.")
        };
        var generation = workspace.Session.Generation;
        var current = workspace.Session.Series;
        var basis = new ReadBasis(client.Instance, generation, current?.Id, current?.Revision,
            Evidence: args.Id("operation") is { } operation ? ReadQuery.Digest(operation) : null);
        if (args.Text("basis") != ReadQuery.Digest(basis) || args.Id("series") is { } id && current?.Id != id)
        { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, current?.Id ?? Guid.Empty);
        var files = reads.Files;
        var calendar = command.Name == "fis.create"
            ? (changes() ?? throw ReadQuery.Conflict()).LookupResult<CheckedEvent>(args).Preview : null;
        if (calendar?.ExistingRevision is not null) { throw ReadQuery.Conflict(); }
        var values = calendar?.Event ?? (action == EventFileAction.Create ? SeriesFields(args, null) : null);
        var input = action is EventFileAction.Open or EventFileAction.Upgrade;
        await CheckAsync(ct);
        FilePreview? preview = null;
        try
        {
            if (action != EventFileAction.Close)
            { preview = await files.PreviewAsync(args.Text("path")!, ControlFileKind.Series, input, ct); }
            if (input)
            {
                var old = await workspace.RequiresUpgradeAsync(preview!.Path, ct);
                if (old && action == EventFileAction.Open)
                { throw new ControlException(ControlErrors.Blocked, "This event needs an upgrade. Review series.upgrade with the operator."); }
                if (!old && action == EventFileAction.Upgrade)
                { throw CommandArguments.Invalid("The file is current. Use series.open."); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Check access to the selected local event file."); }

        async Task CheckAsync(CancellationToken token)
        {
            if (action != EventFileAction.Backup && !workspace.CanSwitchFileFromClient)
            { throw new ControlException(ControlErrors.Blocked, "Only the operator can leave Timing or end capture."); }
            if (reads.CaptureNeedsStorage())
            { throw new ControlException(ControlErrors.Blocked, "Timing is waiting for storage. Check app.status."); }
            if (workspace.Session.Generation != generation || (current is not null &&
                (await workspace.ReadRaceIndexAsync(token)).Revision != current.Revision)) { throw ReadQuery.Conflict(); }
        }
        var summary = action == EventFileAction.Upgrade
            ? $"Back up and upgrade {preview!.Path}, then open it in this window."
            : preview?.Path ?? current?.Values.Name ?? "";
        var fingerprint = ReadQuery.Digest(new { basis, action, preview, values, calendar });
        return new(target, command.Risk, $"{action} event", summary, fingerprint,
            new(action == EventFileAction.Backup ? EditorKind.Backup : EditorKind.Series),
            (context, token) => changeFile(new(action, context.Target!, async cancellation =>
            {
                await CheckAsync(cancellation);
                if (preview is not null)
                {
                    try { await files.RecheckAsync(preview, cancellation); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ControlException)
                    { throw ReadQuery.Conflict(); }
                }
                switch (action)
                {
                    case EventFileAction.Create:
                        // The target identifies the old opening. Only the origin belongs in the new file.
                        return await workspace.CreateSeasonAsync(preview!.Path, values!, calendar?.Races, context with { Target = null }, cancellation);
                    case EventFileAction.Open:
                        return await workspace.OpenAsync(preview!.Path, cancellation);
                    case EventFileAction.Upgrade:
                        await workspace.UpgradeAsync(preview!.Path, cancellation);
                        return await workspace.OpenAsync(preview.Path, cancellation);
                    case EventFileAction.Close:
                        await workspace.CloseAsync(cancellation);
                        return null;
                    case EventFileAction.Backup:
                        await workspace.BackupAsync(preview!.Path, cancellation);
                        return current;
                    default: throw new InvalidOperationException("Unknown file operation.");
                }
            }), token));
    }
}
