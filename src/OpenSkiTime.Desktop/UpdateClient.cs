using System.Net;
using System.Net.Http.Headers;
using OpenSkiTime.Application;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

/// <summary>Where update checks go. <see cref="Rehearsal"/> is an explicit developer override that may also offer a pre-release.</summary>
public sealed record UpdateEndpoint(Uri ManifestUri, bool Rehearsal)
{
    public const string ManifestVariable = "OPENSKITIME_UPDATE_MANIFEST";

    public static UpdateEndpoint Default { get; } = new(new Uri(UpdateManifest.DefaultManifestUrl), Rehearsal: false);

    /// <summary>
    /// Reads <c>OPENSKITIME_UPDATE_MANIFEST</c>: unset or blank selects the production manifest; <c>off</c> disables checks
    /// (null); an <c>https://</c> or <c>http://127.0.0.1</c> URL without query string replaces the manifest address for a
    /// rehearsal. Any other value disables checks, so a mistyped override never reaches another host.
    /// </summary>
    public static UpdateEndpoint? FromEnvironmentValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return Default; }
        var text = value.Trim();
        if (text.Equals("off", StringComparison.OrdinalIgnoreCase)) { return null; }
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && IsAllowed(uri) ? new UpdateEndpoint(uri, Rehearsal: true) : null;
    }

    public static UpdateEndpoint? FromEnvironment() => FromEnvironmentValue(Environment.GetEnvironmentVariable(ManifestVariable));

    internal static bool IsAllowed(Uri uri)
    {
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) { return false; }
        if (uri.Scheme == Uri.UriSchemeHttps) { return true; }
        return uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1";
    }
}

public sealed class UpdateCheckException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Fetches the update manifest with one HTTPS GET: no redirects, no cookies, no query string, a short timeout and a 16 KB
/// response limit. The User-Agent is <c>OpenSkiTime/&lt;version&gt;</c>; the request carries no race data. It never talks to
/// the GitHub API. The injected <see cref="HttpClient"/> should come from <see cref="CreateHttpClient"/>; redirect
/// responses are refused here as well.
/// </summary>
public sealed class UpdateClient(HttpClient http, UpdateEndpoint endpoint, string productVersion, TimeSpan? timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public UpdateEndpoint Endpoint { get; } = UpdateEndpoint.IsAllowed(endpoint.ManifestUri)
        ? endpoint : throw new ArgumentException("The update manifest address must be https:// or http://127.0.0.1 without a query string.", nameof(endpoint));

    public static HttpClient CreateHttpClient()
        // MaxResponseDrainSize = 0: disposing an unread (oversized) response closes the connection instead of reading more of the body.
        => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = true, MaxResponseDrainSize = 0 })
        { Timeout = Timeout.InfiniteTimeSpan };

    internal static string UpdatesDirectory => Path.Combine(LocalDataDirectory.Path, "Updates");

    internal Task<string> DownloadInstallerAsync(UpdateManifest offer, IProgress<int> progress, CancellationToken token)
        => new UpdateDownloader(http, UpdatesDirectory, WindowsInstallerVerifier.Verify).DownloadAsync(offer, progress, token);

    /// <summary>Returns the validated manifest; throws <see cref="UpdateCheckException"/> for any failure and
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task<UpdateManifest> CheckAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint.ManifestUri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Name, productVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode != HttpStatusCode.OK) // redirects and every other status are failures
            { throw new UpdateCheckException("The update server answered " + (int)response.StatusCode + "."); }
            if (response.Content.Headers.ContentLength > UpdateManifest.MaxBytes)
            { throw new UpdateCheckException("The update manifest is larger than 16 KB."); }
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[UpdateManifest.MaxBytes + 1];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token)) > 0) { length += read; }
            if (!UpdateManifest.TryParse(buffer.AsSpan(0, length), out var manifest, out var error)) { throw new UpdateCheckException(error); }
            return manifest;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) { throw new UpdateCheckException("The update server did not answer in time.", ex); }
        catch (HttpRequestException ex) { throw new UpdateCheckException("The update server could not be reached.", ex); }
        catch (IOException ex) { throw new UpdateCheckException("The update manifest could not be read.", ex); }
    }

    /// <summary>An installed copy has unins000.exe next to the executable; the portable ZIP and development builds do not.</summary>
    public static bool IsInstalledCopy(string? baseDirectory = null)
        => File.Exists(Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "unins000.exe"));
}
