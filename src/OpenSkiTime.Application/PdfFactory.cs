using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum PdfReportType
{
    EventSeriesEntries, EventSeriesEntriesByNation, EventSeriesEntriesByCategory,
    CompetitionEntries, CompetitionEntriesByNation, CompetitionEntriesByCategory, CompetitionEntriesByPoints,
    StartList, RefereeReport, PenaltyCalculation, OfficialResults, TimingReport, ClassResults
}
public enum PdfReportStatus { NotGenerated, Generated, Outdated }
public enum PrintPageSize { A4 }
public sealed record EventPrintProfile(PrintPageSize PageSize = PrintPageSize.A4,
    decimal TopMm = 15, decimal BottomMm = 15, decimal LeftMm = 12, decimal RightMm = 12,
    string? TemplateName = null, byte[]? TemplatePdf = null, bool ShowCodesInNonFisReports = false)
{
    public void Validate()
    {
        if (PageSize != PrintPageSize.A4 || new[] { TopMm, BottomMm, LeftMm, RightMm }.Any(x => x < 5 || x > 80)
            || TopMm + BottomMm > 140 || LeftMm + RightMm > 100)
        { throw new DomainValidationException("Use A4 margins between 5 and 80 mm, leaving at least 110 mm of width and 157 mm of height."); }
        if (TemplatePdf is { Length: > 20_000_000 }) { throw new DomainValidationException("The PDF background must be at most 20 MB."); }
        if (TemplateName is not null && (TemplateName.Contains('/') || TemplateName.Contains('\\')))
        { throw new DomainValidationException("Store only the template filename, not a machine path."); }
    }
}
public sealed record GeneratedPdf(string ReportId, string FileName, DateTimeOffset GeneratedAt,
    string SourceVersion, string PdfHash);
/// <summary>Only the row being edited and its Live choice need to stay current during review.</summary>
public sealed record PdfExpectation(long Revision, string Id, bool Live, CustomPdfInfo? Custom = null,
    GeneratedPdf? Generated = null, string? ProfileHash = null)
{
    public static string ProfileVersion(EventPrintProfile profile) =>
        CustomPdfRules.Sha256(JsonSerializer.SerializeToUtf8Bytes(profile));
}

/// <summary>A durable rendering receipt. A retry may only record a matching file, never render or replace one.</summary>
public sealed record PdfWrite(Guid Series, Guid? Competition, string LocationHash, GeneratedPdf Report,
    PdfExpectation Before, string Operator, DateTimeOffset At);

/// <summary>Rendering from immutable race data. The caller owns validation and publication of the final path.</summary>
public interface IPdfOutput
{
    void CheckTemplate(byte[] bytes);
    byte[] Preview(EventPrintProfile profile);
    byte[] Print(ForerunnerTimesSheet sheet);
    byte[] Print(EetSheet sheet);
    (byte[] Bytes, string Version) Print(PdfReportSource source, PdfReportDescriptor report, DateTimeOffset at);
}

