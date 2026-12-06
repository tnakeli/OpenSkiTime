using System.Net;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OpenSkiTime.Application.Updates;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class UpdateInstallerTests : IDisposable
{
    private const string Sha256OfAbc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private static readonly string[] s_expectedRequests =
    [
        "https://github.com/tnakeli/OpenSkiTime/releases/download/v9.1.0-preview.2/OpenSkiTime-9.1.0-preview.2-win-x64-setup.exe",
        "https://example.org/release/installer",
        "https://example.org/release/asset?ticket=synthetic"
    ];
    private readonly string _root = Directory.CreateTempSubdirectory("ost-update-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task PublishesOnlyAfterAllChecksAndFollowsHttpsRedirects()
    {
        var requests = new List<string>();
        using var http = Client(uri =>
        {
            requests.Add(uri.AbsoluteUri);
            return requests.Count switch
            {
                1 => Redirect("https://example.org/release/installer"),
                2 => Redirect("asset?ticket=synthetic"),
                _ => Body("abc"u8.ToArray())
            };
        });
        var verified = false;
        var downloader = new UpdateDownloader(http, _root, (path, version) =>
        {
            Assert.Equal("9.1.0-preview.2", version);
            Assert.EndsWith(".partial", path);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(_root)));
            Assert.Equal("abc", File.ReadAllText(path));
            verified = true;
        });

        var result = await downloader.DownloadAsync(Offer(), null, CancellationToken.None);

        Assert.True(verified);
        Assert.Equal(s_expectedRequests, requests);
        Assert.EndsWith(".exe", result);
        Assert.Equal(result, Assert.Single(Directory.GetFiles(_root)));
        Assert.Equal("abc", File.ReadAllText(result));
    }

    [Fact]
    public async Task RejectsHttpRedirectBeforeRequestingIt()
    {
        var requests = 0;
        using var http = Client(_ =>
        {
            requests++;
            return Redirect("http://example.org/installer");
        });
        var downloader = new UpdateDownloader(http, _root, (_, _) => Assert.Fail("Unexpected verification"));

        var error = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(Offer(), null, CancellationToken.None));
        Assert.Contains("unsafe address", error.Message);
        Assert.Equal(1, requests);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("ab", "before all bytes")]
    [InlineData("abcd", "larger than expected")]
    [InlineData("bad", "SHA-256")]
    public async Task RejectsInvalidStreamingBodyAndRemovesPartial(string bytes, string message)
    {
        using var http = Client(_ => Body(System.Text.Encoding.ASCII.GetBytes(bytes)));
        var downloader = new UpdateDownloader(http, _root, (_, _) => Assert.Fail("Unexpected verification"));

        var error = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(Offer(), null, CancellationToken.None));
        Assert.Contains(message, error.Message);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CancelAfterPartialWriteAndRetryAfterVerificationFailure()
    {
        using var http = Client(_ => Body("abc"u8.ToArray()));
        using var cancel = new CancellationTokenSource();
        var attempts = 0;
        var downloader = new UpdateDownloader(http, _root, (_, _) =>
        {
            if (++attempts == 1) { throw new UpdateDownloadException("Signature rejected."); }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(Offer(),
            new InlineProgress(percent =>
            {
                Assert.Equal(100, percent);
                Assert.EndsWith(".partial", Assert.Single(Directory.GetFiles(_root)));
                cancel.Cancel();
            }), cancel.Token));
        Assert.Equal(0, attempts);
        Assert.Empty(Directory.GetFiles(_root));

        var error = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(Offer(), null, CancellationToken.None));
        Assert.Equal("Signature rejected.", error.Message);
        Assert.Empty(Directory.GetFiles(_root));

        var result = await downloader.DownloadAsync(Offer(), null, CancellationToken.None);
        Assert.Equal(2, attempts);
        Assert.Equal(result, Assert.Single(Directory.GetFiles(_root)));
    }

    [Fact]
    public void CleanupRemovesOnlyStaleOwnedFiles()
    {
        var now = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        var partial = AddFile("OpenSkiTime-update-12345678901234567890123456789012.partial", 8);
        var installer = AddFile("OpenSkiTime-update-12345678901234567890123456789012.exe", 8);
        var fresh = AddFile("OpenSkiTime-update-22345678901234567890123456789012.partial", 1);
        var unrelated = AddFile("OpenSkiTime-update-notes.exe", 8);
        var otherExtension = AddFile("OpenSkiTime-update-12345678901234567890123456789012.txt", 8);

        UpdateDownloader.CleanStaleFiles(_root, now);

        Assert.False(File.Exists(partial));
        Assert.False(File.Exists(installer));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(otherExtension));

        string AddFile(string name, int days)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, "synthetic");
            File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-days));
            return path;
        }
    }

    [Fact]
    public void ReleaseSigningConfigurationMatchesTheProductionAllowlist()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "OpenSkiTime.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var configuredPin = Assert.Single(File.ReadLines(Path.Combine(root.FullName, "deploy", "windows", "signing-certificate.txt"))
            .Select(line => line.Trim()), line => line.Length > 0 && !line.StartsWith('#'));
        Assert.Matches("^[0-9A-Fa-f]{40}$", configuredPin);
        Assert.True(WindowsInstallerVerifier.IsAllowedSigner(null, configuredPin, WindowsInstallerVerifier.ReleaseSigners));
        Assert.False(WindowsInstallerVerifier.IsAllowedSigner("Open Source Developer Teemu Johannes Niemi",
            new string('0', 40), WindowsInstallerVerifier.ReleaseSigners));
    }

    [Fact]
    public void UsesExactCertificateCommonNameAndNormalizedThumbprint()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Synthetic Publisher, O=Synthetic Company", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        WindowsInstallerVerifier.RequireAllowedSigner(certificate, "Other\r\n Synthetic Publisher \r\n");
        var thumbprint = string.Join(":", certificate.Thumbprint.ToLowerInvariant().Chunk(2).Select(pair => new string(pair)));
        WindowsInstallerVerifier.RequireAllowedSigner(certificate, "\u200e" + thumbprint);
        foreach (var incorrect in new[] { "Synthetic", "synthetic publisher", "Synthetic Company", new string('0', 40) })
        {
            Assert.Throws<UpdateDownloadException>(() => WindowsInstallerVerifier.RequireAllowedSigner(certificate, incorrect));
        }
    }

    [Theory]
    [InlineData("9.1.0", "9.1.0", true)]
    [InlineData("9.1.0-preview.2", "9.1.0-preview.2", true)]
    [InlineData("9.1.0.0", "9.1.0", false)]
    [InlineData("9.1.0.0", "9.1.0-preview.2", false)]
    [InlineData("9.1.0", "9.1.0-preview.2", false)]
    [InlineData("9.1.0-preview.2", "9.1.0", false)]
    [InlineData("9.1.0-preview.2+build", "9.1.0-preview.2", false)]
    [InlineData("9.1.0-PREVIEW.2", "9.1.0-preview.2", false)]
    [InlineData(null, "9.1.0", false)]
    // The product version an Inno Setup installer reports, as read from the published 0.6.1 installer.
    [InlineData("0.6.1                                             ", "0.6.1", true)]
    [InlineData("9.1.0-preview.2 ", "9.1.0-preview.2", true)]
    [InlineData(" 9.1.0", "9.1.0", false)]
    [InlineData("9.1.0 x", "9.1.0", false)]
    public void RequiresExactProductVersion(string? actual, string expected, bool matches)
    {
        if (matches) { WindowsInstallerVerifier.RequireVersion(actual, expected); }
        else { Assert.Throws<UpdateDownloadException>(() => WindowsInstallerVerifier.RequireVersion(actual, expected)); }
    }

    [Fact]
    public void WindowsTrustRejectsUnsignedAndModifiedPeAndRejectsAnUnpinnedTrustedSigner()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var signedHost = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        var partial = Path.Combine(_root, "signed.partial");
        File.Copy(signedHost, partial);
        using var locked = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using (var signer = WindowsInstallerVerifier.ReadVerifiedSigner(partial))
        {
            Assert.NotEmpty(signer.Thumbprint);
        }
        var signerError = Assert.Throws<UpdateDownloadException>(() => WindowsInstallerVerifier.Verify(partial, "9.1.0"));
        Assert.Contains("signing certificate is not approved", signerError.Message);

        var bytes = File.ReadAllBytes(signedHost);
        using var reader = new PEReader(new MemoryStream(bytes));
        var certificateOffset = reader.PEHeaders.PEHeader!.CertificateTableDirectory.RelativeVirtualAddress;
        Assert.True(certificateOffset > 0);
        var section = reader.PEHeaders.SectionHeaders.First(section => section.Name == ".text");
        bytes[section.PointerToRawData] ^= 1;
        var modified = Path.Combine(_root, "modified.exe");
        File.WriteAllBytes(modified, bytes);
        Assert.Contains("Authenticode", Assert.Throws<UpdateDownloadException>(
            () => WindowsInstallerVerifier.Verify(modified, "9.1.0")).Message);

        bytes[section.PointerToRawData] ^= 1;
        // The PE security directory is the fifth data directory in either optional header format.
        var optional = reader.PEHeaders.PEHeaderStartOffset;
        var directories = reader.PEHeaders.PEHeader.Magic == PEMagic.PE32Plus ? 112 : 96;
        Array.Clear(bytes, optional + directories + 4 * 8, 8);
        var unsigned = Path.Combine(_root, "unsigned.exe");
        File.WriteAllBytes(unsigned, bytes.AsSpan(0, certificateOffset).ToArray());
        Assert.Contains("Authenticode", Assert.Throws<UpdateDownloadException>(
            () => WindowsInstallerVerifier.Verify(unsigned, "9.1.0")).Message);
    }

    private static UpdateManifest Offer()
    {
        Assert.True(ReleaseVersion.TryParse("9.1.0-preview.2", out var version));
        return new UpdateManifest(version, 3, Sha256OfAbc);
    }

    private static HttpClient Client(Func<Uri, HttpResponseMessage> respond) => new(new FakeHandler(respond));
    private static HttpResponseMessage Body(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(new UnknownLengthStream(bytes))
    };

    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) }
    };

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class FakeHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
