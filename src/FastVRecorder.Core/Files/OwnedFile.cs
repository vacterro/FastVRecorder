using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastVRecorder.Core.Files;

/// <summary>
/// Identifies one filesystem object independently of its pathname. Two handles with the same
/// identity refer to the same file object even if one of the names was replaced meanwhile.
/// </summary>
public readonly record struct FileIdentity(uint VolumeSerialNumber, uint FileIndexHigh, uint FileIndexLow)

{
    public bool IsSameObject(in FileIdentity other) =>
        VolumeSerialNumber == other.VolumeSerialNumber &&
        FileIndexHigh == other.FileIndexHigh &&
        FileIndexLow == other.FileIndexLow;
}

/// <summary>
/// A filesystem object held with DELETE access for the lifetime of the instance. Deletion is
/// armed on this handle only when <see cref="TryDelete"/> is called, so an abandoned instance can
/// never delete the pathname: the disposition is bound to the file object, never to a path.
/// </summary>
public sealed class OwnedFile : IDisposable
{
    private static string? _lastAttemptError;
    private readonly SafeFileHandle _handle;
    private bool _disposed;

    private OwnedFile(string path, SafeFileHandle handle)
    {
        Path = path;
        _handle = handle;
    }

    public string Path { get; }

    internal static string? LastAttemptError => _lastAttemptError;

    /// <summary>
    /// Opens the pathname with DELETE access, refuses directories, reparse points and (unless
    /// allowed) multiply-linked files, and verifies against <paramref name="expected"/> when one is
    /// supplied so a pathname replacement cannot inherit an earlier content check.
    /// </summary>
    public static OwnedFile? TryOpen(string path, FileIdentity? expected = null, bool allowHardLink = false)
    {
        _lastAttemptError = null;
        try
        {
            var fullPath = System.IO.Path.GetFullPath(path);
            var handle = OpenGuarded(fullPath);
            try
            {
                var info = GetFileInformationByHandle(handle);
                var attributes = (FileAttributes)info.FileAttributes;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    _lastAttemptError = "The path is a directory.";
                    handle.Dispose();
                    return null;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _lastAttemptError = "The file is a reparse point.";
                    handle.Dispose();
                    return null;
                }

                if (info.NumberOfLinks != 1 && !allowHardLink)
                {
                    _lastAttemptError = "The file has multiple hard links.";
                    handle.Dispose();
                    return null;
                }

                var identity = IdentityOf(info);
                if (expected is { } expectedIdentity && !identity.IsSameObject(expectedIdentity))
                {
                    _lastAttemptError = "The pathname changed while it was being opened.";
                    handle.Dispose();
                    return null;
                }

                return new OwnedFile(fullPath, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or Win32Exception)
        {
            _lastAttemptError = ex.Message;
            return null;
        }
    }

    /// <summary>Reads the object identity behind an already open handle.</summary>
    public static FileIdentity? TryGetIdentity(SafeFileHandle handle)
    {
        if (!NativeMethods.GetFileInformationByHandle(handle, out var info)) return null;
        return IdentityOf(info);
    }

    /// <summary>
    /// Arms delete-on-close on the held file object and closes the handle. Returns false when the
    /// working filesystem refuses the disposition, leaving the file in place.
    /// </summary>
    public bool TryDelete()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TrySetDeletePending(_handle))
        {
            _lastAttemptError = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        Dispose();
        return true;
    }

    /// <summary>Arms delete-on-close on a handle this process owns. Shared with <see cref="GuardedFile"/>.</summary>
    internal static bool TrySetDeletePending(SafeFileHandle handle) =>
        FileDispositionInfoEx.TrySet(handle, deletePending: true);

    /// <summary>Closes the handle without arming any disposition, so the file stays in place.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }

    private static SafeFileHandle OpenGuarded(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            var handle = NativeMethods.CreateFileW(
                path,
                DeleteAccess,
                ShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (!handle.IsInvalid) return handle;

            var error = Marshal.GetLastWin32Error();
            if (error != ErrorSharingViolation && error != ErrorLockViolation) throw new Win32Exception(error);
            if (attempt >= 2) throw new Win32Exception(error);
            Thread.Sleep(10);
        }
    }

    private static FileInformationByHandle GetFileInformationByHandle(SafeFileHandle handle)
    {
        if (!NativeMethods.GetFileInformationByHandle(handle, out var identity))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return identity;
    }

    private static FileIdentity IdentityOf(in FileInformationByHandle info) =>
        new(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);

    private const uint DeleteAccess = 0x00010000;
    private const uint ShareAll = 0x00000007;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint OpenExisting = 3;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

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

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFileInformationByHandle(
            SafeFileHandle handle,
            int informationClass,
            IntPtr information,
            uint bufferSize);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInformationEx
    {
        public uint Flags;
    }

    private static class FileDispositionInfoEx
    {
        private const int FileDispositionInfoExClass = 21;
        private const int FileDispositionInfoClass = 13;

        public static bool TrySet(SafeFileHandle handle, bool deletePending)
        {
            var disposition = new FileDispositionInformationEx { Flags = deletePending ? 1u : 0u };
            var size = Marshal.SizeOf<FileDispositionInformationEx>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(disposition, pointer, false);
                if (NativeMethods.SetFileInformationByHandle(handle, FileDispositionInfoExClass, pointer, (uint)size))
                {
                    return true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }

            // Windows versions without FILE_DISPOSITION_INFO_EX still accept the classic
            // FILE_DISPOSITION_INFO with a single BOOLEAN flag.
            var legacy = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(legacy, deletePending ? 1 : 0);
                return NativeMethods.SetFileInformationByHandle(handle, FileDispositionInfoClass, legacy, sizeof(int));
            }
            finally
            {
                Marshal.FreeHGlobal(legacy);
            }
        }
    }
}
