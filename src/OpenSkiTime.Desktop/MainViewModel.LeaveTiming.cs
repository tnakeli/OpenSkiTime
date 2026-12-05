namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    /// <summary>The message the operator confirms before leaving Timing, or null while nobody is on course.</summary>
    internal string? LeavingTimingWarning => IsTimingSection && OnCourseRows.Count > 0
        ? (OnCourseRows.Count == 1 ? "1 competitor is" : $"{OnCourseRows.Count} competitors are")
            + " on course. Leaving Timing or closing OpenSkiTime stops capturing their times on this computer."
        : null;

    /// <summary>True when Timing may be left: nobody is on course, or the operator confirmed.</summary>
    internal async Task<bool> ConfirmLeavingTimingAsync()
        => LeavingTimingWarning is not { } warning || await dialogs.ConfirmLeaveTimingAsync(warning);
}
