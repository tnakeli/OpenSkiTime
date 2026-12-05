using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    /// <summary>The message the operator confirms before leaving Timing, or null while nobody is on course.</summary>
    // Read from the committed timing snapshot, not the on-course list: that list is refreshed on a timer and can still
    // miss a start that was just saved.
    internal string? LeavingTimingWarning
    {
        get
        {
            if (!IsTimingSection) { return null; }
            var count = workspace.Timing?.Snapshot is { } snapshot ? RaceFlow.OnCourse(snapshot).Count : OnCourseRows.Count;
            return count == 0 ? null
                : (count == 1 ? "1 competitor is" : $"{count} competitors are")
                    + " on course. Leaving Timing or closing OpenSkiTime stops capturing their times on this computer.";
        }
    }

    /// <summary>True when Timing may be left: nobody is on course, or the operator confirmed.</summary>
    internal async Task<bool> ConfirmLeavingTimingAsync()
        => LeavingTimingWarning is not { } warning || await dialogs.ConfirmLeaveTimingAsync(warning);
}