public sealed record PdfFactorySettings(EventPrintProfile Profile, IReadOnlyList<GeneratedPdf> Reports)
{
    public IReadOnlyList<string> LiveReports { get; init; } = [];
    /// <summary>Metadata of the embedded custom PDFs, oldest first; their bytes are read on demand.</summary>
    public IReadOnlyList<CustomPdfInfo> CustomPdfs { get; init; } = [];
}
public interface IPdfFactoryStore
{
    Task<PdfFactorySettings> ReadPdfFactoryAsync(CancellationToken ct = default);
    Task SavePrintProfileAsync(EventPrintProfile profile, CommandContext context, CancellationToken ct = default);
    /// <summary>Saves the Live selection. Enabling a custom PDF with <paramref name="expectedSha256"/> fails when the stored content differs, compared in the transaction that writes the selection.</summary>
    Task SetPdfLiveAsync(string reportId, bool enabled, string? expectedSha256, CommandContext context, CancellationToken ct = default);
    Task SaveGeneratedPdfAsync(GeneratedPdf report, CommandContext context, CancellationToken ct = default);
    /// <summary>Embeds a validated custom PDF; Live stays unchecked. Fails when the series already holds the maximum.</summary>
    Task AddCustomPdfAsync(CustomPdfInfo info, byte[] bytes, CommandContext context, CancellationToken ct = default);
    Task<CustomPdfInfo> RenameCustomPdfAsync(Guid id, string title, DateTimeOffset at, CommandContext context, CancellationToken ct = default);
    /// <summary>Replaces the bytes and original file name and withdraws from Live. Title and scope stay.</summary>
    Task<CustomPdfInfo> ReplaceCustomPdfAsync(Guid id, string originalFileName, byte[] bytes, DateTimeOffset at, CommandContext context, CancellationToken ct = default);
    /// <summary>Removes the PDF, its bytes and its Live selection in one transaction.</summary>
    Task RemoveCustomPdfAsync(Guid id, CommandContext context, CancellationToken ct = default);
    /// <summary>Reads the embedded bytes and verifies them against the stored length and SHA-256.</summary>
    Task<CustomPdfContent> ReadCustomPdfAsync(Guid id, CancellationToken ct = default);
}
public sealed partial class SeriesWorkspace
{
    private static IPdfFactoryStore PdfStore(ISeriesFileSession s) => s as IPdfFactoryStore
        ?? throw new SeriesFileException("PDF Factory storage is unavailable.");
    public Task<PdfFactorySettings> ReadPdfFactoryAsync(CancellationToken ct = default)
        => WithSessionAsync(s => PdfStore(s).ReadPdfFactoryAsync(ct), ct);
    public Task SavePrintProfileAsync(EventPrintProfile profile, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s => { CheckTarget(context); await PdfStore(s).SavePrintProfileAsync(profile, context, ct); return true; }, ct);
    public Task SaveGeneratedPdfAsync(GeneratedPdf report, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s => { CheckTarget(context); await PdfStore(s).SaveGeneratedPdfAsync(report, context, ct); return true; }, ct);
    public Task SetPdfLiveForFileAsync(string filePath, string reportId, bool enabled, string? expectedSha256, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            await PdfStore(s).SetPdfLiveAsync(reportId, enabled, expectedSha256, context, ct); return true;
        }, ct);
    /// <summary>Adds a custom PDF after validating title, scope, file name and bytes. It is never selected for Live.</summary>
    public Task<CustomPdfInfo> AddCustomPdfForFileAsync(string filePath, Guid id, string title, CustomPdfScope scope, Guid? competitionId,
        string originalFileName, byte[] bytes, DateTimeOffset now, CommandContext context, CancellationToken ct = default)
    {
        var cleanTitle = CustomPdfRules.NormalizeTitle(title);
        var name = CustomPdfRules.OriginalFileName(originalFileName);
        CustomPdfRules.ValidateScope(scope, competitionId);
        CustomPdfRules.ValidatePdf(bytes);
        return WithSessionAsync(async s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            var info = new CustomPdfInfo(id, cleanTitle, scope, competitionId, name, bytes.LongLength, CustomPdfRules.Sha256(bytes), now, now);
            await PdfStore(s).AddCustomPdfAsync(info, bytes, context, ct);
            return info;
        }, ct);
    }
    public Task<CustomPdfInfo> RenameCustomPdfForFileAsync(string filePath, Guid id, string title, DateTimeOffset now, CommandContext context, CancellationToken ct = default)
    {
        var cleanTitle = CustomPdfRules.NormalizeTitle(title);
        return WithSessionAsync(s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            return PdfStore(s).RenameCustomPdfAsync(id, cleanTitle, now, context, ct);
        }, ct);
    }
    public Task<CustomPdfInfo> ReplaceCustomPdfForFileAsync(string filePath, Guid id, string originalFileName, byte[] bytes,
        DateTimeOffset now, CommandContext context, CancellationToken ct = default)
    {
        var name = CustomPdfRules.OriginalFileName(originalFileName);
        CustomPdfRules.ValidatePdf(bytes);
        return WithSessionAsync(s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            return PdfStore(s).ReplaceCustomPdfAsync(id, name, bytes, now, context, ct);
        }, ct);
    }
    public Task RemoveCustomPdfForFileAsync(string filePath, Guid id, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            await PdfStore(s).RemoveCustomPdfAsync(id, context, ct); return true;
        }, ct);
    public Task<CustomPdfContent> ReadCustomPdfForFileAsync(string filePath, Guid id, CancellationToken ct = default)
        => WithSessionAsync(s =>
        {
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            return PdfStore(s).ReadCustomPdfAsync(id, ct);
        }, ct);
    public Task SaveGeneratedPdfForFileAsync(string filePath, GeneratedPdf report, CommandContext context, CancellationToken ct = default)
        => WithSessionAsync(async s =>
        {
            CheckTarget(context);
            if (s.FilePath != filePath) { throw new SeriesConflictException(); }
            await PdfStore(s).SaveGeneratedPdfAsync(report, context, ct); return true;
        }, ct);
}
public sealed record PdfReportDescriptor(string Id, PdfReportType Type, string DisplayName,
    Guid? CompetitionId, int? RunNumber, string FileName, bool CanGenerate, string? UnavailableReason, string? Folder = null)
{
    /// <summary>
    /// Why Generate All leaves out a report that can still be generated on its own, such as a blank referee
    /// form or a first-run result sheet after the next run has started.
    /// </summary>
    public string? GenerateAllSkipReason { get; init; }
    /// <summary>The file's path below the series file's folder: a competition's files are in a subfolder named after its short name.</summary>
    public string RelativePath => string.IsNullOrEmpty(Folder) ? FileName : Folder + "/" + FileName;
}
public sealed record EntryReportRow(Guid Id, CompetitorValues Athlete, string Category, int? Bib = null,
    int? Position = null, decimal? Points = null, CompetitorFisPoints? FisPoints = null, long? GapHundredths = null, string Class = "", int? Rank = null);
