namespace OpenSkiTime.Application;

/// <summary>The kinds of change an event file takes. Input received from timing devices is not one of them.</summary>
public enum RaceChange
{
    SeriesDetails, Calendar, CompetitionSettings, CompetitionRemoval,
    Competitors, CategoryRules, EntryImport,
    StartList, RunStart, LateEntry, TrainingSetAside,
    RaceInformation, TimingDecision, TimingReport, ResultApproval,
    Announcement, LiveLedger,
    CustomPdfContent, PdfSettings,
    SkiAlpProImport
}

/// <summary>What a running capture (System A, B Clock or a hand clock) means for a change.</summary>
public enum CaptureRule
{
    /// <summary>Refused while times are received, in this window or another one.</summary>
    WhenIdle,
    /// <summary>The window that receives the times may make it; another window may not.</summary>
    CapturingWindow,
    /// <summary>Any window may make it at any time.</summary>
    Always
}

/// <summary>
/// The only place that says what may be changed while times are received. The event file asks it for every change, so the
/// answer is the same whoever asks for the change.
/// </summary>
public static class CapturePermissions
{
    public static CaptureRule Rule(RaceChange change) => change switch
    {
        // What the race is and who takes part in it stays as it is during timing. A large PDF would also delay saving an impulse.
        RaceChange.SeriesDetails or RaceChange.Calendar or RaceChange.CompetitionRemoval
            or RaceChange.Competitors or RaceChange.CategoryRules or RaceChange.EntryImport
            or RaceChange.RunStart or RaceChange.TrainingSetAside
            or RaceChange.ResultApproval or RaceChange.CustomPdfContent or RaceChange.SkiAlpProImport => CaptureRule.WhenIdle,
        // Work that goes on beside timing. A start list is saved only for a run without timing, which the save itself checks.
        RaceChange.CompetitionSettings or RaceChange.StartList or RaceChange.LateEntry
            or RaceChange.RaceInformation or RaceChange.TimingDecision or RaceChange.TimingReport
            or RaceChange.Announcement or RaceChange.LiveLedger => CaptureRule.CapturingWindow,
        // Titles, the Live selection, removal and the print profile are small and touch no race data.
        RaceChange.PdfSettings => CaptureRule.Always,
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, "This change has no capture rule.")
    };
}
