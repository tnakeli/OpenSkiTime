using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

// Credentials belong to the current Windows user. The original ZIP is kept outside event files and the repository.
public sealed class FisLocalStore
{
    private readonly ICredentialStore _credential;
    private readonly ICredentialStore _memberCredential;
    private readonly ICredentialStore _fissiCredential;
    private readonly ICredentialStore _fissiYouthCredential;
    private readonly string _archivePath;

    // Two different FIS credentials: the public API key (api.fis-ski.com, X-Api-Key) and the FIS Member Section personal
    // access token (profile.fis-ski.com/api, bearer) that submits competition files. One does not work for the other.
    // The regs.fissi.fi and regs-youth.fissi.fi public APIs have their own keys. An injected API credential without the other injected credentials gets
    // in-memory stores for them, so a test never reads the real Windows credentials.
    public FisLocalStore(string? localDataDirectory = null, ICredentialStore? apiCredential = null, ICredentialStore? memberCredential = null,
        ICredentialStore? fissiCredential = null, ICredentialStore? fissiYouthCredential = null)
    {
        _credential = apiCredential ?? new WindowsCredentialStore("OpenSkiTime.FIS.ApiKey");
        _memberCredential = memberCredential ?? (apiCredential is null ? new WindowsCredentialStore("OpenSkiTime.FIS.MemberToken", compactBlob: true) : new MemoryCredentialStore());
        _fissiCredential = fissiCredential ?? (apiCredential is null ? new WindowsCredentialStore("OpenSkiTime.Fissi.ApiKey") : new MemoryCredentialStore());
        _fissiYouthCredential = fissiYouthCredential ?? (apiCredential is null ? new WindowsCredentialStore("OpenSkiTime.FissiYouth.ApiKey") : new MemoryCredentialStore());
        var directory = localDataDirectory ?? LocalDataDirectory.Path;
        _archivePath = Path.Combine(directory, "fis-points-list.zip");
    }

    public byte[]? LoadList()
    {
        var archive = new FileInfo(_archivePath);
        if (!archive.Exists) { return null; }
        if (archive.Length > 40_000_000 || archive.LinkTarget is not null) { throw new IOException("Check the cached FIS list."); }
        return File.ReadAllBytes(_archivePath);
    }

    public Task SaveListAsync(byte[] bytes) => StoreAsync(bytes, false, null);

    internal Task SaveCheckedListAsync(byte[] bytes, string? expected) => StoreAsync(bytes, true, expected);

    private async Task StoreAsync(byte[] bytes, bool check, string? expected)
    {
        var directory = Path.GetDirectoryName(_archivePath)!;
        Directory.CreateDirectory(directory);
        var temporary = _archivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes);
            // Serialize the final check and atomic rename across desktop windows, including manual downloads.
            using var guard = new FileStream(_archivePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (check && FisPointsListReader.ArchiveId(LoadList()) != expected) { throw new SeriesConflictException(); }
            File.Move(temporary, _archivePath, overwrite: !check || expected is not null);
        }
        finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
    }

    public bool HasApiKey() => _credential.Exists();
    public string? ReadApiKey() => _credential.Read();
    public void SaveApiKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _credential.Save(key.Trim());
    }
    public void RemoveApiKey() => _credential.Remove();

    public bool HasMemberToken() => _memberCredential.Exists();
    public string? ReadMemberToken() => _memberCredential.Read();
    public void SaveMemberToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        _memberCredential.Save(token.Trim());
    }
    public void RemoveMemberToken() => _memberCredential.Remove();

    public bool HasFissiApiKey() => _fissiCredential.Exists();
    public string? ReadFissiApiKey() => _fissiCredential.Read();
    public void SaveFissiApiKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _fissiCredential.Save(key.Trim());
    }
    public void RemoveFissiApiKey() => _fissiCredential.Remove();

    public bool HasFissiYouthApiKey() => _fissiYouthCredential.Exists();
    public string? ReadFissiYouthApiKey() => _fissiYouthCredential.Read();
    public void SaveFissiYouthApiKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _fissiYouthCredential.Save(key.Trim());
    }
    public void RemoveFissiYouthApiKey() => _fissiYouthCredential.Remove();

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        private string? _value;
        public bool Exists() => _value is not null;
        public string? Read() => _value;
        public void Save(string key) => _value = key;
        public void Remove() => _value = null;
    }
}