public sealed record ReportGroup(string Label, IReadOnlyList<EntryReportRow> Entries);
public sealed record RunReportData(StartListRevision List, TimingSnapshot Timing, TimingReplayData Source);
public sealed record FinalReportData(FisRaceResult Race, FisPenaltyResult? Penalty, ApprovedResult? Approval, string? PenaltyUnavailableReason)
{
    public bool Approved => Approval is not null;
}
public sealed record PdfReportSource(string FilePath, SeriesDetails Series, CompetitionDetails? Competition,
    CompetitorDeskDetails Desk, PdfFactorySettings Settings, IReadOnlyList<RunReportData> Runs,
    IReadOnlyList<FinalReportData> Finals, RaceInformation? Information, SavedTimingReport? TimingReport)
{
    /// <summary>
    /// True when every field of the race (all genders, Men or Women) has a start list for the run, and every starter on it
    /// is finished or classified in timing.
    /// </summary>
    public bool IsRunComplete(int run)
    {
        var lists = Runs.Where(x => x.List.Plan.RunNumber == run).ToArray();
        return lists.Length > 0 && lists.All(x => x.Timing.Complete)
            && Runs.Where(x => x.List.Plan.RunNumber == 1).All(x => lists.Any(y => y.List.Plan.Gender == x.List.Plan.Gender));
    }
}
public sealed record PdfReportData(PdfReportDescriptor Descriptor, PdfReportSource Source,
    IReadOnlyList<ReportGroup> Groups, DateTimeOffset GeneratedAt)
{
    /// <summary>
    /// Whether competitor codes (FIS code, national id such as the Finnish Sportti ID) are printed. FIS reports always show
    /// them; national rules do not require them, so other reports show them only when the print profile asks for it. A
    /// series report counts as FIS when any competition of the series is a FIS race.
    /// </summary>
    public bool ShowCompetitorCodes => Source.Settings.Profile.ShowCodesInNonFisReports
        || (Descriptor.CompetitionId is { } id ? Source.Series.Competitions.Where(x => x.Id == id) : Source.Series.Competitions)
            .Any(x => x.Values.RaceType == RaceType.Fis);
}

