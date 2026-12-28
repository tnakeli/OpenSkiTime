using System.Net;

namespace OpenSkiTime.Integrations;

public sealed class FisPointsDownloader(HttpClient client)
{
    public async Task<byte[]> DownloadAsync(DateOnly effectiveDate, string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsWhiteSpace) || apiKey.Any(char.IsControl))
        { throw new IOException("Set a valid FIS API key in Settings first."); }
        var date = effectiveDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.fis-ski.com/data-feeds/fis-points-lists/normal/AL/download?effectiveDate={date}");
        request.Headers.Accept.ParseAdd("application/octet-stream");
        if (!request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", apiKey))
        {
            throw new IOException("The saved FIS API key cannot be sent as a request header.");
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new IOException($"FIS download failed (HTTP {(int)response.StatusCode}). Check the API key and date.");
        }
        if (response.Content.Headers.ContentLength is > 40_000_000)
        {
            throw new IOException("FIS download is unexpectedly large.");
        }
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > 40_000_000)
            {
                throw new IOException("FIS download is unexpectedly large.");
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }
}
