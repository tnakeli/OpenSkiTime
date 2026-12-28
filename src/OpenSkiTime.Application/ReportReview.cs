using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenSkiTime.Application;

/// <summary>The draft binds provenance that the FIS XML does not contain. Neither hash alone identifies a review.</summary>
public sealed record ReportReview(int DraftRevision, string DraftHash, string XmlHash)
{
    public static ReportReview Prepare(SavedTimingReport saved, string version)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return new(saved.Revision, Digest(saved.Values), TimingReportXml.PreviewHash(saved.Values, version));
    }

    public static string Digest(TimingReportDraft draft) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(draft)));

    public string Describe(TimingReportDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var h = draft.Header;
        var d = draft.Defaults;
        var times = new List<(string Label, TimingReportStamp Value)>();
        void Add(string label, TimingReportStamp? value)
        {
            if (value is not null) { times.Add((label, value)); }
        }
        Add("Sync", draft.Sync); Add("Hand sync", draft.HandSync);
        Add("Check A", draft.SyncCheckA); Add("Check B", draft.SyncCheckB);
        Add("Start check A", draft.SyncCheckAStart); Add("Start check B", draft.SyncCheckBStart);
        foreach (var run in draft.Runs)
        {
            foreach (var sample in new[] { run.First, run.Last }.DistinctBy(x => x.Bib))
            {
                Add($"Run {run.Run} bib {sample.Bib} A start", sample.AStart);
                Add($"Run {run.Run} bib {sample.Bib} A finish", sample.AFinish);
            }
        }
        foreach (var item in draft.Associations)
        {
            var clock = item.Role == TimingReportImageRole.B ? "B" : "hand";
            Add($"Run {item.Run} bib {item.Bib} {clock} {(item.Channel == 0 ? "start" : "finish")}", item.Stamp);
        }
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Draft {DraftRevision} · {h.Nation}{h.Codex} · {h.EventName} · {h.Place} · {h.Date:yyyy-MM-dd} · {h.Season} · {h.Discipline} {h.Gender} {h.Category} · level {h.TimingLevel}");
        text.AppendLine(string.Join(" · ", Enum.GetValues<ReportTimeMethod>().Select(method =>
            $"{method} {times.Count(x => ReportTimes.SourceOf(x.Value).Method == method)}")));
        // List client times first, even those outside the first/last samples. Never count the same sample twice.
        foreach (var (label, stamp) in times.OrderByDescending(x => ReportTimes.SourceOf(x.Value).Method == ReportTimeMethod.Agent))
        {
            var source = ReportTimes.SourceOf(stamp);
            text.AppendLine($"{source.Method} · {label} · {TimingReportXml.FormatStamp(stamp)} · {source.EnteredBy ?? "unknown"}" +
                (source.Evidence is null ? "" : $" · {source.Evidence}"));
        }
        foreach (var run in draft.Runs)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Run {run.Run} · first #{run.First.Bib} {TimingReportXml.FormatNet(run.First.NetHundredths!.Value)} · " +
                $"last #{run.Last.Bib} {TimingReportXml.FormatNet(run.Last.NetHundredths!.Value)} · " +
                $"best #{run.BestBib} {TimingReportXml.FormatNet(run.BestHundredths!.Value)} · all A {run.AllResultsA} · {run.Comment}");
            foreach (var missed in run.MissedA) { text.AppendLine(CultureInfo.InvariantCulture, $"Replaced #{missed.Bib} · {missed.Reason} · {missed.TimeFrom}"); }
        }
        void Person(string role, TimingReportPerson p)
        {
            if (p.LastName.Length > 0)
            { text.AppendLine(CultureInfo.InvariantCulture, $"{role} · {p.LastName.ToUpperInvariant()} {p.FirstName} · {p.Nation} {p.Number} {p.Company} {p.Phone} {p.Email}"); }
        }
        void Device(string role, TimingReportDevice? value)
        {
            if (value is not null && value.Model.Length > 0)
            { text.AppendLine(CultureInfo.InvariantCulture, $"{role} · {value.Brand} {value.Model} · serial {value.Serial} · {value.Homologation}"); }
        }
        Person("TD", draft.TechnicalDelegate); Person("Timekeeper", d.Timekeeper); Person("Chief", d.ChiefOfTiming);
        Device("Timer A", d.TimerA); Device("Timer B", d.TimerB); Device("Start", d.StartDevice);
        Device("Start A", d.TimerStartA); Device("Start B", d.TimerStartB); Device("Clock", d.StartClock);
        Device("Finish A", d.FinishCellsA); Device("Finish B", d.FinishCellsB);
        text.AppendLine(CultureInfo.InvariantCulture, $"A {d.ConnectionA} · B {d.ConnectionB} · voice {d.Voice}");
        text.Append(CultureInfo.InvariantCulture, $"XML SHA-256 {XmlHash}");
        return text.ToString();
    }
}
