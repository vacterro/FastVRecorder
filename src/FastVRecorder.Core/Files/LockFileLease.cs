namespace FastVRecorder.Core.Files;

public enum LockFileLeaseState
{
    /// <summary>This call holds the exclusive OS lease.</summary>
    Acquired,

    /// <summary>Another live handle already owns the lock file.</summary>
    Held,

    /// <summary>Exclusion could not be established (access denied, reparse point, unsupported storage).</summary>
    Unavailable,
}

/// <summary>
/// OS-enforced exclusive lease on a stable lock file that is never deleted during ordinary
/// release. Ownership is never inferred from <see cref="File.Exists"/>: a lease is either a file
/// created atomically by this call (FileMode.CreateNew) or a pre-existing file opened with
/// FileShare.None. Bytes and attributes of a pre-existing file are never modified, and a stale
/// file left by a crashed owner is simply reused by the next process.
/// </summary>
public sealed class LockFileLease : IDisposable
{
    private FileStream? _stream;
    private int _disposed;
    private readonly string _path;

    private LockFileLease(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public string Path => _path;

    public static LockFileLease? TryAcquire(string path, out LockFileLeaseState state, out string? error)
    {
        error = null;
        state = LockFileLeaseState.Unavailable;
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            var directory = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // A link at the lock path would redirect the lease to an unrelated target (and could
            // be used to make two installs appear to share or not share an owner).
            if (IsReparsePoint(full))
            {
                error = "The lock file is a reparse point; refusing to use it: " + full;
                return null;
            }

            FileStream stream;
            var created = false;
            try
            {
                stream = new FileStream(full, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                created = true;
            }
            catch (IOException)
            {
                // The name already exists (or appeared concurrently). Open it without truncating
                // or creating; the sharing mode decides whether another owner is live.
                stream = OpenExisting(full);
            }

            if (IsReparsePoint(full))
            {
                stream.Dispose();
                error = "The lock file became a reparse point while it was being acquired: " + full;
                return null;
            }

            if (created)
            {
                // Only a file this call created may have its attributes adjusted; a user file
                // that happens to carry the lock name keeps its bytes and attributes.
                try { File.SetAttributes(full, File.GetAttributes(full) | FileAttributes.Hidden); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            state = LockFileLeaseState.Acquired;
            return new LockFileLease(stream, full);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            state = LockFileLeaseState.Held;
            error = ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            state = LockFileLeaseState.Unavailable;
            error = ex.Message;
            return null;
        }
    }

    private static FileStream OpenExisting(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (UnauthorizedAccessException)
        {
            // A read-only lock file can still carry an exclusive read lease.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.None);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
        // The lock file is stable and reusable: deleting it would create the
        // existence-check/replace race this class exists to avoid.
    }
}
