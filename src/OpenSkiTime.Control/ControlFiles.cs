using System.Security.Cryptography;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public enum ControlFileKind { Series, TabSeparated, PrintableList, Results, Pdf, SkiAlpPro, Replay, Receipt, CategoryRules }

public sealed record FilePreview(string Path, ControlFileKind Kind, string? ContentHash)
{
    public bool Exists => ContentHash is not null;
}

/// <summary>Local file checks shared by previews and execution. Callers choose the type, never the client.</summary>
public sealed class ControlFiles(string settings, Func<string?> openSeries, Func<string?> backups)
{
    internal const int TableByteLimit = 1024 * 1024;
    private static readonly StringComparison s_comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static ControlException Refused() => new(ControlErrors.Blocked,
        "Choose a regular file in a local data folder, outside the application, settings and backup folders.");

    private static string Extension(ControlFileKind kind) => kind switch
    {
        ControlFileKind.Series => ".ost",
        ControlFileKind.TabSeparated => ".tsv",
        ControlFileKind.PrintableList => ".html",
        ControlFileKind.Results => ".xml",
        ControlFileKind.Pdf => ".pdf",
        ControlFileKind.SkiAlpPro => ".scdb",
        ControlFileKind.CategoryRules => CategoryRuleFile.Extension,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static bool Inside(string path, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) { return false; }
        var root = Path.GetFullPath(folder);
        if (!Path.EndsInDirectorySeparator(root)) { root += Path.DirectorySeparatorChar; }
        return path.StartsWith(root, s_comparison);
    }

    private static bool Device(string component)
    {
        var stem = component.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "AUX" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && "0123456789¹²³".Contains(stem[3], StringComparison.Ordinal);
    }

    public string CheckPath(string path, ControlFileKind kind)
    {
        if (kind == ControlFileKind.Receipt)
        {
            if (Path.GetExtension(path).ToUpperInvariant() is not (".PNG" or ".JPG" or ".JPEG" or ".BMP" or ".TIF" or ".TIFF"))
            { throw CommandArguments.Invalid("Give a local PNG, JPEG, BMP or TIFF image."); }
            return CheckLocalPath(path, kind);
        }
        if (kind == ControlFileKind.Replay) { return CheckReplay(path); }
        if (!string.Equals(Path.GetExtension(path), Extension(kind), StringComparison.OrdinalIgnoreCase))
        { throw CommandArguments.Invalid($"Give an absolute local path ending in {Extension(kind)}."); }
        return CheckLocalPath(path, kind);
    }

    // A replay is a growing stream. Check the path both when saving the setting and before opening it.
    public string CheckReplay(string path)
    {
        if (Path.GetExtension(path).ToUpperInvariant() is not (".TXT" or ".ALGE" or ".CSV" or ".LOG"))
        { throw CommandArguments.Invalid("Give a local ALGE ASCII replay (.txt, .alge, .csv or .log)."); }
        return CheckLocalPath(path, ControlFileKind.Replay);
    }

    public string CheckBackupFolder(string path)
        => CheckLocalPath(Path.TrimEndingDirectorySeparator(path), null);

    internal string CheckMusicFolder(string path)
    {
        var full = CheckLocalPath(Path.TrimEndingDirectorySeparator(path), null);
        if (Inside(full + Path.DirectorySeparatorChar, backups())) { throw Refused(); }
        return full;
    }

