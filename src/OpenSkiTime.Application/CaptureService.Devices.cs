using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public sealed partial class CaptureService
{
    private static TimingRole HandTimingRole(AuxiliaryTimingRole role) => role == AuxiliaryTimingRole.HandFinish
        ? TimingRole.HandFinish : TimingRole.HandStart;

    // The capture of one hand clock, validated on its own: a wrong setting of the other hand clock or the B Clock never
    // keeps this one from recording. A valid B Clock and a valid other hand clock are included, so a device they will
    // open is refused here already, before any capture starts; devices of live captures are refused again when it opens.
    public static TimingCaptureSource HandCapture(TimingRoleConfiguration configuration, AuxiliaryTimingRole role, DateOnly date, DateTimeOffset? since, string? clockGroup = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var own = configuration.ForHandClock(HandTimingRole(role));
        own.Validate();
        if (configuration.HasBackupClock && IsValid(configuration.WithoutHandClocks()))
        { own = own with { Assignments = own.Assignments.Concat(configuration.Assignments.Where(x => x.Role.IsBackup)).ToArray() }; }
        var other = HandTimingRole(role == AuxiliaryTimingRole.HandStart ? AuxiliaryTimingRole.HandFinish : AuxiliaryTimingRole.HandStart);
        // The other hand clock counts only when it can open itself (with the same B Clock), so its own conflict never
        // keeps this one from recording.
        if (configuration.Find(other) is { } otherHand
            && IsValid(configuration.ForHandClock(other) with { Assignments = configuration.ForHandClock(other).Assignments.Concat(own.Assignments.Where(x => x.Role.IsBackup)).ToArray() }))
        { own = own.With(otherHand); }
        own.Validate();
        return own.HandCapture(role, date, since, clockGroup);

        static bool IsValid(TimingRoleConfiguration candidate)
        {
            try { candidate.Validate(); return true; }
            catch (DomainValidationException) { return false; }
        }
    }


    public static bool SameLocalTimingEndpoint(CaptureOptions left, CaptureOptions right)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        var leftUsb = left.Device.Contains("Timy", StringComparison.Ordinal) && left.Device.Contains("USB", StringComparison.Ordinal);
        var rightUsb = right.Device.Contains("Timy", StringComparison.Ordinal) && right.Device.Contains("USB", StringComparison.Ordinal);
        if (leftUsb && rightUsb)
        {
            var leftId = left.Endpoint.Replace("Timy USB", "", StringComparison.Ordinal).Trim();
            var rightId = right.Endpoint.Replace("Timy USB", "", StringComparison.Ordinal).Trim();
            return TimyUsbIdentity.MayBeSame(leftId, rightId);
        }
        if (left.Device.Contains("ALGE Results", StringComparison.Ordinal) && right.Device.Contains("ALGE Results", StringComparison.Ordinal))
        {
            static IEnumerable<string> Devices(CaptureOptions o) => (o.Routes is { } routes ? routes.Select(x => x.DeviceId?.Trim())
                : new[] { o.StartDeviceId?.Trim(), o.FinishDeviceId?.Trim() }).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!);
            return Devices(left).Intersect(Devices(right), StringComparer.Ordinal).Any();
        }
        return IsSerial(left) && IsSerial(right) && string.Equals(left.Endpoint.Trim(), right.Endpoint.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSerial(CaptureOptions options) => options.Device.Contains("serial", StringComparison.OrdinalIgnoreCase);
}
