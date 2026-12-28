namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> TimingChanges()
    {
        CommandParameter[] run = [RequestId, Basis("timing.state for this run"), s_competition, s_run, s_list with { Required = true }];
        CommandParameter role = new("role", ParameterKind.Choice, "One clock, including all its device connections.")
            { Required = true, Choices = ["A", "B", "HandStart", "HandFinish"] };
        CommandParameter position = new("position", ParameterKind.Text, "start, finish or a configured intermediate such as i1.") { Required = true };
        CommandParameter enabled = new("enabled", ParameterKind.YesNo, "Use true to enable or false to disable.") { Required = true };
        yield return new("timing.open", RiskClass.Change, "Open the saved run in Timing. The same rules as opening Timing in the window apply, including HOLD.",
            Saved, run);
        yield return new("timing.start", RiskClass.Change, "Start receiving on the visible run with the saved devices. All positions start on HOLD.",
            Saved, run);
        yield return new("timing.stop", RiskClass.Change, "Drain and disconnect all clocks. Only the operator can stop with competitors on course.",
            Saved, run);
        yield return new("timing.hold", RiskClass.Change, "Keep incoming impulses at this position unassigned.", Saved, [.. run, position]);
        yield return new("timing.resume", RiskClass.Change, "Release HOLD for this position.", Saved, [.. run, position]);
        yield return new("timing.expect", RiskClass.Change, "Expect a waiting bib or forerunner at a resumed position.",
            Saved, [.. run, position, s_bib, new("forerunner", ParameterKind.Text, "Forerunner letter instead of a bib.")]);
        yield return new("timing.clear", RiskClass.Change, "Clear the armed start and finish bibs without releasing HOLD.", Saved, run);
        yield return new("timing.follow", RiskClass.Change, "Follow or stop following the race queues automatically.", Saved, [.. run, enabled]);
        yield return new("timing.retry-storage", RiskClass.Change, "Retry saving queued input without reconnecting any device. Works after A stops.",
            Saved, RequestId, Basis("app.status"), role);
        yield return new("timing.reconnect", RiskClass.Change, "Reconnect a clock whose reader has ended. Other clocks keep receiving.", Saved, [.. run, role]);
        yield return new("timing.restart", RiskClass.Change, "Stop and reopen one receiving clock if nobody is on course.", Saved, [.. run, role]);
        yield return new("timing.pulse", RiskClass.Change, "Send one training impulse to a connected simulator. Cannot send to a real device.",
            Saved, [.. run, role, position, new("time", ParameterKind.Text, "Device time of day, HH:mm:ss.ffff.") { Required = true }]);
        yield return new("timing.simulation-clock", RiskClass.Change, "Run or pause the visible training clock.", Saved, [.. run, enabled]);
    }
}
