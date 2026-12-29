using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenSkiTime.Persistence;

/// <summary>
/// One open instance of a file. Reading, checking and deleting all go through this handle,
/// so a file that is renamed or replaced under the same path after the check is never the one that is deleted.
/// Deleting through a handle is available on Windows only; elsewhere <see cref="Open"/> returns null and the caller keeps the file.
/// </summary>
internal sealed class OwnedFileHandle : IDisposable
{
    private const uint GenericRead = 0x80000000, Delete = 0x00010000, ReadAttributes = 0x80;
    private const uint ShareAll = 7, OpenExisting = 3, OpenReparsePoint = 0x00200000, ReparseAttribute = 0x400, DirectoryAttribute = 0x10;

    private readonly SafeFileHandle _handle;
    private readonly (uint Volume, uint High, uint Low) _identity;

    private OwnedFileHandle(SafeFileHandle handle, (uint, uint, uint) identity) { _handle = handle; _identity = identity; }

    // Win32 FILETIME: two 32-bit values, so the struct below keeps the native 4-byte alignment (52 bytes in total).
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileTime
    {
        public uint LowDateTime, HighDateTime;
    }

    // Win32 BY_HANDLE_FILE_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte information, int size);

    /// <summary>Opens a regular file (not a link, not a folder) for reading and deleting, or returns null.</summary>
    public static OwnedFileHandle? Open(string path) => OpenRegularFile(path, GenericRead | Delete, ShareAll & ~2u);

    // Keep a regular file at its path while SQLite opens it. Permit readers and writers,
    // but deny rename and delete until the identity check and optional maintenance finish.
    // Attribute-only access does not enforce Windows sharing restrictions.
    public static OwnedFileHandle? Pin(string path) => OpenRegularFile(path, GenericRead, ShareAll & ~4u);

    private static OwnedFileHandle? OpenRegularFile(string path, uint access, uint share)
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        var handle = CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (access == GenericRead || error is 2 or 3) { return null; }
            throw new IOException($"The file could not be opened (error {error}).");
        }
        // A second hard link would have separate capture-lock and WAL paths.
        if (!TryIdentity(handle, out var information) || (information.FileAttributes & (ReparseAttribute | DirectoryAttribute)) != 0
            || (access == GenericRead && information.NumberOfLinks != 1))
        {
            handle.Dispose();
            return null;
        }
        return new OwnedFileHandle(handle, (information.VolumeSerialNumber, information.FileIndexHigh, information.FileIndexLow));
    }

    private static bool TryIdentity(SafeFileHandle handle, out ByHandleFileInformation information) => GetFileInformationByHandle(handle, out information);

    /// <summary>
    /// The identity of the file instance on its volume (volume serial number and file index) as text, or null when the
    /// file system does not provide a usable one. A file that is replaced by a copy gets another identity.
    /// </summary>
    public string? Identity => IdentityText(_identity);

    private static string? IdentityText((uint Volume, uint High, uint Low) identity)
        => identity.Volume == 0 || (identity.High == 0 && identity.Low == 0) ? null
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{identity.Volume:x8}-{identity.High:x8}-{identity.Low:x8}");

    public long Length => RandomAccess.GetLength(_handle);

    public string Sha256Hex(CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (long offset = 0; ;)
        {
            ct.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(_handle, buffer, offset);
            if (read == 0) { break; }
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public string ReadText(int limit = 4096)
    {
        var length = (int)Math.Min(Length, limit);
        var buffer = new byte[length];
        var read = RandomAccess.Read(_handle, buffer, 0);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>True when the path still leads to the file instance this handle holds.</summary>
    public bool IsStillAt(string path)
    {
        using var other = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        return !other.IsInvalid && TryIdentity(other, out var information)
            && (information.FileAttributes & (ReparseAttribute | DirectoryAttribute)) == 0
            && (information.VolumeSerialNumber, information.FileIndexHigh, information.FileIndexLow) == _identity;
    }

    /// <summary>Requests deletion of the held file instance. It takes effect when the handle is closed.</summary>
    public bool MarkForDeletion()
    {
        byte disposition = 1; // FILE_DISPOSITION_INFO is a single BOOLEAN
        return SetFileInformationByHandle(_handle, 4, ref disposition, sizeof(byte));
    }

    public void Dispose() => _handle.Dispose();
}