    // Competition PDFs can be the first file in a single subfolder beside the series.
    // Only the execution step may create it. Never follow a dangling link.
    internal async Task<FilePreview> ReportTargetAsync(string series, string relative, bool createFolder, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetDirectoryName(series)!, relative);
        if (Path.IsPathRooted(relative) || relative.Count(c => c is '/' or '\\') > 1 ||
            !relative.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) { throw Refused(); }
        var full = CheckLocalPath(path, ControlFileKind.Pdf, allowMissingParent: true);
        var folder = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(folder))
        {
            if (!createFolder) { return new(full, ControlFileKind.Pdf, null); }
            Directory.CreateDirectory(folder);
        }
        return await PreviewAsync(full, ControlFileKind.Pdf, source: false, ct);
    }

    private string CheckLocalPath(string path, ControlFileKind? kind, bool allowMissingParent = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        { throw CommandArguments.Invalid("Give an absolute local path."); }
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || root[1] != ':' ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))) { throw Refused(); }
        var parts = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') || p.Contains(':', StringComparison.Ordinal) ||
            p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Device(p))) { throw Refused(); }

        var full = Path.GetFullPath(path);
        if (kind is null) { full += Path.DirectorySeparatorChar; }
        if (Inside(full, settings) || kind is not null && Inside(full, backups()) || Inside(full, AppContext.BaseDirectory) ||
            Inside(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            Inside(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) ||
            Inside(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            !OperatingSystem.IsWindows() && (Inside(full, "/dev") || Inside(full, "/sys") || Inside(full, "/proc")) ||
            openSeries() is { } current && full.Equals(Path.GetFullPath(current), s_comparison)) { throw Refused(); }

        for (var folder = new DirectoryInfo(Path.GetDirectoryName(full)!); folder is not null; folder = folder.Parent)
        {
            if (allowMissingParent && !folder.Exists && folder.LinkTarget is null && !File.Exists(folder.FullName))
            { allowMissingParent = false; continue; }
            allowMissingParent = false;
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) { throw Refused(); }
        }
        if (kind is null)
        {
            if (openSeries() is { } filePath && Inside(filePath, full))
            { throw new ControlException(ControlErrors.Blocked, "Keep automatic backups separate from the open event folder."); }
            return Path.TrimEndingDirectorySeparator(full);
        }
        var file = new FileInfo(full);
        if (file.LinkTarget is not null || Directory.Exists(full) ||
            file.Exists && (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) { throw Refused(); }
        // A live WAL or rollback journal can contain changes absent from the main file's hash.
        // An existing sidecar must never be attached to a newly created event or backup either.
        if (kind is ControlFileKind.Series or ControlFileKind.SkiAlpPro)
        {
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var sidecar = new FileInfo(full + suffix);
                // SQLite can create an empty WAL and its shared-memory index during a read-only
                // schema check. Neither contains a committed page outside the inspected file.
                if (sidecar.LinkTarget is not null || Directory.Exists(sidecar.FullName) ||
                    sidecar.Exists && (!file.Exists || (sidecar.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                        suffix != "-shm" && sidecar.Length > 0))
                { throw new ControlException(ControlErrors.Blocked, "The file has SQLite working files. Close other windows or open it in the application first."); }
            }
        }
        return full;
    }

    public async Task<FilePreview> PreviewAsync(string path, ControlFileKind kind, bool source, CancellationToken ct = default)
    {
        var full = CheckPath(path, kind);
        if (!File.Exists(full))
        {
            if (source) { throw CommandArguments.Invalid("The source file does not exist."); }
            return new(full, kind, null);
        }
        if (!source && kind is ControlFileKind.Series or ControlFileKind.SkiAlpPro)
        { throw new ControlException(ControlErrors.Blocked, "An event file cannot be overwritten. Choose a new file name."); }
        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (kind == ControlFileKind.Receipt && stream.Length is 0 or > 20_000_000 ||
            kind == ControlFileKind.Replay && stream.Length is 0 or > 16_000_000)
        { throw CommandArguments.Invalid("Choose a non-empty image up to 20 MB or timing file up to 16 MB."); }
        if (kind == ControlFileKind.TabSeparated && stream.Length > TableByteLimit)
        { throw CommandArguments.Invalid("The competitor table is too large. Split it into files of at most 1 MiB."); }
        if (kind == ControlFileKind.CategoryRules && stream.Length > CategoryRuleFile.MaxBytes)
        { throw CommandArguments.Invalid("Choose a category rules file of at most 1 MiB."); }
        var hash = await SHA256.HashDataAsync(stream, ct);
        return new(full, kind, Convert.ToHexString(hash));
    }

    public async Task RecheckAsync(FilePreview preview, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (await PreviewAsync(preview.Path, preview.Kind, source: preview.Exists, ct) != preview)
        { throw ReadQuery.Conflict(); }
    }

    // Stage a complete file before the final path check. Hold the reviewed file against writes on Windows
    // while verifying its hash. An export never falls back to overwrite if a file appears in the meantime.
    internal async Task WriteAsync(FilePreview target, byte[] bytes, CancellationToken ct)
    {
        var path = CheckPath(target.Path, target.Kind);
        var staged = Path.Combine(Path.GetDirectoryName(path)!, $".openskitime-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await output.WriteAsync(bytes, ct);
                output.Flush(flushToDisk: true);
            }
            CheckPath(path, target.Kind);
            if (!target.Exists) { File.Move(staged, path); }
            else if (target.Kind == ControlFileKind.CategoryRules)
            {
                ct.ThrowIfCancellationRequested();
                if (!CategoryRuleFile.TryReplace(staged, path, target.ContentHash!)) { throw ReadQuery.Conflict(); }
            }
            else
            {
                await using var old = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (Convert.ToHexString(await SHA256.HashDataAsync(old, ct)) != target.ContentHash) { throw ReadQuery.Conflict(); }
                await RecheckAsync(target, ct);
                File.Replace(staged, path, null);
            }
            created = false;
        }
        finally
        {
            if (created) { File.Delete(staged); }
        }
    }

    /// <summary>Read the bytes that were previewed. No second open after checking their hash.</summary>
    public async Task<byte[]> ReadAsync(FilePreview preview, int maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var full = CheckPath(preview.Path, preview.Kind);
        if (!preview.Exists || !File.Exists(full)) { throw ReadQuery.Conflict(); }
        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (stream.Length > maxBytes) { throw CommandArguments.Invalid("The file is too large."); }
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        if (stream.Length != bytes.Length || Convert.ToHexString(SHA256.HashData(bytes)) != preview.ContentHash)
        { throw ReadQuery.Conflict(); }
        return bytes;
    }
}