public static class ReportFileNameBuilder
{
    public static string Build(string shortName, DateOnly date, PdfReportType type, int? run = null)
    {
        ArgumentNullException.ThrowIfNull(shortName);
        var suffix = type switch
        {
            PdfReportType.EventSeriesEntriesByNation => "EventSeriesEntries_ByNation",
            PdfReportType.EventSeriesEntriesByCategory => "EventSeriesEntries_ByCategory",
            PdfReportType.CompetitionEntries => "Entries",
            PdfReportType.CompetitionEntriesByNation => "Entries_ByNation",
            PdfReportType.CompetitionEntriesByCategory => "Entries_ByCategory",
            PdfReportType.CompetitionEntriesByPoints => "Entries_ByPoints",
            PdfReportType.StartList or PdfReportType.RefereeReport => type + "_Run" + (run ?? throw new ArgumentException("Run is required.", nameof(run))).ToString(CultureInfo.InvariantCulture),
            PdfReportType.ClassResults => run is null ? "Results" : "Results_Run" + run.Value.ToString(CultureInfo.InvariantCulture),
            _ => type.ToString()
        };
        return CleanName(shortName) + "_" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_" + suffix + ".pdf";
    }

    /// <summary>A short name as a portable file or folder name: no path or reserved characters, at most 100 characters.</summary>
    public static string CleanName(string shortName)
    {
        ArgumentNullException.ThrowIfNull(shortName);
        var clean = new StringBuilder();
        foreach (var c in shortName.Normalize(NormalizationForm.FormC))
        {
            var value = char.IsWhiteSpace(c) || char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c;
            if (value != '_' || clean.Length == 0 || clean[^1] != '_') { clean.Append(value); }
        }
        var name = clean.ToString().Trim('_', '.', ' ');
        if (name.Length == 0) { name = "Event"; }
        if (name.Length > 100) { name = name[..100].TrimEnd('.', ' '); }
        return name;
    }

    /// <summary>The subfolder of a competition's files: its short name as a folder name, never a Windows device name.</summary>
    public static string FolderName(string shortName)
    {
        var name = CleanName(shortName);
        var stem = name.Split('.')[0].TrimEnd(' ');
        return stem.Length is 3 or 4 && (stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            || stem.Length == 4 && stem[3] is >= '1' and <= '9' && stem[..3].ToUpperInvariant() is "COM" or "LPT") ? "_" + name : name;
    }
}

