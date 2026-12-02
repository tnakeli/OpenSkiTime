using System.Text.Json;

namespace OpenSkiTime.Application.Updates;

/// <summary>
/// The update manifest published at openskiti.me/updates/v1/latest.json: the newest stable version plus the size and
/// SHA-256 of its Windows installer. It carries no URLs; every address is derived from the validated version, so
/// network data never decides what is downloaded or opened. Parsing is strict and typed; unknown properties are ignored.
/// </summary>
public sealed record UpdateManifest(ReleaseVersion Version, long InstallerSize, string InstallerSha256)
{
    public const int MaxBytes = 16 * 1024;
    public const string DefaultManifestUrl = "https://openskiti.me/updates/v1/latest.json";
    public const string DownloadPageUrl = "https://openskiti.me/download/";

    /// <summary>GitHub release page of the offered version (What's new).</summary>
    public string ReleaseNotesUrl => $"{ProductInfo.RepositoryUrl}/releases/tag/v{Version.Text}";
    public string InstallerUrl
        => $"{ProductInfo.RepositoryUrl}/releases/download/v{Version.Text}/OpenSkiTime-{Version.Text}-win-x64-setup.exe";

    public static bool TryParse(ReadOnlySpan<byte> json, out UpdateManifest manifest, out string error)
    {
        manifest = null!;
        if (json.Length > MaxBytes) { error = "The update manifest is larger than 16 KB."; return false; }
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "The update manifest is not a JSON object."; return false; }
            if (!root.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String
                || !ReleaseVersion.TryParse(versionElement.GetString(), out var version))
            { error = "The update manifest has no valid version."; return false; }
            if (!root.TryGetProperty("windowsInstaller", out var installer) || installer.ValueKind != JsonValueKind.Object)
            { error = "The update manifest has no windowsInstaller object."; return false; }
            if (!installer.TryGetProperty("size", out var sizeElement) || sizeElement.ValueKind != JsonValueKind.Number
                || !sizeElement.TryGetInt64(out var size) || size <= 0)
            { error = "The update manifest has no valid installer size."; return false; }
            if (!installer.TryGetProperty("sha256", out var hashElement) || hashElement.ValueKind != JsonValueKind.String
                || !IsLowercaseSha256(hashElement.GetString()))
            { error = "The update manifest has no valid installer SHA-256."; return false; }
            manifest = new UpdateManifest(version, size, hashElement.GetString()!);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error = "The update manifest is not valid JSON.";
            return false;
        }
    }

    public static bool TryParse(string json, out UpdateManifest manifest, out string error)
        => TryParse(System.Text.Encoding.UTF8.GetBytes(json), out manifest, out error);

    private static bool IsLowercaseSha256(string? value)
        => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
