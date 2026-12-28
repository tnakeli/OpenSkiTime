using OpenSkiTime.AiControl;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ControlFileTests : IDisposable
{
    private readonly BackupFolder _folder = new();
    public void Dispose() => _folder.Dispose();
    private ControlFiles Files => new(_folder.PathFor("preferences"), () => _folder.PathFor("open.ost"), () => _folder.Backups);

    [Fact]
    public async Task OnlyRegularLocalFilesOfTheRequestedTypeCanBeUsed()
    {
        Directory.CreateDirectory(_folder.Backups);
        Directory.CreateDirectory(_folder.PathFor("preferences"));
        foreach (var path in new[]
        {
            "relative.ost", @"\\host\share\race.ost", @"\\?\C:\race.ost", @"\\.\PhysicalDrive0.ost",
            "//host/share/race.ost", _folder.PathFor("open.ost"), _folder.PathFor("other.exe"),
            _folder.PathFor("COM1.ost"), _folder.PathFor("race.ost:stream.ost"), _folder.PathFor("missing/race.ost"),
            _folder.PathFor("preferences/hidden.ost"), _folder.PathFor("Backups/saved.ost"),
            _folder.PathFor("preferences/../other.ost"), Path.Combine(AppContext.BaseDirectory, "race.ost")
        })
        {
            await Assert.ThrowsAsync<ControlException>(() => Files.PreviewAsync(path, ControlFileKind.Series, false));
        }
        var allowed = _folder.PathFor("Backups2.ost");
        Assert.False((await Files.PreviewAsync(allowed, ControlFileKind.Series, false)).Exists);
        await File.WriteAllTextAsync(allowed, "Synthetic");
        await Assert.ThrowsAsync<ControlException>(() => Files.PreviewAsync(allowed, ControlFileKind.Series, false));
    }

    [Fact]
    public async Task SQLiteWorkingFilesCannotSupplyUnreviewedDataOrBeAttachedToNewEvents()
    {
        var path = _folder.PathFor("target.ost");
        await File.WriteAllBytesAsync(path + "-wal", []);
        await Assert.ThrowsAsync<ControlException>(() => Files.PreviewAsync(path, ControlFileKind.Series, false));
        await File.WriteAllTextAsync(path, "Synthetic");
        await File.WriteAllBytesAsync(path + "-shm", new byte[32]);
        var inspected = await Files.PreviewAsync(path, ControlFileKind.Series, true);
        await File.WriteAllTextAsync(path + "-wal", "New pages");
        await Assert.ThrowsAsync<ControlException>(() => Files.RecheckAsync(inspected));
        await File.WriteAllBytesAsync(path + "-wal", []);
        await File.WriteAllTextAsync(path + "-journal", "Recovery required");
        await Assert.ThrowsAsync<ControlException>(() => Files.RecheckAsync(inspected));
    }

    [Fact]
    public async Task EqualLengthReplacementInvalidatesTheAcceptedSourceAndTheDestination()
    {
        var path = _folder.PathFor("entries.tsv");
        var target = await Files.PreviewAsync(path, ControlFileKind.TabSeparated, false);
        await File.WriteAllTextAsync(path, "first");
        await Assert.ThrowsAsync<ControlException>(() => Files.RecheckAsync(target));
        var preview = await Files.PreviewAsync(path, ControlFileKind.TabSeparated, true);
        Assert.Equal("first"u8.ToArray(), await Files.ReadAsync(preview, 5));
        await Assert.ThrowsAsync<ControlException>(() => Files.ReadAsync(preview, 4));
        await File.WriteAllTextAsync(path, "other");
        Assert.Equal(ControlErrors.Conflict, (await Assert.ThrowsAsync<ControlException>(() => Files.ReadAsync(preview, 5))).Code);
        await Assert.ThrowsAsync<ControlException>(() => Files.RecheckAsync(preview));
        Assert.Equal("other", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ALinkInAnyComponentIsRefused()
    {
        var path = _folder.PathFor("linked");
        Directory.CreateDirectory(_folder.Backups);
        try { Directory.CreateSymbolicLink(path, _folder.Backups); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { Assert.Skip("Creating links requires Windows developer mode."); }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        { Assert.Skip("Creating links requires Windows developer mode."); }
        await Assert.ThrowsAsync<ControlException>(() => Files.PreviewAsync(Path.Combine(path, "file.pdf"), ControlFileKind.Pdf, false));
        var link = _folder.PathFor("linked.pdf");
        File.CreateSymbolicLink(link, _folder.PathFor("missing.pdf"));
        await Assert.ThrowsAsync<ControlException>(() => Files.PreviewAsync(link, ControlFileKind.Pdf, false));
    }
}
