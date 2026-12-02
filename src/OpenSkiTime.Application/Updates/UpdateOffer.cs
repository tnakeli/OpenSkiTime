namespace OpenSkiTime.Application.Updates;

/// <summary>
/// Decides whether a manifest version is offered. Never offers an equal or older version (no downgrade). In production
/// only stable releases are offered; a rehearsal (explicit manifest override) may also offer a pre-release.
/// </summary>
public static class UpdateOffer
{
    public static bool IsOffered(ReleaseVersion current, ReleaseVersion offered, bool allowPreRelease = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(offered);
        // Production offers only a plain vX.Y.Z release: build metadata would make the release tag differ from the version.
        return offered.IsNewerThan(current) && (allowPreRelease || (!offered.IsPreRelease && !offered.HasBuildMetadata));
    }

    public static bool IsOffered(string currentVersion, UpdateManifest manifest, bool allowPreRelease = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return ReleaseVersion.TryParse(currentVersion, out var current) && IsOffered(current, manifest.Version, allowPreRelease);
    }
}
