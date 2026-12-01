using System.Text;
using OpenSkiTime.Application.Updates;
using Xunit;

namespace OpenSkiTime.Tests;

// Release version precedence, strict manifest parsing and the offer rule (docs/automatic-updates-plan.md).
public sealed class UpdateVersionTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("0.6.0", "0.6.0-preview.2")]
    [InlineData("0.6.0-preview.10", "0.6.0-preview.9")]
    [InlineData("0.10.0", "0.9.0")]
    [InlineData("1.0.0", "0.99.99")]
    [InlineData("0.5.10", "0.5.9")]
    [InlineData("0.6.0-preview.2", "0.6.0-preview.1")]
    [InlineData("0.6.0-preview.1", "0.6.0-alpha.1")]
    [InlineData("0.6.0-preview.1.1", "0.6.0-preview.1")]
    [InlineData("0.6.0-preview.a", "0.6.0-preview.99")]
    [InlineData("0.6.0-rc.1", "0.6.0-beta.11")]
    [InlineData("0.6.0-preview.123456789012345678901", "0.6.0-preview.99999999999999999999")]
    [InlineData("0.6.1", "0.6.0")]
    public void FirstVersionHasHigherPrecedence(string higher, string lower)
    {
        var high = ReleaseVersion.Parse(higher);
        var low = ReleaseVersion.Parse(lower);
        Assert.True(high.CompareTo(low) > 0);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high > low);
        Assert.True(low < high);
        Assert.True(high.IsNewerThan(low));
        Assert.False(low.IsNewerThan(high));
    }

    [Fact]
    public void BuildMetadataDoesNotTakePartInPrecedenceOrText()
    {
        var left = ReleaseVersion.Parse("0.6.0+abc123");
        var right = ReleaseVersion.Parse("0.6.0+def456");
        Assert.Equal(0, left.CompareTo(right));
        Assert.True(left == right);
        Assert.Equal("0.6.0", left.Text);
        Assert.Equal("0.6.0-preview.2", ReleaseVersion.Parse("0.6.0-preview.2+build.7").Text);
    }

    [Fact]
    public void ParsedPartsAreExposed()
    {
        var version = ReleaseVersion.Parse("12.34.56-preview.2");
        Assert.Equal((12UL, 34UL, 56UL), (version.Major, version.Minor, version.Patch));
        Assert.True(version.IsPreRelease);
        Assert.Equal("preview.2", version.PreReleaseLabel);
        Assert.False(ReleaseVersion.Parse("1.2.3").IsPreRelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("0.6")]
    [InlineData("0.6.0.1")]
    [InlineData("v0.6.0")]
    [InlineData("0.6.x")]
    [InlineData("-1.0.0")]
    [InlineData("01.0.0")]
    [InlineData("0.06.0")]
    [InlineData("0.6.0-")]
    [InlineData("0.6.0-preview..1")]
    [InlineData("0.6.0-preview.01")]
    [InlineData("0.6.0-pre view")]
    [InlineData("0.6.0+")]
    [InlineData("0.6.0+a..b")]
    [InlineData("0.6.0 ")]
    [InlineData("0.6.0\n")]
    [InlineData("99999999999999999999.0.0")]
    public void InvalidVersionsAreRejected(string? text)
    {
        Assert.False(ReleaseVersion.TryParse(text, out _));
        Assert.Throws<FormatException>(() => ReleaseVersion.Parse(text));
    }

    private static string Manifest(string version = "0.6.0", string size = "290898632", string sha = Hash, string extra = "")
        => $$"""{ "version": {{version}}, "windowsInstaller": { "size": {{size}}, "sha256": {{sha}} {{extra}} } }""";

    private static string Valid(string version = "0.6.0") => Manifest($"\"{version}\"", sha: $"\"{Hash}\"");

    [Fact]
    public void ValidManifestIsParsedAndUrlsAreDerivedFromTheVersionOnly()
    {
        Assert.True(UpdateManifest.TryParse(Valid(), out var manifest, out var error), error);
        Assert.Equal("0.6.0", manifest.Version.Text);
        Assert.Equal(290898632L, manifest.InstallerSize);
        Assert.Equal(Hash, manifest.InstallerSha256);
        Assert.Equal("https://github.com/tnakeli/OpenSkiTime/releases/tag/v0.6.0", manifest.ReleaseNotesUrl);
        Assert.Equal("https://github.com/tnakeli/OpenSkiTime/releases/download/v0.6.0/OpenSkiTime-0.6.0-win-x64-setup.exe", manifest.InstallerUrl);
        Assert.Equal("https://openskiti.me/download/", UpdateManifest.DownloadPageUrl);
        Assert.Equal("https://openskiti.me/updates/v1/latest.json", UpdateManifest.DefaultManifestUrl);
    }

    [Fact]
    public void UrlsInTheManifestAreIgnoredAndNeverUsed()
    {
        var json = $$"""
            { "version": "0.6.0", "releaseNotesUrl": "https://evil.example/notes", "installerUrl": "https://evil.example/setup.exe",
              "windowsInstaller": { "size": 5, "sha256": "{{Hash}}", "url": "https://evil.example/setup.exe", "future": { "a": [1, 2] } },
              "channels": ["x"] }
            """;
        Assert.True(UpdateManifest.TryParse(json, out var manifest, out var error), error);
        Assert.DoesNotContain("evil", manifest.ReleaseNotesUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", manifest.InstallerUrl, StringComparison.Ordinal);
        Assert.Equal(5L, manifest.InstallerSize);
    }

    [Fact]
    public void PreReleaseVersionInManifestIsParsedButOfferedOnlyByTheOfferRule()
    {
        Assert.True(UpdateManifest.TryParse(Valid("0.6.0-preview.2"), out var manifest, out _));
        Assert.Equal("https://github.com/tnakeli/OpenSkiTime/releases/download/v0.6.0-preview.2/OpenSkiTime-0.6.0-preview.2-win-x64-setup.exe", manifest.InstallerUrl);
    }

    public static TheoryData<string> InvalidManifests() => new()
    {
        "",
        "not json",
        "[]",
        "null",
        "\"0.6.0\"",
        "{}",
        $$"""{ "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0" }""",
        $$"""{ "version": 6, "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "v0.6.0", "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6", "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": null, "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": [] }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": "x" }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 0, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": -1, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": "5", "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5.5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 99999999999999999999, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": null, "sha256": "{{Hash}}" } }""",
        """{ "version": "0.6.0", "windowsInstaller": { "size": 5 } }""",
        """{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": null } }""",
        """{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": 12 } }""",
        """{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "" } }""",
        """{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "0123abcd" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "{{Hash.ToUpperInvariant()}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "sha256:{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "{{Hash}}0" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "{{Hash[..63]}}g" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "\ud800{{Hash[..63]}}" } }""",
        $$"""{ "version": "\ud800", "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": " {{Hash[..63]}}" } }""",
        $$"""{ "version": "0.6.0", "windowsInstaller": { "size": 5, "sha256": "{{Hash}}" }""",
    };

    [Theory]
    [MemberData(nameof(InvalidManifests))]
    public void InvalidManifestsAreRejectedWithAReason(string json)
    {
        Assert.False(UpdateManifest.TryParse(json, out var manifest, out var error));
        Assert.Null(manifest);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void ManifestOverSixteenKilobytesIsRejectedEvenWhenOtherwiseValid()
    {
        var padding = new string(' ', UpdateManifest.MaxBytes);
        var json = Valid() + padding;
        Assert.True(Encoding.UTF8.GetByteCount(json) > 16 * 1024);
        Assert.False(UpdateManifest.TryParse(json, out _, out var error));
        Assert.Contains("16 KB", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestOfExactlySixteenKilobytesIsAccepted()
    {
        var valid = Valid();
        var json = valid + new string(' ', 16 * 1024 - Encoding.UTF8.GetByteCount(valid));
        Assert.Equal(16 * 1024, Encoding.UTF8.GetByteCount(json));
        Assert.True(UpdateManifest.TryParse(json, out _, out var error), error);
    }

    [Theory]
    [InlineData("0.5.2", "0.6.0", false, true)]
    [InlineData("0.5.2", "0.5.3", false, true)]
    [InlineData("0.9.0", "0.10.0", false, true)]
    [InlineData("0.6.0-preview.2", "0.6.0", false, true)]
    [InlineData("0.5.2", "0.5.2", false, false)]
    [InlineData("0.5.2", "0.5.1", false, false)]
    [InlineData("0.10.0", "0.9.0", false, false)]
    [InlineData("0.6.0", "0.6.0-preview.2", false, false)]
    [InlineData("0.6.0", "0.6.0-preview.2", true, false)]
    [InlineData("0.5.2", "0.6.0-preview.1", false, false)]
    [InlineData("0.5.2", "0.6.0-preview.1", true, true)]
    [InlineData("0.6.0-preview.1", "0.6.0-preview.2", true, true)]
    [InlineData("0.6.0-preview.2", "0.6.0-preview.2", true, false)]
    [InlineData("0.6.0-preview.2", "0.6.0-preview.1", true, false)]
    [InlineData("0.6.0-preview.9", "0.6.0-preview.10", false, false)]
    [InlineData("0.6.0-preview.9", "0.6.0-preview.10", true, true)]
    public void OfferRuleNeverDowngradesAndOffersPreReleasesOnlyInRehearsal(string current, string offered, bool rehearsal, bool expected)
    {
        Assert.True(UpdateManifest.TryParse(Valid(offered), out var manifest, out var error), error);
        Assert.Equal(expected, UpdateOffer.IsOffered(current, manifest, rehearsal));
        Assert.Equal(expected, UpdateOffer.IsOffered(ReleaseVersion.Parse(current), manifest.Version, rehearsal));
    }

    [Theory]
    [InlineData("0.6.0+build.7", false, false)]
    [InlineData("0.6.0+build.7", true, true)]
    [InlineData("0.5.2+build.7", false, false)]
    public void ProductionRejectsBuildMetadataBecauseTheTagWouldDiffer(string offered, bool rehearsal, bool expected)
    {
        Assert.True(UpdateManifest.TryParse(Valid(offered), out var manifest, out var error), error);
        Assert.True(manifest.Version.HasBuildMetadata);
        Assert.False(ReleaseVersion.Parse("0.6.0").HasBuildMetadata);
        Assert.Equal(expected, UpdateOffer.IsOffered("0.5.2", manifest, rehearsal));
    }

    [Fact]
    public void UnparsableCurrentVersionIsNeverOffered()
    {
        Assert.True(UpdateManifest.TryParse(Valid("9.9.9"), out var manifest, out _));
        Assert.False(UpdateOffer.IsOffered("not a version", manifest));
        Assert.Throws<ArgumentNullException>(() => UpdateOffer.IsOffered("0.5.2", null!));
    }
}
