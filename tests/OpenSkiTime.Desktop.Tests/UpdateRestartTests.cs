using System.Security.Cryptography.X509Certificates;
using OpenSkiTime.Application.Updates;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class UpdateRestartTests : IDisposable
{
    internal const string Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private readonly string _root = Directory.CreateTempSubdirectory("ost restart ").FullName;
    private static readonly UpdateManifest s_offer = new(ReleaseVersion.Parse("2.0.0"), 3, Hash);
    private string PendingPath => Path.Combine(_root, "pending-update.json");
    private string LogPath => Path.Combine(_root, "install-2.0.0.log");
    private string InstallerPath => Path.Combine(_root, $"OpenSkiTime-update-{Hash}.exe");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void OrdinaryAndRefusedCloseNeverLaunch()
    {
        File.WriteAllText(InstallerPath, "abc");
        var restart = NoLaunch();
        var disposals = 0;
        restart.CompleteShutdown(() => disposals++, s_offer);
        Assert.False(File.Exists(PendingPath));

        restart.Begin(s_offer, false, Path.Combine(_root, "race.ost"));
        Assert.True(File.Exists(PendingPath));
        restart.RefuseClose();
        restart.CompleteShutdown(() => disposals++, s_offer);
        Assert.False(File.Exists(PendingPath));
        Assert.Equal(2, disposals);
    }

    [Fact]
    public void AcceptedCloseVerifiesAfterDisposalAndPassesInstallerArguments()
    {
        File.WriteAllText(InstallerPath, "abc");
        var order = new List<string>();
        var restart = new UpdateRestart(_root, "1.0.0", (file, version) =>
        {
            order.Add("verify");
            Assert.Equal(InstallerPath, file);
            Assert.Equal("2.0.0", version);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.OpenWrite(file));
                Assert.Throws<IOException>(() => File.Delete(file));
            }
        }, start =>
        {
            order.Add("launch");
            Assert.Equal(InstallerPath, start.FileName);
            Assert.True(start.UseShellExecute);
            Assert.Equal(new[]
            {
                "/SILENT", "/NOCANCEL", "/NORESTART", "/CLOSEAPPLICATIONS",
                "/LOG=" + LogPath, "/UPDATE=1", "/WAITPID=" + Environment.ProcessId
            }, start.ArgumentList);
            return 0;
        });

        restart.Begin(s_offer, false, Path.Combine(_root, "race.ost"));
        restart.AcceptClose();
        Assert.Empty(order);
        restart.CompleteShutdown(() => order.Add("dispose"), s_offer);

        Assert.Collection(order, step => Assert.Equal("dispose", step), step => Assert.Equal("verify", step), step => Assert.Equal("launch", step));
        Assert.True(File.Exists(PendingPath));
        restart.CompleteShutdown(() => { }, s_offer);
        Assert.Equal(3, order.Count);
    }

    [Theory]
    [InlineData("ab", "size")]
    [InlineData("xyz", "SHA-256")]
    public void FileChangedDuringShutdownPreventsLaunch(string changed, string message)
    {
        File.WriteAllText(InstallerPath, "abc");
        var restart = NoLaunch();
        restart.Begin(s_offer, false, null);
        restart.AcceptClose();

        var error = Assert.Throws<UpdateDownloadException>(() =>
            restart.CompleteShutdown(() => File.WriteAllText(InstallerPath, changed), s_offer));
        Assert.Contains(message, error.Message);
        Assert.False(File.Exists(PendingPath));
    }

    [Theory]
    [InlineData("signature", "Authenticode")]
    [InlineData("signer", "not approved")]
    [InlineData("version", "product version")]
    public void FinalSignatureSignerOrVersionFailurePreventsLaunch(string failure, string message)
    {
        File.WriteAllText(InstallerPath, "abc");
        var restart = NoLaunch((file, version) =>
        {
            switch (failure)
            {
                case "signature" when OperatingSystem.IsWindows():
                    using (WindowsInstallerVerifier.ReadVerifiedSigner(file)) { }
                    break;
                case "signature":
                    throw new UpdateDownloadException("Windows could not verify the Authenticode signature.");
                case "signer":
                    using (var signer = CreateSigner())
                    {
                        WindowsInstallerVerifier.RequireAllowedSigner(signer, "Approved Publisher");
                    }
                    break;
                case "version":
                    WindowsInstallerVerifier.RequireVersion("2.0.0-preview.1", version);
                    break;
            }
        });
        restart.Begin(s_offer, false, null);
        restart.AcceptClose();

        var error = Assert.Throws<UpdateDownloadException>(() => restart.CompleteShutdown(() => { }, s_offer));
        Assert.Contains(message, error.Message);
        Assert.False(File.Exists(PendingPath));
    }

    [Fact]
    public void ReplacedClearedEqualAndOlderOffersCannotLaunch()
    {
        File.WriteAllText(InstallerPath, "abc");
        var restart = NoLaunch();
        foreach (var stale in new[] { null, s_offer with { Version = ReleaseVersion.Parse("3.0.0") },
                     s_offer with { InstallerSize = 4 }, s_offer with { InstallerSha256 = new string('a', 64) } })
        {
            restart.Begin(s_offer, false, null);
            restart.AcceptClose();
            var error = Assert.Throws<UpdateDownloadException>(() => restart.CompleteShutdown(() => { }, stale));
            Assert.Contains("offer changed", error.Message);
            Assert.False(File.Exists(PendingPath));
        }

        foreach (var version in new[] { "0.9.9", "1.0.0", "2.0.0-preview.2" })
        {
            Assert.Throws<UpdateDownloadException>(() =>
                restart.Begin(s_offer with { Version = ReleaseVersion.Parse(version) }, false, null));
            Assert.False(File.Exists(PendingPath));
        }
    }

    [Fact]
    public void ConcurrentRestartsCannotReplaceAnotherAttemptWhileItIsClosingOrInstalling()
    {
        File.WriteAllText(InstallerPath, "abc");
        var firstSeries = Path.Combine(_root, "first.ost");
        var secondSeries = Path.Combine(_root, "second.ost");
        var first = new UpdateRestart(_root, "1.0.0", (_, _) => { }, _ => Environment.ProcessId);
        var second = NoLaunch();
        first.Begin(s_offer, false, firstSeries);
        Assert.Throws<IOException>(() => second.Begin(s_offer, false, secondSeries));
        first.AcceptClose();
        first.CompleteShutdown(() => { }, s_offer);

        var running = Assert.Throws<UpdateDownloadException>(() => second.Begin(s_offer, false, secondSeries));
        Assert.Contains("setup is already running", running.Message);
        var pending = Assert.IsType<PendingUpdate>(second.Consume(["--after-update"]));
        Assert.Equal(firstSeries, pending.SeriesPath);
    }

    [Fact]
    public void LaunchFailureAndDisposalFailureClearConsentAndAllowExplicitRetry()
    {
        File.WriteAllText(InstallerPath, "abc");
        var launches = 0;
        var restart = new UpdateRestart(_root, "1.0.0", (_, _) => { }, _ =>
        {
            if (++launches == 1) { throw new System.ComponentModel.Win32Exception("Synthetic failure"); }
            return 0;
        });
        restart.Begin(s_offer, false, null);
        restart.AcceptClose();
        Assert.Throws<IOException>(() => restart.CompleteShutdown(() => throw new IOException("Synthetic failure"), s_offer));
        Assert.Equal(0, launches);
        Assert.False(File.Exists(PendingPath));

        restart.Begin(s_offer, false, null);
        restart.AcceptClose();
        Assert.Throws<System.ComponentModel.Win32Exception>(() => restart.CompleteShutdown(() => { }, s_offer));
        Assert.False(File.Exists(PendingPath));
        Assert.True(File.Exists(InstallerPath));
        restart.CompleteShutdown(() => { }, s_offer);
        Assert.Equal(1, launches);

        restart.Begin(s_offer, false, null);
        restart.AcceptClose();
        restart.CompleteShutdown(() => { }, s_offer);
        Assert.Equal(2, launches);
        Assert.True(File.Exists(PendingPath));
    }

    [Theory]
    [InlineData("1.0.0", false)]
    [InlineData("2.0.0-preview.1", false)]
    [InlineData("2.0.0", true)]
    public void OnlyFlaggedStartupConsumesPendingStateOnce(string running, bool updated)
    {
        File.WriteAllText(InstallerPath, "abc");
        var seriesPath = Path.Combine(_root, "race.ost");
        var restart = new UpdateRestart(_root, "1.0.0", (_, _) => { }, _ => 0);
        restart.Begin(s_offer, false, seriesPath);
        restart.AcceptClose();
        restart.CompleteShutdown(() => { }, s_offer);
        var startup = NoLaunch(current: running);

        var snapshot = File.ReadAllText(PendingPath);
        Assert.Null(startup.Consume([]));
        Assert.Null(startup.Consume(["--after-update-other"]));
        Assert.Equal(snapshot, File.ReadAllText(PendingPath));
        var pending = Assert.IsType<PendingUpdate>(startup.Consume(["--after-update"]));
        Assert.Equal(new PendingUpdate("1.0.0", "2.0.0", seriesPath, LogPath, Hash), pending);
        Assert.Equal(updated, startup.IsSuccessful(pending));
        Assert.False(File.Exists(PendingPath));
        Assert.Null(startup.Consume(["--after-update"]));
    }

    private UpdateRestart NoLaunch(Action<string, string>? verify = null, string current = "1.0.0")
        => new(_root, current, verify ?? ((_, _) => Assert.Fail("Unexpected verification")),
            _ => { Assert.Fail("Unexpected launch"); return 0; });

    private static X509Certificate2 CreateSigner()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=Synthetic Publisher", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return request.CreateSelfSigned(date, date.AddYears(1));
    }
}