public static class ReportCatalog
{
    public static IReadOnlyList<PdfReportDescriptor> GetAvailableReports(PdfReportSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new List<PdfReportDescriptor>();
        void Add(PdfReportType type, string name, int? run = null, string? reason = null, string? skipReason = null)
        {
            var seriesScope = type <= PdfReportType.EventSeriesEntriesByCategory;
            var competition = seriesScope ? null : source.Competition;
            reason ??= string.IsNullOrWhiteSpace(source.FilePath) ? "Save the event series as an .ost file first." : null;
            var shortName = competition?.Values.ShortLabel ?? source.Series.Values.Name;
            if (competition is not null && source.Series.Competitions.Count(c => c.Values.Date == competition.Values.Date
                && StringComparer.OrdinalIgnoreCase.Equals(ReportFileNameBuilder.Build(c.Values.ShortLabel, c.Values.Date, type, run), ReportFileNameBuilder.Build(shortName, competition.Values.Date, type, run))) > 1)
            { shortName += "_" + competition.Id.ToString("N"); }
            result.Add(new($"{(seriesScope ? source.Series.Id : competition!.Id):N}/{type}/{run ?? 0}", type, name,
                competition?.Id, run, ReportFileNameBuilder.Build(shortName,
                    competition?.Values.Date ?? source.Series.Values.StartDate, type, run), reason is null, reason,
                seriesScope ? null : ReportFileNameBuilder.FolderName(shortName)) { GenerateAllSkipReason = skipReason });
        }
        Add(PdfReportType.EventSeriesEntries, "Event Series Entries");
        Add(PdfReportType.EventSeriesEntriesByNation, "Event Series Entries by Nation");
        Add(PdfReportType.EventSeriesEntriesByCategory, "Event Series Entries by Category");
        if (source.Competition is not { } race) { return result; }
        Add(PdfReportType.CompetitionEntries, "Competition Entries");
        Add(PdfReportType.CompetitionEntriesByNation, "Competition Entries by Nation");
        Add(PdfReportType.CompetitionEntriesByCategory, "Competition Entries by Category");
        Add(PdfReportType.CompetitionEntriesByPoints, "Competition Entries by Points", reason: race.Values.Discipline == Discipline.Other
            ? "Entries by points need a competition with one FIS discipline (SL, GS, SG, DH or AC); this competition has none." : null);
        foreach (var run in Enumerable.Range(1, race.Values.RunCount))
        {
            Add(PdfReportType.StartList, $"Start List - Run {run}", run,
                source.Runs.Any(x => x.List.Plan.RunNumber == run && x.List.Plan.Entries.Count > 0) ? null : "Save a start list for this run first.");
            Add(PdfReportType.RefereeReport, $"Referee Report - Run {run}", run,
                skipReason: source.IsRunComplete(run) ? null : $"Run {run} is not complete.");
        }
        if (race.Values.RaceType != RaceType.Fis)
        {
            // A Club race has results per class; the FIS penalty and official results do not apply to it.
            static bool HasTiming(RunReportData run) => run.Source.Sessions.Count > 0 || run.Timing.Results.Any(r => r.Status != TimingStatus.Ready);
            if (race.Values.RunCount > 1)
            {
                // Manually entered Run 1 results are stored on the Run 2 start list.
                var first = source.Runs.Any(x => x.List.Plan.RunNumber == 1 && TimingReplay.HasSourceTiming(x.Source, x.Timing)
                    || x.List.Plan.RunNumber == 2 && x.List.Plan.SourceResults.Count > 0);
                var laterStarted = source.Runs.Any(x => x.List.Plan.RunNumber > 1
                    && (x.List.StartedAt is not null || TimingReplay.HasSourceTiming(x.Source, x.Timing)));
                Add(PdfReportType.ClassResults, "Results - Run 1", 1, first ? null : "Record Run 1 timing first.",
                    laterStarted ? "Generate All leaves Run 1 results unchanged after the next run starts. Use this row to print them." : null);
            }
            Add(PdfReportType.ClassResults, "Results", reason: source.Runs.Any(HasTiming) ? null : "Record timing first.");
            Add(PdfReportType.TimingReport, "Timing Report", reason: source.TimingReport is not null || source.Runs.Any(x => x.Source.Sessions.Count > 0)
                ? null : "Save timing report metadata or capture timing first.");
            return result;
        }
        var finalCount = source.Runs.Count(x => x.List.Plan.RunNumber == 1);
        var completeFinals = finalCount > 0 && source.Finals.Count == finalCount;
        Add(PdfReportType.PenaltyCalculation, "Penalty Calculation", reason: completeFinals && source.Finals.All(x => x.Penalty is not null)
            ? null : (source.Finals.Count > 0 ? source.Finals[0].PenaltyUnavailableReason : null) ?? "Complete supported FIS results and review the penalty rule profile first.");
        // Available whenever the results are complete, so the output can be checked against an external FIS result at any
        // time. Without a current saved XML revision the PDF is marked as a draft and prints the calculated penalty.
        Add(PdfReportType.OfficialResults, "Official Results", reason: completeFinals
            ? null : "Complete the timing of every run in a FIS competition first. The existing result engine supports one or two runs.");
        Add(PdfReportType.TimingReport, "Timing Report", reason: source.TimingReport is not null || source.Runs.Any(x => x.Source.Sessions.Count > 0)
            ? null : "Save timing report metadata or capture timing first.");
        return result;
    }
}

