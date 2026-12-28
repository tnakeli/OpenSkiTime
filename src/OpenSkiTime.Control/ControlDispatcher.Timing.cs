using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed record TimingControl(CommandContext Context, TimingOperation Operation, StartListRevision? List, TimingTarget? Stamp, string? Warnings = null);

public sealed partial class ControlDispatcher
{
    private static int Position(string text)
    {
        if (text == "start") { return 0; }
        if (text == "finish") { return 1; }
        if (text.StartsWith('i') && int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && index is >= 1 and <= 20) { return index + 1; }
        throw CommandArguments.Invalid("Give start, finish or an intermediate such as i1.");
    }

    private static int TimingBib(CommandArguments args, TimingSnapshot snapshot)
    {
        var bib = args.Number("bib");
        var letter = args.Text("forerunner");
        if (bib is not null && letter is null) { return bib.Value; }
        if (bib is null && letter is not null && snapshot.Forerunners.SingleOrDefault(x =>
            string.Equals(x.ForerunnerLetter, letter, StringComparison.OrdinalIgnoreCase)) is { } runner) { return runner.Bib; }
        throw CommandArguments.Invalid("Give one bib or a saved forerunner letter.");
    }

    private CommandArguments TimingArguments(ControlCommand command, ControlRequest request)
    {
        if (timingControl is null || capture is null) { throw new TimingBlockedException("Timing control is unavailable."); }
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        return args;
    }

    private PreparedChange PrepareStorageRetry(ControlHello client, ControlCommand command, ControlRequest request)
    {
        var args = TimingArguments(command, request);
        var series = workspace.Session.Series ?? throw new TimingBlockedException("Open the event first.");
        var generation = workspace.Session.Generation;
        var basis = new ReadBasis(client.Instance, generation, series.Id, series.Revision);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var role = Enum.Parse<CaptureRole>(args.Text("role")!);
        var operation = new TimingOperation(capture!.RoleStatus(role).ActualRun ?? Guid.Empty, TimingAction.RetryStorage, role);
        return new(new(generation, series.Id), RiskClass.Change, "Retry storage", role.ToString(), ReadQuery.Digest(operation),
            new(EditorKind.Devices), (context, token) => timingControl!(new(context, operation, null, null), token)) { StorageRetry = true };
    }

    private async Task<PreparedTiming> PrepareTimingAsync(ControlHello client, ControlCommand command,
        ControlRequest request, CancellationToken ct)
    {
        var args = TimingArguments(command, request);
        var (run, stamp, target, _) = await reads.TimingTargetAsync(client.Instance, args, eet: false, ct, clocks: command.Name == "timing.ignore-warning");
        var action = command.Name switch
        {
            "timing.ignore-warning" => TimingAction.IgnoreWarning,
            "timing.open" => TimingAction.Open,
            "timing.start" => TimingAction.Start,
            "timing.stop" => TimingAction.Stop,
            "timing.hold" => TimingAction.Hold,
            "timing.resume" => TimingAction.Resume,
            "timing.expect" => TimingAction.Expect,
            "timing.clear" => TimingAction.Clear,
            "timing.follow" => TimingAction.Follow,
            "timing.reconnect" => TimingAction.Reconnect,
            "timing.restart" => TimingAction.Restart,
            "timing.pulse" => TimingAction.Pulse,
            "timing.simulation-clock" => TimingAction.SimulationClock,
            _ => throw CommandArguments.Invalid("Unknown timing action.")
        };
        if (action != TimingAction.Open)
        {
            if (!workspace.Session.TimingVisible || workspace.Timing?.ListId != stamp.ListId)
            { throw new TimingBlockedException("Open this run in Timing first."); }
            workspace.Timing.CheckTarget(stamp);
        }
        if (action == TimingAction.Stop || action == TimingAction.Open && workspace.Timing?.ListId != stamp.ListId)
        { CheckClientLeave(); }
        var role = action == TimingAction.IgnoreWarning ? CaptureRole.B : args.Text("role") is { } name ? Enum.Parse<CaptureRole>(name) : CaptureRole.A;
        int? position = args.Text("position") is { } text ? Position(text) : null;
        if (position >= 2 + run.List.Plan.Competition.IntermediateCount || role == CaptureRole.B && position > 1 ||
            role == CaptureRole.HandStart && position is not (null or 0) || role == CaptureRole.HandFinish && position is not (null or 1))
        { throw CommandArguments.Invalid("Choose a position on this clock and run."); }
        long? ticks = null;
        if (args.Text("time") is { } time)
        {
            if (!TimingTime.TryTimeOfDay(time, out var parsed, out _)) { throw CommandArguments.Invalid("Give a device time of day."); }
            ticks = parsed;
        }
        var operation = new TimingOperation(stamp.ListId, action, role, position,
            action == TimingAction.Expect ? TimingBib(args, run.Timing) : null, args.Flag("enabled"), ticks);
        return new(target, operation, (context, token) => timingControl!(new(context, operation, run.List, stamp, args.Text("warnings")), token));
    }
}
