using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

internal sealed record PendingUpdate(string OldVersion, string TargetVersion, string? SeriesPath, string LogPath, string InstallerHash);

internal sealed class UpdateRestart(string directory, string currentVersion, Action<string, string> verifyInstaller,
    Func<ProcessStartInfo, int> startInstaller)
{
    internal const string AfterUpdateArgument = "--after-update";
    private const int PendingLimit = 256 * 1024;
    private string PendingPath => Path.Combine(directory, "pending-update.json");
    private (PendingUpdate Pending, UpdateManifest Offer, bool Rehearsal)? _attempt;
    private FileStream? _pendingLock;
    private bool _closeAccepted;

    public static bool IsSupported(bool installedCopy) => installedCopy && OperatingSystem.IsWindows();

    public void Begin(UpdateManifest offer, bool rehearsal, string? seriesPath)
    {
        if (_attempt is not null) { throw new InvalidOperationException("An update restart is already in progress."); }
        RequireNewerOffer(offer, rehearsal);
        var pending = new PendingUpdate(currentVersion, offer.Version.Text, seriesPath,
            GetLogPath(offer.Version.Text), offer.InstallerSha256);
        Directory.CreateDirectory(directory);
        _pendingLock = LockPendingFile();
        var temporary = PendingPath + ".tmp";
        try
        {
            if (File.Exists(PendingPath) && IsInstallerRunning(_pendingLock))
            {
                throw new UpdateDownloadException("Windows setup is already running. Wait for it to finish.");
            }
            RecordInstallerProcess(_pendingLock, 0);
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, pending);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, PendingPath, overwrite: true);
            _attempt = (pending, offer, rehearsal);
        }
        catch
        {
            try { File.Delete(temporary); }
            finally { ReleasePendingLock(); }
            throw;
        }
    }

    public bool HasPendingRestart => _attempt is not null;

    public void AcceptClose() => _closeAccepted = _attempt is not null;

    public void RefuseClose()
    {
        if (_attempt is null) { return; }
        try { File.Delete(PendingPath); }
        finally
        {
            _attempt = null;
            _closeAccepted = false;
            ReleasePendingLock();
        }
    }

    // Invoke at lifetime exit. Disposal must complete before we validate and start a process.
    public void CompleteShutdown(Action dispose, UpdateManifest? currentOffer)
    {
        try
        {
            dispose();
            if (!_closeAccepted || _attempt is not { } attempt) { return; }
            if (!UpdateDownloader.SameInstaller(attempt.Offer, currentOffer))
            {
                throw new UpdateDownloadException("The update offer changed. Check for updates again.");
            }
            RequireNewerOffer(attempt.Offer, attempt.Rehearsal);
            var installerPath = UpdateDownloader.CachedPath(directory, attempt.Offer.InstallerSha256);
            // Keep the handle open across the signature checks and process creation to deny writes and replacement.
            using var installer = OpenCheckedInstaller(installerPath, attempt.Offer);
            verifyInstaller(installerPath, attempt.Pending.TargetVersion);
            var start = new ProcessStartInfo(installerPath) { UseShellExecute = true };
            foreach (var argument in new[]
            {
                "/SILENT", "/NOCANCEL", "/NORESTART", "/CLOSEAPPLICATIONS",
                "/LOG=" + attempt.Pending.LogPath, "/UPDATE=1",
                "/WAITPID=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
            })
            {
                start.ArgumentList.Add(argument);
            }
            var installerPid = startInstaller(start);
            _attempt = null; // The restarted application owns the pending file now.
            if (_pendingLock is { } pendingLock) { RecordInstallerProcess(pendingLock, installerPid); }
        }
        finally
        {
            try { RefuseClose(); }
            finally { ReleasePendingLock(); }
        }
    }

    public void VerifyCachedInstaller(UpdateManifest offer)
    {
        var path = UpdateDownloader.CachedPath(directory, offer.InstallerSha256);
        using var installer = OpenCheckedInstaller(path, offer);
        verifyInstaller(path, offer.Version.Text);
    }

    public PendingUpdate? Consume(string[]? args)
    {
        if (args?.Contains(AfterUpdateArgument, StringComparer.Ordinal) != true) { return null; }
        if (!Directory.Exists(directory)) { return null; }
        using var pendingLock = LockPendingFile();
        try
        {
            using var file = File.OpenRead(PendingPath);
            if (file.Length > PendingLimit) { throw new JsonException("Update restart information is too large."); }
            var pending = JsonSerializer.Deserialize<PendingUpdate>(file);
            if (pending is null || !ReleaseVersion.TryParse(pending.TargetVersion, out var target)
                || !ReleaseVersion.TryParse(pending.OldVersion, out var old) || !target.IsNewerThan(old)
                || pending.LogPath != GetLogPath(target.Text)
                || !UpdateDownloader.IsInstallerHash(pending.InstallerHash)
                || (pending.SeriesPath is { } path && !Path.IsPathFullyQualified(path)))
            {
                throw new JsonException("Invalid update restart information.");
            }
            return pending;
        }
        catch (FileNotFoundException) { return null; }
        finally { File.Delete(PendingPath); }
    }

    public bool IsSuccessful(PendingUpdate pending)
        => ReleaseVersion.TryParse(currentVersion, out var running) && running.Text == pending.TargetVersion;

    public void CleanInstalledFile(PendingUpdate pending)
    {
        try { File.Delete(UpdateDownloader.CachedPath(directory, pending.InstallerHash)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void RequireNewerOffer(UpdateManifest offer, bool rehearsal)
    {
        if (!UpdateOffer.IsOffered(currentVersion, offer, rehearsal))
        {
            throw new UpdateDownloadException("The installer is no longer a newer update for this copy.");
        }
    }

    private static FileStream OpenCheckedInstaller(string path, UpdateManifest offer)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            if (file.Length != offer.InstallerSize)
            {
                throw new UpdateDownloadException("The saved installer size did not match the update offer.");
            }
            if (!Convert.ToHexStringLower(SHA256.HashData(file)).Equals(offer.InstallerSha256, StringComparison.Ordinal))
            {
                throw new UpdateDownloadException("The saved installer SHA-256 did not match the update offer.");
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private string GetLogPath(string version) => Path.Combine(directory, $"install-{version}.log");

    private FileStream LockPendingFile() => new(PendingPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void RecordInstallerProcess(FileStream file, int pid)
    {
        Span<byte> data = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(data, pid);
        file.Position = 0;
        file.Write(data);
        file.SetLength(data.Length);
        file.Flush(flushToDisk: true);
    }

    private static bool IsInstallerRunning(FileStream file)
    {
        if (file.Length == 0) { return false; }
        Span<byte> data = stackalloc byte[sizeof(int)];
        file.ReadExactly(data);
        var pid = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (pid <= 0) { return false; }
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; } // The installer already exited.
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new UpdateDownloadException($"Could not check whether the previous installer is still running. {ex.Message}");
        }
    }

    private void ReleasePendingLock()
    {
        _pendingLock?.Dispose();
        _pendingLock = null;
    }
}
