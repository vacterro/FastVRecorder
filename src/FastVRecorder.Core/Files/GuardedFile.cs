using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastVRecorder.Core.Files;

/// <summary>Access a guarded handle asks for. Only the delete modes request DELETE.</summary>
public enum GuardedAccess
{
    Read,
    ReadWrite,
    ReadDelete,
    ReadWriteDelete,
}

/// <summary>
/// One pathname opened without following reparse points, with the object identity and the handle
/// kept together. Reads, writes and deletion all go through this handle, so a replacement at the
/// pathname is never read, truncated or deleted: the operations address the file object that was
/// inspected, not whatever now carries the name.
/// </summary>
public sealed class GuardedFile : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private bool _disposed;

    private GuardedFile(string path, SafeFileHandle handle, FileStream stream, FileIdentity identity)
    {
        Path = path;
        _handle = handle;
        _stream = stream;
        Identity = identity;
    }

    public string Path { get; }

    public FileIdentity Identity { get; }

    /// <summary>The open stream. Reads and writes here are bound to <see cref="Identity"/>.</summary>
    public FileStream Stream => _stream;

    /// <summary>
    /// Opens an existing single-link regular file. Reparse points, directories and multiply-linked
    /// files are refused, so nothing behind another name is ever mutated. Requesting the narrowest
    /// access keeps classification independent of a peer that does not share DELETE: only a delete
    /// asks for DELETE.
    /// </summary>
    public static GuardedFile? TryOpenExisting(string path, GuardedAccess access, out string? error)
    {
        error = null;
        var full = FullPath(path);
        var desired = access switch
        {
            GuardedAccess.Read => AccessRead,
            GuardedAccess.ReadWrite => AccessReadWrite,
            GuardedAccess.ReadDelete => AccessReadDelete,
            _ => AccessReadWriteDelete,
        };
        var handle = CreateFileW(full, desired, ShareAll, OpenExisting, FileFlagOpenReparsePoint, out var openError);
        if (handle is null)
        {
            error = openError;
            return null;
        }

        var writable = access is GuardedAccess.ReadWrite or GuardedAccess.ReadWriteDelete;
        return Adopt(full!, handle, writable, out error);
    }

    /// <summary>
    /// Creates one new file and fails instead of overwriting when the name already exists. This is
    /// how a caller takes ownership of a name without ever replacing an unrelated document.
    /// </summary>
    public static GuardedFile? TryCreateNew(string path, out string? error)
    {
        error = null;
        var full = FullPath(path);
        var handle = CreateFileW(full!, AccessReadWriteDelete, ShareAll, CreateNew, FileFlagOpenReparsePoint, out var openError);
        if (handle is null)
        {
            error = openError;
            return null;
        }

        return Adopt(full!, handle, forWrite: true, out error);
    }

    /// <summary>Arms delete-on-close for this file object only; the pathname is never deleted.</summary>
    public bool TryDelete()
    {
        if (_disposed) return false;
        if (!OwnedFile.TrySetDeletePending(_handle)) return false;
        Dispose();
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Dispose(); } catch { /* handle closed by the stream */ }
        try { _handle.Dispose(); } catch { /* already closed */ }
    }

    private static GuardedFile? Adopt(string fullPath, SafeFileHandle handle, bool forWrite, out string? error)
    {
        error = null;
        try
        {
            if (!NativeMethods.GetFileInformationByHandle(handle, out var info))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                handle.Dispose();
                return null;
            }

            var attributes = (FileAttributes)info.FileAttributes;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                error = "The path is a directory.";
                handle.Dispose();
                return null;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "The path is a reparse point; refusing to follow it.";
                handle.Dispose();
                return null;
            }

            if (info.NumberOfLinks != 1)
            {
                error = "The file has multiple hard links; refusing to modify another name's bytes.";
                handle.Dispose();
                return null;
            }

            var stream = new FileStream(handle, forWrite ? FileAccess.ReadWrite : FileAccess.Read, 1 << 12, isAsync: false);
            var identity = new FileIdentity(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
            return new GuardedFile(fullPath, handle, stream, identity);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            handle.Dispose();
            return null;
        }
    }

    private static string? FullPath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static SafeFileHandle? CreateFileW(string? path, uint access, uint share, uint disposition, uint flags, out string? error)
    {
        error = null;
        if (path is null)
        {
            error = "The path is not a valid filesystem path.";
            return null;
        }

        var handle = NativeMethods.CreateFileW(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;

        var code = Marshal.GetLastWin32Error();
        error = code switch
        {
            ErrorFileNotFound or ErrorPathNotFound => "The file does not exist.",
            ErrorFileExists => "The file already exists.",
            ErrorSharingViolation or ErrorLockViolation => "The file is locked by another program.",
            ErrorAccessDenied => "Access was denied.",
            _ => new Win32Exception(code).Message,
        };
        handle.Dispose();
        return null;
    }

    /// <summary>True when the pathname currently resolves to no object at all.</summary>
    public static bool IsMissing(string path)
    {
        try
        {
            return !File.Exists(path) && !Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private const uint AccessRead = 0x80000000;
    private const uint AccessReadWrite = 0x80000000 | 0x40000000;
    private const uint AccessReadDelete = 0x80000000 | 0x00010000;
    private const uint AccessReadWriteDelete = 0x80000000 | 0x40000000 | 0x00010000;
    private const uint ShareAll = 0x00000007;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint OpenExisting = 3;
    private const uint CreateNew = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorFileExists = 80;

    private static partial class NativeMethods
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformationByHandle info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformationByHandle
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
