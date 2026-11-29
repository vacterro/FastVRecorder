using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.Recovery;

namespace FastVRecorder.Core.History;

/// <summary>
/// Durable record of an in-flight History rename. The intent is created exclusively and holds the
/// transaction id plus the content identity of the recording; it is retired only through the
/// handle whose bytes were classified. A new rename refuses to replace an unresolved or malformed
/// record, and recovery never attaches metadata to a destination it cannot prove is the original.
/// </summary>
public static class HistoryRenameJournal
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// One rename transaction. <see cref="TransactionId"/> and the identity fields are absent on
    /// intents written by older versions; such a record is preserved with a diagnostic because its
    /// destination cannot be proven, and needs <see cref="TryRecoverLegacyUnverified"/> or
    /// <see cref="TryAbandon"/> as an explicit decision.
    /// </summary>
    public sealed record Intent(
        string OldPath,
        string NewPath,
        DateTime RequestedAtUtc,
        string? TransactionId = null,
        string? SourceSha256 = null,
        long? SourceLength = null,
        DateTime? SourceLastWriteUtc = null);

    /// <summary>Mechanical state of one pathname: missing is not the same as inaccessible.</summary>
    internal enum PathState
    {
        Missing,
        Exists,
        Unavailable,
    }

    internal static PathState Stat(string path)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            return PathState.Exists;
        }
        catch (FileNotFoundException)
        {
            return PathState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return PathState.Missing;
        }
        catch (UnauthorizedAccessException)
        {
            return PathState.Unavailable;
        }
        catch (IOException ex)
        {
            // A directory, a lock held by a peer without sharing, or a genuine I/O error: none of
            // these prove the object is gone, and no path may be retired on that basis.
            return ex is DirectoryNotFoundException or FileNotFoundException ? PathState.Missing : PathState.Unavailable;
        }
        catch (ArgumentException)
        {
            return PathState.Unavailable;
        }
        catch (NotSupportedException)
        {
            return PathState.Unavailable;
        }
    }

    /// <summary>
    /// Content identity of the recording being renamed. Recorded before the intent is written and
    /// rechecked on the destination, so metadata is never attached to a same-name replacement.
    /// <see cref="ObjectIdentity"/> is the live filesystem object behind the captured bytes; it is
    /// used by the coordinator to move exactly that object, never a pathname successor.
    /// </summary>
    internal readonly record struct FileIdentityEvidence(
        long Length,
        string Sha256,
        DateTime LastWriteUtc,
        FileIdentity ObjectIdentity)
    {
        public static FileIdentityEvidence? TryCapture(string path)
        {
            // The guarded open refuses a reparse point, a directory and a multiply-linked file, so
            // the identity belongs to one plain object rather than to whatever a name resolves to.
            using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.Read, out _);
            if (file is null) return null;
            try
            {
                var length = file.Stream.Length;
                var sha = AudioIdentity.Sha256(file.Stream);
                return new FileIdentityEvidence(length, sha, File.GetLastWriteTimeUtc(path), file.Identity);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        public bool MatchesAt(string path)
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                return stream.Length == Length &&
                       string.Equals(AudioIdentity.Sha256(stream), Sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Creates the intent exclusively. The name is never reused while a record exists, so a
    /// previous unresolved or malformed record cannot be replaced by a new operation.
    /// </summary>
    internal static bool TryCreate(string journalPath, Intent intent, out string? error)
    {
        error = null;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(intent, Json));
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(journalPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }

        using var file = GuardedFile.TryCreateNew(journalPath, out error);
        if (file is null) return false;
        try
        {
            var stream = file.Stream;
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            // Only the record this call created is removed; the handle binds the object.
            file.TryDelete();
            return false;
        }
    }

    /// <summary>Reads the pending intent. A missing record is a successful read with null intent.</summary>
    internal static bool TryRead(string journalPath, out Intent? intent, out string? error)
    {
        intent = null;
        error = null;
        try
        {
            var state = Stat(journalPath);
            if (state == PathState.Missing) return true;
            if (state == PathState.Unavailable)
            {
                error = "The pending History rename record exists but cannot be read right now.";
                return false;
            }

            var text = File.ReadAllText(journalPath);
            intent = JsonSerializer.Deserialize<Intent>(text, Json);
            if (intent is null || string.IsNullOrWhiteSpace(intent.OldPath) || string.IsNullOrWhiteSpace(intent.NewPath))
            {
                error = "The pending History rename record is incomplete.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            error = "The pending History rename record could not be read: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Retires exactly the intent this transaction created: the record is re-read through the
    /// same handle that is used for deletion, so a replacement at the pathname survives.
    /// </summary>
    internal static bool TryDelete(string journalPath, Intent expected, out string? error)
    {
        error = null;
        using var file = GuardedFile.TryOpenExisting(journalPath, GuardedAccess.ReadDelete, out error);
        if (file is null)
        {
            return GuardedFile.IsMissing(journalPath);
        }

        string? text;
        try
        {
            var stream = file.Stream;
            if (stream.Length > 1 << 20)
            {
                error = "The pending History rename record is oversized; it was preserved.";
                return false;
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1024, leaveOpen: true);
            text = reader.ReadToEnd();
            stream.Position = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }

        Intent? current;
        try
        {
            current = JsonSerializer.Deserialize<Intent>(text, Json);
        }
        catch (JsonException)
        {
            error = "The pending History rename record is malformed; it was preserved.";
            return false;
        }

        if (current is null || !IsSameRecord(current, expected))
        {
            error = "The pending History rename record does not belong to this transaction; it was preserved.";
            return false;
        }

        if (!file.TryDelete())
        {
            error = "The pending History rename record could not be removed; it was preserved for the next start.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Rolls a surviving intent forward. Identity is proven from the recorded content hash before
    /// the index is touched. A legacy intent without one is kept untouched: timestamps do not
    /// prove that a destination is the original recording, so the caller must choose between
    /// <see cref="TryRecoverLegacyUnverified"/> and <see cref="TryAbandon"/>.
    /// Returns a human-readable note when something was repaired or needs attention.
    /// </summary>
    public static string? Recover(string journalPath, HistoryStore history)
    {
        if (!TryRead(journalPath, out var intent, out var readError))
        {
            return (readError ?? "A pending History rename record could not be read; it was kept.") +
                   " Kept: " + journalPath;
        }

        if (intent is null) return null;

        var oldState = Stat(intent.OldPath);
        var newState = Stat(intent.NewPath);

        if (oldState == PathState.Unavailable || newState == PathState.Unavailable)
        {
            return "A pending History rename could not be resolved because one of its paths is inaccessible; it was kept: " +
                   intent.OldPath + " -> " + intent.NewPath;
        }

        if (oldState == PathState.Exists && newState == PathState.Exists)
        {
            // The rename used overwrite:false, so this was not produced by it. Change nothing.
            return "A pending History rename names two existing files; it was kept: " +
                   intent.OldPath + " -> " + intent.NewPath;
        }

        if (oldState == PathState.Missing && newState == PathState.Exists)
        {
            if (!DestinationIsProvablyTheOriginal(intent, out var proofError))
            {
                var explicitRoute = string.IsNullOrWhiteSpace(intent.SourceSha256)
                    ? " An operator can explicitly accept the legacy destination or abandon the record."
                    : string.Empty;
                return "A recording was renamed on disk but its destination does not prove it is the original; " +
                       "the History entry was left unchanged and the record kept. " + proofError + explicitRoute;
            }

            if (!history.TryRename(intent.OldPath, intent.NewPath))
            {
                return "A recording was renamed on disk but the History index could not be updated; the record was kept for the next start.";
            }

            Retire(journalPath, intent);
            return "Finished an interrupted History rename: " + intent.NewPath;
        }

        if (oldState == PathState.Exists && newState == PathState.Missing)
        {
            // The file was never renamed; the entry still points at the real file.
            Retire(journalPath, intent);
            return null;
        }

        // Both names are really gone: the recording was moved or deleted outside the app. The
        // index keeps its entry, which is shown as missing, so nothing is silently dropped.
        Retire(journalPath, intent);
        return null;
    }

    private static void Retire(string journalPath, Intent intent)
    {
        // A stale record whose move and index already agree is advisory only: a failed retirement
        // is retried on the next start and never blocks anything.
        TryDelete(journalPath, intent, out _);
    }

    /// <summary>
    /// Explicit operator decision for a legacy intent that carries no content identity: the
    /// destination is accepted as the moved recording even though only the record ties them
    /// together. Nothing is written unless the source is gone, the destination exists and the
    /// index accepts the rename; the audio itself is never touched.
    /// </summary>
    public static bool TryRecoverLegacyUnverified(string journalPath, HistoryStore history, out string? note)
    {
        note = null;
        if (!TryRead(journalPath, out var intent, out var readError))
        {
            note = readError ?? "The pending History rename record could not be read; it was kept.";
            return false;
        }

        if (intent is null)
        {
            note = "No pending History rename record exists.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(intent.SourceSha256))
        {
            note = "The pending rename record carries content identity; use the verified recovery path instead.";
            return false;
        }

        var oldState = Stat(intent.OldPath);
        var newState = Stat(intent.NewPath);
        if (oldState != PathState.Missing || newState != PathState.Exists)
        {
            note = "The explicit legacy recovery needs a missing source and an existing destination; " +
                   "the record was kept: " + intent.OldPath + " -> " + intent.NewPath;
            return false;
        }

        if (!history.TryRename(intent.OldPath, intent.NewPath))
        {
            note = "The History index could not be updated; the record was kept for the next start.";
            return false;
        }

        if (!TryDelete(journalPath, intent, out var deleteError))
        {
            // The index moved but the record survived: without the record the move is complete, and
            // with it every later rename stays blocked. Report the partial outcome honestly.
            note = "The History entry was updated to the destination, but the pending record could not be " +
                   "removed (" + (deleteError ?? "unknown reason") + "); later renames stay blocked until it is retired.";
            return false;
        }

        note = "Attached the pending rename to its destination without content proof (explicit legacy decision): " +
               intent.NewPath;
        return true;
    }

    /// <summary>
    /// Explicit operator decision to drop a pending intent without touching any recording and
    /// without rewriting the History index. The entry keeps every field and still names its own
    /// path, so the metadata is preserved; only the blocked rename record is retired.
    /// </summary>
    public static bool TryAbandon(string journalPath, out string? note)
    {
        note = null;
        if (!TryRead(journalPath, out var intent, out var readError))
        {
            note = readError ?? "The pending History rename record could not be read; it was kept.";
            return false;
        }

        if (intent is null)
        {
            note = "No pending History rename record exists.";
            return false;
        }

        if (!TryDelete(journalPath, intent, out var deleteError))
        {
            note = deleteError ?? "The pending History rename record could not be removed; it was kept.";
            return false;
        }

        note = "Dropped the pending rename record without moving or deleting audio; the History entry was left unchanged: " +
               intent.OldPath + " -> " + intent.NewPath;
        return true;
    }

    /// <summary>
    /// A record is the one this call created when its transaction id matches, or - for legacy
    /// intents written without one - when every identifying field still matches exactly.
    /// </summary>
    private static bool IsSameRecord(Intent current, Intent expected)
    {
        if (!string.IsNullOrWhiteSpace(expected.TransactionId))
        {
            return string.Equals(current.TransactionId, expected.TransactionId, StringComparison.Ordinal);
        }

        return string.IsNullOrWhiteSpace(current.TransactionId) &&
               string.Equals(current.OldPath, expected.OldPath, StringComparison.Ordinal) &&
               string.Equals(current.NewPath, expected.NewPath, StringComparison.Ordinal) &&
               current.RequestedAtUtc == expected.RequestedAtUtc;
    }

    private static bool DestinationIsProvablyTheOriginal(Intent intent, out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(intent.SourceSha256))
        {
            var evidence = new FileIdentityEvidence(
                intent.SourceLength ?? -1,
                intent.SourceSha256,
                intent.SourceLastWriteUtc ?? DateTime.MinValue,
                default);
            if (!evidence.MatchesAt(intent.NewPath))
            {
                error = "The destination bytes differ from the recording that was being renamed.";
                return false;
            }

            return true;
        }

        // Legacy intent written before content identity existed. Creation and write times are not
        // identity: an unrelated file can predate the request and a copy can inherit those times.
        // Conservative legacy compatibility is therefore "keep the record and change nothing";
        // an operator can choose the explicit unverified route or abandon the record instead.
        error = "The pending rename record was written by an older version and carries no content identity, " +
                "so the destination cannot be proven to be the original recording.";
        return false;
    }
}
