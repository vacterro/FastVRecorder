using System.Text.Json;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.History;

/// <summary>
/// Records an in-flight History rename so a crash between the filesystem rename and the index
/// write is recoverable instead of silently losing the entry's metadata.
///
/// The intent is written before the file is moved and removed only after the index reached the
/// disk. On the next start a surviving intent rolls the index forward when the file really moved
/// and is discarded when it did not. It never moves, renames or deletes a recording itself.
/// </summary>
public static class HistoryRenameJournal
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public sealed record Intent(string OldPath, string NewPath, DateTime RequestedAtUtc);

    /// <summary>Writes the intent before the file rename. Returns false when it cannot be recorded.</summary>
    public static bool Begin(string journalPath, string oldPath, string newPath, out string? error)
    {
        error = null;
        try
        {
            var intent = new Intent(oldPath, newPath, DateTime.UtcNow);
            AtomicFile.WriteAllText(journalPath, JsonSerializer.Serialize(intent, Json));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Removes the intent after the index reached the disk.</summary>
    public static void Complete(string journalPath)
    {
        try
        {
            if (File.Exists(journalPath)) File.Delete(journalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start sees a stale intent whose move and index entry already agree, and
            // discards it without touching anything.
        }
    }

    /// <summary>
    /// Rolls a surviving intent forward. Returns a human-readable note when something was repaired
    /// or needs attention; null when there was nothing to do.
    /// </summary>
    public static string? Recover(string journalPath, HistoryStore history)
    {
        if (!File.Exists(journalPath)) return null;

        Intent? intent;
        try
        {
            var text = File.ReadAllText(journalPath);
            intent = JsonSerializer.Deserialize<Intent>(text, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return "A pending History rename record could not be read; it was kept: " + journalPath;
        }

        if (intent is null || string.IsNullOrWhiteSpace(intent.OldPath) || string.IsNullOrWhiteSpace(intent.NewPath))
        {
            return "A pending History rename record is incomplete; it was kept: " + journalPath;
        }

        var oldExists = File.Exists(intent.OldPath);
        var newExists = File.Exists(intent.NewPath);

        if (oldExists && newExists)
        {
            // Both names carry a file. The rename used overwrite:false, so this was not produced by
            // it; the entry still names oldPath. Keep the intent for inspection and change nothing.
            return "A pending History rename names two existing files; it was kept: " +
                   intent.OldPath + " -> " + intent.NewPath;
        }

        if (!oldExists && newExists)
        {
            var applied = history.TryRename(intent.OldPath, intent.NewPath);
            if (!applied)
            {
                return "A recording was renamed on disk but the History index could not be updated; the record was kept for the next start.";
            }

            Complete(journalPath);
            return "Finished an interrupted History rename: " + intent.NewPath;
        }

        if (oldExists && !newExists)
        {
            // The file was never renamed; the entry still points at the real file.
            Complete(journalPath);
            return null;
        }

        // Neither name exists: the recording is gone (moved or deleted outside the app). The index
        // keeps its entry, which is shown as missing, so nothing is silently dropped.
        Complete(journalPath);
        return null;
    }
}