public static class EntryReportBuilder
{
    public static IReadOnlyList<ReportGroup> Build(PdfReportSource source, PdfReportDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Type == PdfReportType.CompetitionEntriesByPoints) { return BuildByPoints(source, descriptor); }
        var entries = descriptor.Type == PdfReportType.StartList
            ? source.Runs.Where(x => x.List.Plan.RunNumber == descriptor.RunNumber).OrderBy(x => x.List.Plan.Gender)
                .SelectMany(x => x.List.Plan.Entries.OrderBy(e => e.Position).Select(e => new EntryReportRow(e.Entrant.CompetitorId,
                    e.Entrant.Athlete, x.List.Plan.Setup?.BlockOf(e.Entrant.Class)?.Name ?? (e.Entrant.Class.Length > 0 ? e.Entrant.Class : CategoryResolver.Resolve(e.Entrant.Athlete, source.Desk.Categories)), e.Bib, e.Position, e.Entrant.Points, Class: e.Entrant.Class))).ToArray()
            : source.Desk.Competitors.Where(x => descriptor.CompetitionId is null || source.Desk.Participations.Any(p => p.CompetitorId == x.Id
                && p.CompetitionId == descriptor.CompetitionId && p.Participates))
                .OrderBy(x => x.Values.Surname, StringComparer.Ordinal).ThenBy(x => x.Values.FirstName, StringComparer.Ordinal).ThenBy(x => x.Id)
                .Select(x => new EntryReportRow(x.Id, x.Values, CategoryResolver.Resolve(x.Values, source.Desk.Categories),
                    source.Desk.Participations.FirstOrDefault(p => p.CompetitorId == x.Id && p.CompetitionId == descriptor.CompetitionId)?.ImportedBib)).ToArray();
        if (descriptor.Type == PdfReportType.StartList && descriptor.RunNumber > 1)
        {
            // Later runs show how far each racer is behind the leader of Run 1 instead of draw points.
            var gaps = new Dictionary<Guid, long>();
            foreach (var first in source.Runs.Where(x => x.List.Plan.RunNumber == 1))
            {
                var finished = first.Timing.Results.Where(x => !x.IsForerunner && x.Status == TimingStatus.Finished && x.Hundredths is > 0).ToArray();
                if (finished.Length == 0) { continue; }
                // The gap is to the leader of the class (the whole field when there are no classes).
                foreach (var inClass in finished.GroupBy(x => x.Entry.Entrant.Class))
                {
                    var leader = inClass.Min(x => x.Hundredths!.Value);
                    foreach (var result in inClass) { gaps[result.Entry.Entrant.CompetitorId] = result.Hundredths!.Value - leader; }
                }
            }
            entries = entries.Select(x => x with { Points = null, GapHundredths = gaps.TryGetValue(x.Id, out var gap) ? gap : null }).ToArray();
        }
        else if (descriptor.Type == PdfReportType.StartList)
        {
            // A start list shows the points its draw used. A list drawn without points (a club race) shows the saved
            // FIS points of the competition's discipline instead; one source per list, never mixed row by row.
            if (entries.All(x => x.Points is null) && FisPointsDisciplines(source, descriptor) is [var code])
            { entries = entries.Select(x => x with { Points = source.Desk.FisPointsOf(x.Id)?.For(code) }).ToArray(); }
        }
        else { entries = entries.Select(x => x with { FisPoints = source.Desk.FisPointsOf(x.Id) }).ToArray(); }
        var flexibleList = descriptor.Type == PdfReportType.StartList && source.Runs.Any(x => x.List.Plan.RunNumber == descriptor.RunNumber && x.List.Plan.Setup is not null);
        Func<EntryReportRow, string>? group = descriptor.Type switch
        {
            PdfReportType.EventSeriesEntriesByNation or PdfReportType.CompetitionEntriesByNation => x => string.IsNullOrWhiteSpace(x.Athlete.Nation) ? "Nation not supplied" : x.Athlete.Nation,
            PdfReportType.EventSeriesEntriesByCategory or PdfReportType.CompetitionEntriesByCategory => x => x.Category,
            // A list of classes keeps its start order: one heading per class block. A FIS list is split by gender.
            PdfReportType.StartList => flexibleList ? x => x.Category : x => GenderLabels.Format(x.Athlete.Gender),
            _ => null
        };
        // Event series lists are split by gender first (women, men, other, not supplied), then by their own grouping.
        if (descriptor.Type <= PdfReportType.EventSeriesEntriesByCategory)
        {
            static int Rank(Gender? gender) => gender switch { Gender.Female => 0, Gender.Male => 1, Gender.Other => 2, _ => 3 };
            static string Label(Gender? gender) => gender is null ? "Gender not supplied" : GenderLabels.Format(gender);
            return entries.GroupBy(x => (Gender: x.Athlete.Gender, Key: group?.Invoke(x) ?? ""))
                .OrderBy(x => Rank(x.Key.Gender)).ThenBy(x => x.Key.Key, StringComparer.Ordinal)
                .Select(x => new ReportGroup(x.Key.Key.Length == 0 ? Label(x.Key.Gender) : $"{Label(x.Key.Gender)} · {x.Key.Key}", x.ToArray())).ToArray();
        }
        if (group is null) { return [new("", entries)]; }
        if (flexibleList)
        {
            // Consecutive starters of a block form one section, so a competitor moved to another place keeps the start order.
            var sections = new List<ReportGroup>();
            foreach (var row in entries)
            {
                if (sections.Count > 0 && sections[^1].Label == group(row)) { sections[^1] = sections[^1] with { Entries = [.. sections[^1].Entries, row] }; }
                else { sections.Add(new(group(row), [row])); }
            }
            return sections;
        }
        return entries.GroupBy(group).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new ReportGroup(x.Key, x.ToArray())).ToArray();
    }

    /// <summary>The label of the section of athletes without saved points for the competition's discipline.</summary>
    public const string NoPointsLabel = "No FIS points";

    /// <summary>
    /// Participating competitors ordered by the saved points of the competition's discipline, lowest first, then surname,
    /// first name and competitor id. Equal points share a rank (1, 2, 2, 4). Athletes without points follow in their own
    /// section sorted by name and are never ranked or treated as zero. A FIS competition is split by gender.
    /// </summary>
    private static List<ReportGroup> BuildByPoints(PdfReportSource source, PdfReportDescriptor descriptor)
    {
        if (FisPointsDisciplines(source, descriptor) is not [var code])
        { throw new InvalidOperationException("Entries by points need a competition with one FIS discipline."); }
        var fis = source.Competition?.Values.RaceType == RaceType.Fis;
        var rows = source.Desk.Competitors.Where(x => source.Desk.Participations.Any(p => p.CompetitorId == x.Id
                && p.CompetitionId == descriptor.CompetitionId && p.Participates))
            .Select(x => new EntryReportRow(x.Id, x.Values, CategoryResolver.Resolve(x.Values, source.Desk.Categories),
                source.Desk.Participations.FirstOrDefault(p => p.CompetitorId == x.Id && p.CompetitionId == descriptor.CompetitionId)?.ImportedBib,
                Points: source.Desk.FisPointsOf(x.Id)?.For(code), FisPoints: source.Desk.FisPointsOf(x.Id))).ToArray();
        var groups = new List<ReportGroup>();
        foreach (var part in rows.GroupBy(x => fis ? GenderLabels.Format(x.Athlete.Gender) : "").OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var ranked = part.Where(x => x.Points is not null).OrderBy(x => x.Points!.Value)
                .ThenBy(x => x.Athlete.Surname, StringComparer.Ordinal).ThenBy(x => x.Athlete.FirstName, StringComparer.Ordinal).ThenBy(x => x.Id).ToArray();
            var rank = 0;
            for (var i = 0; i < ranked.Length; i++)
            {
                if (i == 0 || ranked[i].Points != ranked[i - 1].Points) { rank = i + 1; }
                ranked[i] = ranked[i] with { Rank = rank };
            }
            var unranked = part.Where(x => x.Points is null)
                .OrderBy(x => x.Athlete.Surname, StringComparer.Ordinal).ThenBy(x => x.Athlete.FirstName, StringComparer.Ordinal).ThenBy(x => x.Id).ToArray();
            if (ranked.Length > 0) { groups.Add(new(part.Key, ranked)); }
            if (unranked.Length > 0) { groups.Add(new(part.Key.Length > 0 ? part.Key + " - " + NoPointsLabel : NoPointsLabel, unranked)); }
        }
        return groups;
    }

    // FIS points list order.
    private static readonly string[] s_pointsOrder = ["DH", "SL", "GS", "SG", "AC"];

    /// <summary>
    /// FIS points disciplines a report shows: those of the competitions in its scope (every competition of the series
    /// for series reports, otherwise the report's competition), in FIS points list order. A competition of another
    /// discipline has no FIS points column.
    /// </summary>
    public static IReadOnlyList<string> FisPointsDisciplines(PdfReportSource source, PdfReportDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(descriptor);
        var races = descriptor.CompetitionId is null ? source.Series.Competitions
            : source.Series.Competitions.Where(x => x.Id == descriptor.CompetitionId)
                .DefaultIfEmpty(source.Competition).OfType<CompetitionDetails>();
        var codes = races.Where(x => x.Values.Discipline != Discipline.Other)
            .Select(x => CompetitorFisPoints.DisciplineCode(x.Values.Discipline)).ToHashSet(StringComparer.Ordinal);
        return s_pointsOrder.Where(codes.Contains).ToArray();
    }
}

