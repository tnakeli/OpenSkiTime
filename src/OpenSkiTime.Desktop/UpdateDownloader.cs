using System.Net;
using System.Security.Cryptography;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

internal sealed class UpdateDownloadException(string message) : Exception(message);

internal sealed class UpdateDownloader(HttpClient http, string directory, Action<string, string> verifyInstaller)
{
    private const string Prefix = "OpenSkiTime-update-";

    public async Task<string> DownloadAsync(UpdateManifest offer, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        var token = limit.Token;
        var stem = Path.Combine(directory, Prefix + Guid.NewGuid().ToString("N"));
        var partial = stem + ".partial";
        var final = CachedPath(directory, offer.InstallerSha256);
        var ownsPartial = false;
        try
        {
            using var response = await GetInstallerAsync(new Uri(offer.InstallerUrl), token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != offer.InstallerSize)
            {
                throw new UpdateDownloadException("The server reported an unexpected installer size.");
            }

            Directory.CreateDirectory(directory);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                ownsPartial = true;
                var buffer = new byte[65536];
                long total = 0;
                var lastPercent = -1;
                int read;
                while ((read = await body.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (read > offer.InstallerSize - total)
                    {
                        throw new UpdateDownloadException("The installer is larger than expected.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    total += read;
                    var percent = (int)(100m * total / offer.InstallerSize);
                    if (percent != lastPercent)
                    {
                        progress?.Report(percent);
                        lastPercent = percent;
                    }
                }

                if (total != offer.InstallerSize)
                {
                    throw new UpdateDownloadException("The installer download ended before all bytes arrived.");
                }

                if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(offer.InstallerSha256, StringComparison.Ordinal))
                {
                    throw new UpdateDownloadException("The installer SHA-256 did not match the update offer.");
                }

                file.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            // Recheck the file under a read handle that denies writers. Allow the same-directory publication rename.
            await using var verifiedFile = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var savedHash = await SHA256.HashDataAsync(verifiedFile, token).ConfigureAwait(false);
            if (!Convert.ToHexStringLower(savedHash).Equals(offer.InstallerSha256, StringComparison.Ordinal))
            {
                throw new UpdateDownloadException("The saved installer SHA-256 did not match the update offer.");
            }

            token.ThrowIfCancellationRequested();
            verifyInstaller(partial, offer.Version.Text);
            token.ThrowIfCancellationRequested();
            File.Move(partial, final, overwrite: true);
            ownsPartial = false;
            return final;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateDownloadException("The installer download timed out.");
        }
        finally
        {
            if (ownsPartial) { TryDelete(partial); }
        }
    }

    private async Task<HttpResponseMessage> GetInstallerAsync(Uri uri, CancellationToken token)
    {
        for (var hop = 0; hop <= 5; hop++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
            {
                throw new UpdateDownloadException("The installer server redirected to an unsafe address.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(UpdateClient.DefaultTimeout);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) { return response; }

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                    && response.Headers.Location is { } location && Uri.TryCreate(uri, location, out var next))
                {
                    uri = next;
                    continue;
                }

                throw new UpdateDownloadException($"The installer server returned HTTP {(int)response.StatusCode}.");
            }
        }

        throw new UpdateDownloadException("The installer server redirected too many times.");
    }

    internal static string CachedPath(string directory, string hash)
    {
        if (!IsInstallerHash(hash)) { throw new UpdateDownloadException("Invalid installer SHA-256."); }
        return Path.Combine(directory, Prefix + hash + ".exe");
    }

    internal static bool IsInstallerHash(string? hash)
        => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool SameInstaller(UpdateManifest? first, UpdateManifest? second)
        => first?.Version.Text == second?.Version.Text && first?.InstallerSize == second?.InstallerSize
            && first?.InstallerSha256 == second?.InstallerSha256;

    internal static void CleanStaleFiles(string directory, DateTimeOffset now)
    {
        try
        {
            if (!Directory.Exists(directory)) { return; }
            foreach (var entry in new DirectoryInfo(directory).EnumerateFiles(Prefix + "*"))
            {
                if (!entry.Name.StartsWith(Prefix, StringComparison.Ordinal) || entry.Extension is not (".partial" or ".exe")
                    || !IsOwnedFile(entry)
                    || (entry.Attributes & FileAttributes.ReparsePoint) != 0
                    || entry.LastWriteTimeUtc >= now.UtcDateTime.AddDays(-7))
                {
                    continue;
                }

                TryDelete(entry.FullName);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsOwnedFile(FileInfo entry)
    {
        var suffix = Path.GetFileNameWithoutExtension(entry.Name)[Prefix.Length..];
        return Guid.TryParseExact(suffix, "N", out _) || (entry.Extension == ".exe" && IsInstallerHash(suffix));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
