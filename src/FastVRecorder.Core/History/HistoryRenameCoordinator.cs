namespace FastVRecorder.Core.History;

public enum HistoryRenameStatus
{
    /// <summary>The audio moved and the History index durably names the new path.</summary>
    Committed,

    /// <summary>The entry already named the requested path; nothing was changed.</summary>
    AlreadyNamed,

    /// <summary>The portable folder is read-only; neither the file nor the index was changed.</summary>
    RefusedReadOnly,

    /// <summary>An earlier rename intent exists and could not be safely reconciled.</summary>
    RefusedUnresolvedIntent,

    /// <summary>The destination already holds a file or directory.</summary>
    RefusedDestinationExists,

    /// <summary>One of the paths could not be inspected or the source could not be read.</summary>
    RefusedPathUnavailable,

    /// <summary>The recording identity could not be established before moving.</summary>
    RefusedIdentityUnavailable,

    /// <summary>The durable intent could not be created exclusively.</summary>
    RefusedIntentNotDurable,

    /// <summary>The destination no longer proves it is the recording that was moved.</summary>
    RefusedDestinationIdentity,

    /// <summary>The audio moved but the History index did not reach the disk; the intent stays.</summary>
    RefusedIndexWrite,

    /// <summary>The filesystem move failed; the recording and the History entry are unchanged.</summary>
    FailedMove,
}

public sealed record HistoryRenameOutcome(HistoryRenameStatus Status, string? Message = null)
{
    public bool Succeeded => Status is HistoryRenameStatus.Committed or HistoryRenameStatus.AlreadyNamed;
}

/// <summary>
/// The application's rename transaction, kept narrow and testable:
///
/// 1. A pending intent is reconciled first; a new operation never replaces an unresolved one.
/// 2. The recording's content identity is captured before the intent is created.
/// 3. The intent is created exclusively and flushed to disk. When that fails the file is never
///    moved: there would be no durable record to repair the index after a crash.
/// 4. The destination must still hold the recorded bytes before the History index is rewritten.
/// 5. The intent is retired only through its own handle and only after the index reached disk.
///
/// A failure before the move leaves either nothing or a retired intent; the recording and every
/// History field stay untouched. A failure after the move keeps the intent for the next start.
/// </summary>
public static class HistoryRenameCoordinator
{
    /// <summary>Test seam invoked after the durable intent exists and before File.Move.</summary>
    [ThreadStatic]
    internal static Action<string, string>? BeforeMoveHook;

    /// <summary>Test seam invoked after the index write and before the intent is retired.</summary>
    [ThreadStatic]
    internal static Action<string>? BeforeCompleteHook;

    public static HistoryRenameOutcome Commit(
        HistoryStore history,
        string journalPath,
        string oldPath,
        string newPath)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (string.IsNullOrWhiteSpace(journalPath) || string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedPathUnavailable, "A rename path was missing.");
        }

        if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.AlreadyNamed);
        }

        if (history.IsReadOnly)
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedReadOnly,
                "The portable folder is read-only; the recording and its History entry were not changed.");
        }

        // Reconcile an earlier intent instead of overwriting it.
        if (!HistoryRenameJournal.TryRead(journalPath, out var pendingIntent, out var pendingError))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedUnresolvedIntent,
                (pendingError ?? "A pending rename record is unresolved.") +
                " Resolve it (or restart FastVRecorder) before renaming again.");
        }

        if (pendingIntent is not null)
        {
            var note = HistoryRenameJournal.Recover(journalPath, history);
            if (!HistoryRenameJournal.TryRead(journalPath, out var stillPending, out var stillError))
            {
                return new HistoryRenameOutcome(HistoryRenameStatus.RefusedUnresolvedIntent,
                    (note ?? stillError ?? "A pending rename record is still unresolved.") +
                    " Resolve it (or restart FastVRecorder) before renaming again.");
            }

            if (stillPending is not null)
            {
                return new HistoryRenameOutcome(HistoryRenameStatus.RefusedUnresolvedIntent,
                    (note ?? "A pending rename record is still unresolved.") +
                    " Resolve it (or restart FastVRecorder) before renaming again.");
            }
        }

        var destination = HistoryRenameJournal.Stat(newPath);
        if (destination == HistoryRenameJournal.PathState.Exists)
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedDestinationExists,
                "The file name already exists.");
        }

        if (destination == HistoryRenameJournal.PathState.Unavailable)
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedPathUnavailable,
                "The destination could not be inspected.");
        }

        var source = HistoryRenameJournal.Stat(oldPath);
        if (source != HistoryRenameJournal.PathState.Exists)
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedPathUnavailable,
                source == HistoryRenameJournal.PathState.Missing
                    ? "The recording no longer exists."
                    : "The recording exists but cannot be read right now.");
        }

        var identity = HistoryRenameJournal.FileIdentityEvidence.TryCapture(oldPath);
        if (identity is null)
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedIdentityUnavailable,
                "The recording's content identity could not be established; it was not renamed.");
        }

        var intent = new HistoryRenameJournal.Intent(
            oldPath,
            newPath,
            DateTime.UtcNow,
            Guid.NewGuid().ToString("N"),
            identity.Value.Sha256,
            identity.Value.Length,
            identity.Value.LastWriteUtc);

        if (!HistoryRenameJournal.TryCreate(journalPath, intent, out var createError))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedIntentNotDurable,
                "The rename record could not be created durably (" + createError +
                "); the recording was not renamed.");
        }

        BeforeMoveHook?.Invoke(oldPath, newPath);

        try
        {
            File.Move(oldPath, newPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The move never happened. Retire exactly this transaction's intent; the recording
            // and the History entry are unchanged.
            HistoryRenameJournal.TryDelete(journalPath, intent, out _);
            return new HistoryRenameOutcome(HistoryRenameStatus.FailedMove,
                "The recording could not be renamed: " + ex.Message);
        }

        // The destination must still carry the bytes this transaction moved; otherwise the index
        // is never pointed at a replacement.
        if (!identity.Value.MatchesAt(newPath))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedDestinationIdentity,
                "The renamed file no longer matches the recording that was moved; the History entry was left unchanged.");
        }

        if (!history.TryRename(oldPath, newPath))
        {
            return new HistoryRenameOutcome(HistoryRenameStatus.RefusedIndexWrite,
                "The file was renamed but the History index could not be saved (" +
                (history.LastSaveError ?? "unknown persistence failure") +
                "); it will be repaired on the next start.");
        }

        BeforeCompleteHook?.Invoke(journalPath);
        var retired = HistoryRenameJournal.TryDelete(journalPath, intent, out var retireError);
        return new HistoryRenameOutcome(
            HistoryRenameStatus.Committed,
            retired ? null : "The rename completed, but its record could not be removed; the next start finishes the repair. " + retireError);
    }
}
