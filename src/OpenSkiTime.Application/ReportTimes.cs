using System.Security.Cryptography;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

// SourceReference locates an observation or image archived in the event file. "manual" is its historical sentinel
// for a value without an archived observation. Source also distinguishes transient evidence and who confirmed it.
public static class ReportTimes
{
    public static ReportTimeSource SourceOf(TimingReportStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        return stamp.Source ?? stamp.SourceReference switch
        {
            "" or "manual" => new(ReportTimeMethod.Unknown, null, null),
            var key when key.StartsWith(ManualTimestamp.KeyPrefix, StringComparison.Ordinal) => new(ReportTimeMethod.Unknown, key, null),
            var key when key.StartsWith("image:", StringComparison.Ordinal) => new(ReportTimeMethod.Receipt, key, null),
            var key => new(ReportTimeMethod.Captured, key, "OpenSkiTime")
        };
    }

    public static TimingReportStamp Captured(EvidenceTimestamp found)
    {
        ArgumentNullException.ThrowIfNull(found);
        return new(found.Ticks, found.Precision, found.Key)
        { Source = new(ReportTimeMethod.Captured, found.Key, "OpenSkiTime") };
    }

    public static TimingReportStamp Typed(TimingReportStamp stamp, string actor)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        return stamp with { SourceReference = "manual", Source = new(ReportTimeMethod.Operator, null, actor), Verified = false };
    }

    public static TimingReportStamp Agent(TimingReportStamp stamp, ChangeOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.Channel is not (ChangeChannel.Cli or ChangeChannel.Mcp))
        { throw new DomainValidationException("Expected a client time entry."); }
        return stamp with { SourceReference = "manual", Verified = false,
            Source = new(ReportTimeMethod.Agent, null, $"{origin.Channel} · {origin.Client}") };
    }

    public static TimingReportStamp Receipt(TimingReportStamp stamp, TimingReportImage image, string actor)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        ArgumentNullException.ThrowIfNull(image);
        var prefix = $"image:{image.Id:D}:";
        if (!stamp.SourceReference.StartsWith(prefix, StringComparison.Ordinal))
        { throw new DomainValidationException("The selected time no longer belongs to this receipt."); }
        var evidence = $"sha256:{Convert.ToHexString(SHA256.HashData(image.Bytes))}:{stamp.SourceReference[prefix.Length..]}";
        return stamp with { SourceReference = "manual", Verified = false, Source = new(ReportTimeMethod.Receipt, evidence, actor) };
    }

    public static TimingReportStamp DeviceRead(TimingReportStamp stamp, string actor)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        if (!stamp.SourceReference.StartsWith("device:", StringComparison.Ordinal))
        { throw new DomainValidationException("Read the timing device again before accepting this value."); }
        return stamp with { SourceReference = "manual", Verified = false,
            Source = new(ReportTimeMethod.DeviceRead, stamp.SourceReference, actor) };
    }

    public static bool SameReading(TimingReportStamp original, TimingReportStamp proposed)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(proposed);
        var before = SourceOf(original);
        var next = SourceOf(proposed);
        return original.Ticks == proposed.Ticks && original.Precision == proposed.Precision && original.Verified
            && before.Method == next.Method && before.Evidence == next.Evidence;
    }

    public static TimingReportStamp Confirm(TimingReportStamp stamp, string actor, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        var source = SourceOf(stamp);
        if (stamp.Verified && source.ConfirmedAt is not null) { return stamp; }
        return stamp with { Verified = true, Source = source with { ConfirmedBy = actor, ConfirmedAt = at } };
    }

    public static TimingReportDraft Confirm(TimingReportDraft draft, string actor, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(draft);
        TimingReportStamp? Verified(TimingReportStamp? stamp) => stamp is null ? null : Confirm(stamp, actor, at);
        var times = draft.Associations.Select(x => x with { Stamp = Confirm(x.Stamp, actor, at) }).ToArray();
        return WithAssociations(draft with
        {
            Sync = Verified(draft.Sync), HandSync = Verified(draft.HandSync), SyncCheckA = Verified(draft.SyncCheckA),
            SyncCheckB = Verified(draft.SyncCheckB), SyncCheckAStart = Verified(draft.SyncCheckAStart),
            SyncCheckBStart = Verified(draft.SyncCheckBStart)
        }, times);
    }

    public static TimingReportDraft WithAssociations(TimingReportDraft draft, TimingReportAssociation[] times)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(times);
        return draft with
        {
            Associations = times,
            Runs = draft.Runs.Select(r => r with { First = ReportPreparation.Sample(r.Run, r.First, times),
                Last = ReportPreparation.Sample(r.Run, r.Last, times) }).ToArray()
        };
    }
}
