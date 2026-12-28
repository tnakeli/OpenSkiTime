using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public static class ReportPreparation
{
    public static (TimingReportDraft Draft, bool Stale) Refresh(SeriesDetails series, CompetitionDetails competition,
        SavedTimingReport? saved, IReadOnlyList<TimingReplayData> sources, TimingReportDefaults defaults, ITimingDecoderFactory decoders,
        IReadOnlyList<RunReportData>? projected = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(decoders);
        var draft = saved?.Values ?? new TimingReportDraft { CompetitionId = competition.Id, Defaults = defaults };
        var runs = sources.OrderBy(s => s.List.Plan.RunNumber).Select(s => TimingReportProjection.FromTiming(s,
            projected?.Single(x => x.List.Id == s.List.Id).Timing ?? TimingReplay.Restore(s, decoders)))
            .Select(run => run with { Comment = draft.Runs.FirstOrDefault(r => r.Run == run.Run)?.Comment ?? "",
                AllResultsA = draft.Runs.FirstOrDefault(r => r.Run == run.Run)?.AllResultsA ?? run.AllResultsA,
                MissedA = draft.Runs.FirstOrDefault(r => r.Run == run.Run) is { } savedRun
                    ? savedRun.AllResultsA ? [] : savedRun.MissedA.GroupBy(m => m.Bib).Select(g => g.Last()).ToArray()
                    : run.MissedA }).ToArray();
        var (updated, stale) = RefreshMetadata(series, competition, draft, defaults, TimingReportProjection.Fingerprint(sources));
        return (updated with { Runs = runs }, stale);
    }

    // Readiness and mutation use the same test for a changed race, delegate, equipment or timing.
    public static (TimingReportDraft Draft, bool Stale) RefreshMetadata(SeriesDetails series, CompetitionDetails competition,
        TimingReportDraft draft, TimingReportDefaults defaults, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(draft);
        var c = competition.Values; var calendar = c.Calendar; var td = calendar?.TechnicalDelegate;
        var header = new TimingReportHeader(calendar?.Season ?? (c.Date.Month >= 7 ? c.Date.Year + 1 : c.Date.Year),
            c.FisCode ?? "", calendar?.Nation is { Length: > 0 } nation ? nation : series.Values.Nation,
            c.Discipline switch { Discipline.Slalom => "SL", Discipline.GiantSlalom => "GS", Discipline.SuperG => "SG", Discipline.Downhill => "DH", _ => "" },
            calendar?.Category ?? "", calendar?.Gender ?? "", c.Name,
            calendar?.Location is { Length: > 0 } place ? place : series.Values.Location, c.Date);
        // A level not chosen comes from the FIS category of the race and follows it; a chosen level stays.
        var categoryLevel = FisTimingLevels.ForCategory(calendar?.Category);
        header = draft.Header.TimingLevel is null || draft.Header.TimingLevelFromCategory
            ? header with { TimingLevel = categoryLevel, TimingLevelFromCategory = categoryLevel is not null }
            : header with { TimingLevel = draft.Header.TimingLevel };
        var technicalDelegate = td is null ? new TimingReportPerson() : new(td.FirstName, td.LastName, td.Nation, Number: td.Number);
        var stale = draft.SourceFingerprint != fingerprint || draft.Header != header || draft.Defaults != defaults || draft.TechnicalDelegate != technicalDelegate;
        draft = draft with { Defaults = defaults, Header = header, TechnicalDelegate = technicalDelegate,
            SourceFingerprint = fingerprint, Reviewed = !stale && draft.Reviewed, CertifyFis = !stale && draft.CertifyFis };
        return (draft, stale);
    }

    public static TimingReportStamp? Read(string text, TimingReportStamp? original, DateOnly date, int run, int bib)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text == (original is null ? "" : TimingReportXml.FormatStamp(original))) { return original; }
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        var input = text.Trim(); var wholeSeconds = input.Length == 8;
        if (!TimingTime.TryTimeOfDay(wholeSeconds ? input + ".0" : input, out var ticks, out var precision))
        { throw new DomainValidationException($"Run {run}, bib {bib}: use HH:mm:ss with 1-7 decimal places."); }
        // Manual entry remains on the date of the corresponding source observation, including midnight runs.
        return new((original is null ? date.ToDateTime(TimeOnly.MinValue).Ticks
            : original.Ticks / TimeSpan.TicksPerDay * TimeSpan.TicksPerDay) + ticks, wholeSeconds ? 0 : precision, "manual");
    }

    public static TimingReportBib Sample(int run, TimingReportBib sample, IReadOnlyList<TimingReportAssociation> associations)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(associations);
        TimingReportStamp? Get(TimingReportImageRole role, int channel) => associations.FirstOrDefault(x => x.Run == run && x.Bib == sample.Bib && x.Role == role && x.Channel == channel)?.Stamp;
        return sample with { BStart = Get(TimingReportImageRole.B, 0), BFinish = Get(TimingReportImageRole.B, 1),
            HandStart = Get(TimingReportImageRole.HandStart, 0), HandFinish = Get(TimingReportImageRole.HandFinish, 1) };
    }
}