public sealed class PdfReportSourceBuilder(ITimingDecoderFactory decoders)
{
    /// <summary>Changes when report rendering changes, so every generated PDF becomes outdated.</summary>
    public const int RendererVersion = 8;

    public async Task<PdfReportSource> BuildAsync(SeriesWorkspace workspace, Guid? competitionId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        // This read also gives back the space of PDFs removed during timing, for which building a report is a good moment.
        var settings = await workspace.ReadPdfFactoryAsync(ct);
        var path = workspace.FilePath ?? "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var series = await workspace.ReadAsync(ct);
            if (series.Competitions.Any(x => x.Id == competitionId))
            { return Build(await workspace.ReadRaceAsync(competitionId!.Value, RaceParts.Timing | RaceParts.Reports, ct)); }
            var desk = await workspace.ReadCompetitorDeskAsync(ct);
            if (desk.Revision == series.Revision && workspace.FilePath == path) { return new(path, series, null, desk, settings, [], [], null, null); }
            settings = await workspace.ReadPdfFactoryAsync(ct);
            path = workspace.FilePath ?? "";
        }
        throw new SeriesConflictException();
    }

    /// <summary>The runs, results and approvals of a race read with its <see cref="RaceParts.Timing"/> and <see cref="RaceParts.Reports"/>.</summary>
    public PdfReportSource Build(RaceSnapshot saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var competition = saved.Competition;
        var information = saved.Information;
        var runs = saved.CurrentLists.Zip(saved.Timing, (list, timing) => new RunReportData(list, TimingReplay.Restore(timing, decoders), timing)).ToArray();
        var finals = new List<FinalReportData>();
        if (competition.Values.RaceType == RaceType.Fis)
        {
            foreach (var first in runs.Where(x => x.List.Plan.RunNumber == 1))
            {
                var second = runs.FirstOrDefault(x => x.List.Plan.RunNumber == 2 && x.List.Plan.Gender == first.List.Plan.Gender);
                try
                {
                    var race = FisRaceResults.Assemble(first.List, first.Timing, second?.List, second?.Timing);
                    FisPenaltyResult? penalty = null;
                    string? penaltyReason = null;
                    try
                    {
                        var rules = first.List.Plan.PointsList.PenaltyRules ?? throw new DomainValidationException("Penalty rules are missing from the drawn points list.");
                        if (!rules.IsSupportedSeason) { throw new DomainValidationException(rules.UnsupportedSeasonMessage); }
                        var points = first.List.Plan.PointsList;
                        if (competition.Values.Date < points.ValidFrom || competition.Values.Date > points.ValidTo)
                        { throw new DomainValidationException("The drawn points list is not valid on race day."); }
                        var profile = rules.Resolve(competition.Values.Calendar?.Category ?? information.Category,
                            competition.Values.Discipline, first.List.Plan.Gender ?? throw new DomainValidationException("FIS results need a start list for one gender."));
                        penalty = FisPenalty.Calculate(profile, race.PenaltyCompetitors);
                    }
                    catch (DomainValidationException ex) { penaltyReason = ex.Message; }
                    var fingerprint = ResultSourceFingerprint.Create(first.Source, second?.Source);
                    var approval = saved.ResultFiles.Where(x => x.FirstListId == first.List.Id && x.SecondListId == second?.List.Id
                        && x.SourceFingerprint == fingerprint).OrderByDescending(x => x.Revision).FirstOrDefault();
                    // Timing approval does not approve later jury/course/category edits or a different penalty.
                    if (approval is not null && (approval.Information is null
                        || JsonSerializer.Serialize(approval.Information) != JsonSerializer.Serialize(information)
                        || approval.Information.Category != (competition.Values.Calendar?.Category ?? information.Category)
                        || penalty is not null && (approval.CalculatedPenalty != penalty.Calculated || approval.AppliedPenalty != penalty.Applied)))
                    { approval = null; }
                    finals.Add(new(race, penalty, approval, penaltyReason));
                }
                catch (DomainValidationException) { /* Incomplete results stay unavailable; no competing calculation. */ }
            }
        }
        return new(saved.FilePath, saved.Series, competition, saved.Desk, saved.PdfSettings, runs, finals.ToArray(), information, saved.TimingReport);
    }
}
