using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.Recovery;

/// <summary>
/// A verified audio file held with write/delete exclusion and an object-identity binding. The
/// bytes are checked through one handle and deletion is armed on the same file object, so a
/// pathname replacement can never inherit an earlier hash result.
/// </summary>
public sealed class VerifiedAudioFile : IDisposable
{
    public static string? LastAttemptError { get; private set; }
    private readonly FileStream _stream;
    private readonly OwnedFile? _owned;
    private bool _disposed;

    private VerifiedAudioFile(string path, FileStream stream, OwnedFile? owned, FileIdentity? identity)
    {
        Path = path;
        _stream = stream;
        _owned = owned;
        Identity = identity;
    }

    /// <summary>The object identity of the held file; null when it could not be read.</summary>
    public FileIdentity? Identity { get; }

    /// <summary>Outcome of re-checking which object a pathname currently resolves to.</summary>
    public enum PathState
    {
        /// <summary>The pathname still resolves to this exact object.</summary>
        SameObject,

        /// <summary>The pathname was removed or now resolves to a different object.</summary>
        Replaced,

        /// <summary>The pathname could not be opened right now, so nothing can be concluded.</summary>
        Unavailable,
    }

    /// <summary>
    /// Re-checks <paramref name="path"/> against this object's identity. A busy or momentarily
    /// inaccessible path is reported as <see cref="PathState.Unavailable"/>, never as a
    /// replacement: a transient sharing or antivirus denial is not proof that the bytes changed.
    /// </summary>
    public PathState CheckAt(string path)
    {
        if (_disposed || Identity is not { } identity) return PathState.Unavailable;
        using var current = OwnedFile.TryOpen(path, identity);
        if (current is not null) return PathState.SameObject;
        if (!File.Exists(path)) return PathState.Replaced;
        var reason = OwnedFile.LastAttemptError;
        return reason is not null && reason.Contains("changed while it was being opened", StringComparison.Ordinal)
            ? PathState.Replaced
            : PathState.Unavailable;
    }

    public string Path { get; }

    /// <summary>
    /// The read stream of the held file object. Reads here cannot be redirected by a replacement
    /// at the pathname, so content checks stay valid after the object was renamed.
    /// </summary>
    public FileStream Stream
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _stream;
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> under a read guard, optionally verifies its full-file SHA-256,
    /// then reopens the same pathname with DELETE access and refuses unless both handles refer to
    /// the same file object.
    /// </summary>
    public static VerifiedAudioFile? TryOpen(string path, string? expectedSha256, bool verifyContent = true)
    {
        LastAttemptError = null;
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            LastAttemptError = "No expected identity was supplied.";
            return null;
        }

        var stream = AudioIdentity.TryOpenReadGuard(path);
        if (stream is null)
        {
            LastAttemptError = "The read guard could not be opened.";
            return null;
        }

        if (verifyContent)
        {
            var actual = AudioIdentity.Sha256(stream);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                stream.Dispose();
                LastAttemptError = "The content identity did not match: " + actual + " != " + expectedSha256;
                return null;
            }

            stream.Position = 0;
        }

        var identity = OwnedFile.TryGetIdentity(stream.SafeFileHandle);
        if (identity is null)
        {
            stream.Dispose();
            LastAttemptError = "The file object identity could not be read.";
            return null;
        }

        var owned = OwnedFile.TryOpen(path, identity);
        if (owned is null)
        {
            stream.Dispose();
            LastAttemptError = OwnedFile.LastAttemptError ?? "The pathname could not be reopened as the same file object.";
            return null;
        }

        return new VerifiedAudioFile(path, stream, owned, identity);
    }

    /// <summary>Compares the PCM payload of the held file object with a recorded payload hash.</summary>
    public bool MatchesPcm(long dataOffset, long dataBytes, string expectedSha256)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stream.Position = dataOffset;
        return string.Equals(AudioIdentity.PcmSha256(_stream, dataBytes), expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Arms handle-bound deletion. No pathname is deleted: the disposition applies to the same
    /// file object whose bytes were verified, and a replacement at the path survives untouched.
    /// </summary>
    public bool TryDelete()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owned is null) return false;
        var deleted = _owned.TryDelete();
        if (deleted) Dispose();
        return deleted;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
        _owned?.Dispose();
    }
}

/// <summary>Actionable result of a verified, handle-bound audio disposition.</summary>
public enum AudioDisposition
{
    Deleted,
    AlreadyMissing,
    IdentityMismatch,
    Locked,
    MultipleLinks,
    Unsupported,
}

public static class VerifiedAudioDisposition
{
    /// <summary>
    /// Removes an encoder output that failed decoder verification, but only when the bytes at the
    /// path are still exactly the recorded encoded identity. A replacement is preserved.
    /// </summary>
    public static (AudioDisposition Result, string? Error) TryDeleteFailedOutput(
        string path,
        string? expectedSha256)
    {
        if (!File.Exists(path)) return (AudioDisposition.AlreadyMissing, null);
        using var verified = VerifiedAudioFile.TryOpen(path, expectedSha256);
        if (verified is null)
        {
            return (AudioDisposition.IdentityMismatch,
                "The failed output no longer matches its recorded encoded identity; it was preserved. " +
                (VerifiedAudioFile.LastAttemptError ?? string.Empty));
        }

        return verified.TryDelete()
            ? (AudioDisposition.Deleted, null)
            : (AudioDisposition.Locked, "Handle-bound deletion was refused; the failed output was preserved.");
    }
}
