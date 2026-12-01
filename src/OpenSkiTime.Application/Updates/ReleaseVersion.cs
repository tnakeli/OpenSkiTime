using System.Globalization;

namespace OpenSkiTime.Application.Updates;

/// <summary>
/// A Semantic Versioning 2.0.0 version (MAJOR.MINOR.PATCH with an optional pre-release label). Build metadata
/// ("+abc123") is accepted and ignored, as it never takes part in precedence. Deterministic and free of I/O.
/// </summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>, IEquatable<ReleaseVersion>
{
    private readonly string[] _preRelease;

    private ReleaseVersion(ulong major, ulong minor, ulong patch, string[] preRelease, bool hasBuildMetadata)
    {
        Major = major; Minor = minor; Patch = patch; _preRelease = preRelease; HasBuildMetadata = hasBuildMetadata;
    }

    /// <summary>True when the parsed text carried "+metadata". It is ignored by precedence and equality but is not
    /// part of <see cref="Text"/>, so production offers reject it rather than link to a different tag.</summary>
    public bool HasBuildMetadata { get; }

    public ulong Major { get; }
    public ulong Minor { get; }
    public ulong Patch { get; }
    public bool IsPreRelease => _preRelease.Length > 0;
    public string PreReleaseLabel => string.Join('.', _preRelease);
    /// <summary>The version without build metadata, for example "0.6.0-preview.2".</summary>
    public string Text => $"{Major}.{Minor}.{Patch}" + (IsPreRelease ? "-" + PreReleaseLabel : "");

    public static ReleaseVersion Parse(string? value)
        => TryParse(value, out var version) ? version : throw new FormatException("Not a valid Semantic Versioning version.");

    public static bool TryParse(string? value, out ReleaseVersion version)
    {
        version = null!;
        if (string.IsNullOrEmpty(value) || value.Length > 128) { return false; }
        var rest = value;
        var plus = rest.IndexOf('+');
        var hasMetadata = plus >= 0;
        if (plus >= 0)
        {
            if (!AreIdentifiers(rest[(plus + 1)..], numericWithoutLeadingZero: false)) { return false; }
            rest = rest[..plus];
        }
        string[] preRelease = [];
        var dash = rest.IndexOf('-');
        if (dash >= 0)
        {
            var label = rest[(dash + 1)..];
            if (!AreIdentifiers(label, numericWithoutLeadingZero: true)) { return false; }
            preRelease = label.Split('.');
            rest = rest[..dash];
        }
        var core = rest.Split('.');
        if (core.Length != 3 || !TryCore(core[0], out var major) || !TryCore(core[1], out var minor) || !TryCore(core[2], out var patch))
        { return false; }
        version = new ReleaseVersion(major, minor, patch, preRelease, hasMetadata);
        return true;
    }

    private static bool TryCore(string part, out ulong number)
    {
        number = 0;
        if (part.Length == 0 || part.Length > 18 || (part.Length > 1 && part[0] == '0') || !part.All(char.IsAsciiDigit)) { return false; }
        number = ulong.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }

    private static bool AreIdentifiers(string value, bool numericWithoutLeadingZero)
    {
        if (value.Length == 0) { return false; }
        foreach (var identifier in value.Split('.'))
        {
            if (identifier.Length == 0 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) { return false; }
            if (numericWithoutLeadingZero && identifier.All(char.IsAsciiDigit) && identifier.Length > 1 && identifier[0] == '0') { return false; }
        }
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) { return 1; }
        var result = Major.CompareTo(other.Major);
        if (result != 0) { return result; }
        result = Minor.CompareTo(other.Minor);
        if (result != 0) { return result; }
        result = Patch.CompareTo(other.Patch);
        if (result != 0) { return result; }
        // A version without a pre-release label is higher than the same version with one.
        if (!IsPreRelease || !other.IsPreRelease) { return other.IsPreRelease.CompareTo(IsPreRelease); }
        for (var i = 0; i < Math.Min(_preRelease.Length, other._preRelease.Length); i++)
        {
            result = CompareIdentifier(_preRelease[i], other._preRelease[i]);
            if (result != 0) { return result; }
        }
        return _preRelease.Length.CompareTo(other._preRelease.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = left.All(char.IsAsciiDigit);
        var rightNumeric = right.All(char.IsAsciiDigit);
        if (leftNumeric && rightNumeric)
        {
            // Numeric identifiers compare as numbers of any length: by length first (no leading zeros), then by digits.
            return left.Length != right.Length ? left.Length.CompareTo(right.Length) : Math.Sign(string.CompareOrdinal(left, right));
        }
        if (leftNumeric != rightNumeric) { return leftNumeric ? -1 : 1; }
        return Math.Sign(string.CompareOrdinal(left, right));
    }

    public bool Equals(ReleaseVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreReleaseLabel);
    public override string ToString() => Text;
    public bool IsNewerThan(ReleaseVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return CompareTo(other) > 0;
    }
    public static bool operator ==(ReleaseVersion? left, ReleaseVersion? right) => left is null ? right is null : left.Equals(right);
    public static bool operator !=(ReleaseVersion? left, ReleaseVersion? right) => !(left == right);
    public static bool operator >(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) > 0;
    public static bool operator <(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) < 0;
    public static bool operator >=(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) >= 0;
    public static bool operator <=(ReleaseVersion? left, ReleaseVersion? right) => Compare(left, right) <= 0;
    private static int Compare(ReleaseVersion? left, ReleaseVersion? right) => left is null ? (right is null ? 0 : -1) : left.CompareTo(right);
}
