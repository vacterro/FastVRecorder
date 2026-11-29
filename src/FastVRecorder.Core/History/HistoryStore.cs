using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.History;

public sealed class HistoryEntry
{
    // Not `required`: a syntactically valid array may hold one damaged object, and that object
    // must be dropped without discarding the rest of the user's history document.
    public string Path { get; set; } = "";
    public DateTime CreatedLocal { get; set; }
    public double DurationSeconds { get; set; }
    public long SizeBytes { get; set; }
    public string Format { get; set; } = "WAV";
    public bool Recovered { get; set; }
    public bool Pinned { get; set; }
    public string? Note { get; set; }

    [JsonIgnore] public bool Missing { get; set; }
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);

    public HistoryEntry Clone() => new()
    {
        Path = Path,
        CreatedLocal = CreatedLocal,
        DurationSeconds = DurationSeconds,
        SizeBytes = SizeBytes,
        Format = Format,
        Recovered = Recovered,
        Pinned = Pinned,
        Note = Note,
        Missing = Missing,
    };
}

/// <summary>Mechanical read state of one history document.</summary>
public enum HistoryFileState
{
    Missing,
    Readable,
    AccessDenied,
    SharingViolation,
    IoError,
}

public enum HistoryLoadState
{
    /// <summary>No primary and no backup existed; the index starts empty and may be created.</summary>
    Missing,

    /// <summary>The primary document was read and parsed.</summary>
    Readable,

    /// <summary>The primary was missing/damaged and a valid backup supplied the entries.</summary>
    RecoveredFromBackup,

    /// <summary>The primary exists but could not be read; the in-memory list may come from the backup.</summary>
    UnreadablePrimary,

    /// <summary>The primary is readable but malformed; it was preserved and no backup was rotated over.</summary>
    DamagedPrimary,

    /// <summary>The primary is damaged and the backup cannot be read either; nothing may be written.</summary>
    DamagedPrimaryBackupUnreadable,

    /// <summary>A backup exists but is itself malformed; the index starts empty.</summary>
    DamagedBackup,
}

public enum HistorySaveState
{
    Clean,
    MergedExternalChanges,
    RefusedUnreadable,
    RefusedMalformed,
    RefusedReadOnly,
    IoError,
}

/// <summary>
/// Persistent, small JSON history index (config/history.json). Thread-safe.
///
/// A load never collapses an unreadable primary into "no entries": the mechanical state is kept,
/// writes are refused until access is restored, and a valid backup is never rotated behind a
/// malformed primary. Every write re-reads the document and compares its SHA-256 with the bytes
/// this store last read or wrote; a newer valid document is merged path-by-path (disk wins for
/// untouched entries), and an unreadable or malformed newer document refuses the stale write.
/// </summary>
public sealed class HistoryStore
{
    public const int MaxEntries = 5000;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly bool _readOnly;
    private readonly object _lock = new();
    private List<HistoryEntry> _entries = new();
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastDiskTextHash;
    private bool _primaryWasMissingAtLoad;
    private bool _suppressBackupOnce;

    public HistoryStore(string path) : this(path, readOnly: false) { }

    public HistoryStore(string path, bool readOnly)
    {
        _path = path;
        _readOnly = readOnly;
    }

    public string FilePath => _path;

    /// <summary>True when the portable folder cannot be written; every save is refused.</summary>
    public bool IsReadOnly => _readOnly;

    public string? LastSaveError { get; private set; }

    public HistoryLoadState LoadState { get; private set; } = HistoryLoadState.Missing;

    public HistoryFileState PrimaryState { get; private set; } = HistoryFileState.Missing;

    public HistoryFileState BackupState { get; private set; } = HistoryFileState.Missing;

    public string? LoadDetail { get; private set; }

    /// <summary>False when the primary exists but could not be read/damaged beyond safe replacement.</summary>
    public bool CanSave { get; private set; } = true;

    public HistorySaveState LastSaveState { get; private set; } = HistorySaveState.Clean;

    /// <summary>True when the last save merged entries written by another process instead of overwriting them.</summary>
    public bool LastSaveMergedExternalChanges { get; private set; }

    /// <summary>Test seam: exercise the retention path without writing thousands of entries.</summary>
    internal int MaxEntriesLimit { get; set; } = MaxEntries;

    public event EventHandler? Changed;

    public void Load()
    {
        lock (_lock)
        {
            var backupPath = _path + ".bak";
            var primary = TryReadState(_path);
            var backup = TryReadState(backupPath);
            PrimaryState = primary.State;
            BackupState = backup.State;
            _primaryWasMissingAtLoad = primary.State == HistoryFileState.Missing;
            _suppressBackupOnce = false;
            _lastDiskTextHash = null;
            _dirty.Clear();
            _removed.Clear();
            LastSaveMergedExternalChanges = false;
            LastSaveState = HistorySaveState.Clean;
            LastSaveError = null;
            LoadDetail = null;
            CanSave = true;

            if (primary.State == HistoryFileState.Readable && primary.Text is not null)
            {
                _lastDiskTextHash = HashText(primary.Text);
                if (TryParse(primary.Text) is { } parsed)
                {
                    _entries = parsed;
                    LoadState = HistoryLoadState.Readable;
                    return;
                }

                // Readable but malformed. Preserve the bytes before any later write may replace
                // them, and never rotate this document into the valid-backup slot. If the bytes
                // cannot be copied aside, no write is allowed to destroy the only evidence.
                var preserved = PreserveCorrupt();
                _suppressBackupOnce = true;
                if (preserved is null)
                {
                    CanSave = false;
                }

                if (backup.State == HistoryFileState.Readable && backup.Text is not null &&
                    TryParse(backup.Text) is { } fromBackup)
                {
                    _entries = fromBackup;
                    LoadState = HistoryLoadState.RecoveredFromBackup;
                    LoadDetail = "history.json is damaged; the previous valid index was restored from history.json.bak." +
                                 (preserved is null
                                     ? " The damaged file could not be copied aside; nothing will be overwritten until it is resolved."
                                     : string.Empty);
                    return;
                }

                if (backup.State is HistoryFileState.AccessDenied or HistoryFileState.SharingViolation or HistoryFileState.IoError)
                {
                    _entries = new List<HistoryEntry>();
                    LoadState = HistoryLoadState.DamagedPrimaryBackupUnreadable;
                    CanSave = false;
                    LoadDetail = "history.json is damaged AND its backup cannot be read; nothing will be overwritten until the backup is accessible.";
                    return;
                }

                _entries = new List<HistoryEntry>();
                LoadState = HistoryLoadState.DamagedPrimary;
                LoadDetail = preserved is not null
                    ? "history.json is damaged; the damaged file was kept as " + System.IO.Path.GetFileName(preserved) +
                      " and the index starts empty."
                    : "history.json is damaged and its bytes could not be copied aside; nothing will be overwritten until the file is resolved.";
                return;
            }

            if (primary.State == HistoryFileState.Missing)
            {
                if (backup.State == HistoryFileState.Readable && backup.Text is not null)
                {
                    if (TryParse(backup.Text) is { } fromBackup)
                    {
                        _entries = fromBackup;
                        LoadState = HistoryLoadState.RecoveredFromBackup;
                        LoadDetail = "history.json was missing; the previous valid index was restored from history.json.bak.";
                        return;
                    }

                    _entries = new List<HistoryEntry>();
                    LoadState = HistoryLoadState.DamagedBackup;
                    LoadDetail = "history.json is missing and its backup is damaged; the index starts empty.";
                    return;
                }

                _entries = new List<HistoryEntry>();
                LoadState = HistoryLoadState.Missing;
                return;
            }

            // The primary exists but was not read (locked, denied, I/O error). This is never
            // corruption: use a readable backup in memory but refuse every write until access is
            // restored so the newer primary can be adopted instead of overwritten.
            CanSave = false;
            LoadState = HistoryLoadState.UnreadablePrimary;
            LoadDetail = DescribeUnreadablePrimary(primary.State);
            _entries = backup.State == HistoryFileState.Readable && backup.Text is not null &&
                       TryParse(backup.Text) is { } backupEntries
                ? backupEntries
                : new List<HistoryEntry>();
        }
    }

    /// <summary>
    /// Retries a load that failed only because the primary could not be read. Returns true when a
    /// writable document is now loaded.
    /// </summary>
    public bool TryReloadAfterAccessRestored()
    {
        lock (_lock)
        {
            if (CanSave) return true;
            Load();
            return CanSave;
        }
    }

    /// <summary>Copies so callers cannot mutate the live index outside the store lock.</summary>
    public IReadOnlyList<HistoryEntry> Snapshot()
    {
        lock (_lock)
        {
            return _entries
                .OrderByDescending(e => e.Pinned)
                .ThenByDescending(e => e.CreatedLocal)
                .Select(e => e.Clone())
                .ToList();
        }
    }

    public HistoryEntry? Latest()
    {
        lock (_lock) return _entries.OrderByDescending(e => e.CreatedLocal).FirstOrDefault()?.Clone();
    }

    /// <summary>
    /// Latest recording that actually exists, ordered by file write time (stable under clock
    /// rollback), with creation time as tie-breaker. Missing index entries are skipped.
    /// </summary>
    public HistoryEntry? LatestExisting()
    {
        List<HistoryEntry> copy;
        lock (_lock) copy = _entries.Select(e => e.Clone()).ToList();
        return copy
            .Where(e =>
            {
                try { return File.Exists(e.Path); }
                catch { return false; }
            })
            .OrderByDescending(e =>
            {
                try { return File.GetLastWriteTimeUtc(e.Path); }
                catch { return DateTime.MinValue; }
            })
            .ThenByDescending(e => e.CreatedLocal)
            .FirstOrDefault();
    }

    public void Add(HistoryEntry entry) => TryAdd(entry);

    /// <summary>
    /// Adds or replaces one entry and reports whether the index reached the disk. Recovery uses the
    /// result to keep retrying indexing: published audio must never depend on this write.
    /// </summary>
    public bool TryAdd(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        bool saved;
        lock (_lock)
        {
            var stored = entry.Clone();
            _entries.RemoveAll(e => string.Equals(e.Path, stored.Path, StringComparison.OrdinalIgnoreCase));
            _entries.Add(stored);
            _dirty.Add(stored.Path);
            _removed.Remove(stored.Path);
            if (_entries.Count > MaxEntriesLimit)
            {
                // Trim the index only (never touches files); pinned entries are kept, and the
                // entry this call is adding is never the one evicted (otherwise the caller would
                // be told "indexed" after a save that omitted it).
                var removable = _entries.Where(e => !ReferenceEquals(e, stored) && !e.Pinned)
                    .OrderBy(e => e.CreatedLocal)
                    .Take(_entries.Count - MaxEntriesLimit)
                    .ToList();
                foreach (var r in removable)
                {
                    _entries.Remove(r);
                    _dirty.Add(r.Path);
                    _removed.Add(r.Path);
                }
            }

            saved = SaveLocked(forceWrite: true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    /// <summary>Adds a batch of existing files in one save. Returns how many new paths were added.</summary>
    public int AddRange(IEnumerable<HistoryEntry> entries)
    {
        var added = 0;
        var addedPaths = new List<string>();
        lock (_lock)
        {
            foreach (var entry in entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Path)) continue;
                if (_entries.Any(e => string.Equals(e.Path, entry.Path, StringComparison.OrdinalIgnoreCase))) continue;
                var stored = entry.Clone();
                _entries.Add(stored);
                _dirty.Add(stored.Path);
                _removed.Remove(stored.Path);
                addedPaths.Add(stored.Path);
                added++;
            }

            if (_entries.Count > MaxEntriesLimit)
            {
                var removable = _entries.Where(e => !addedPaths.Contains(e.Path, StringComparer.OrdinalIgnoreCase) && !e.Pinned)
                    .OrderBy(e => e.CreatedLocal)
                    .Take(_entries.Count - MaxEntriesLimit)
                    .ToList();
                foreach (var r in removable)
                {
                    _entries.Remove(r);
                    _dirty.Add(r.Path);
                    _removed.Add(r.Path);
                }
            }

            if (added > 0) SaveLocked(forceWrite: true);
        }

        if (added > 0) Changed?.Invoke(this, EventArgs.Empty);
        return added;
    }

    public void Remove(string path) => TryRemove(path);

    /// <summary>
    /// Removes one entry and reports whether the index reached the disk. A caller that deletes
    /// audio must use this result: a failed index write would otherwise leave a History entry
    /// pointing at a file that no longer exists.
    /// </summary>
    public bool TryRemove(string path)
    {
        bool saved;
        lock (_lock)
        {
            var removed = _entries.RemoveAll(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                _dirty.Add(path);
                _removed.Add(path);
            }

            // An earlier failed save may still be pending even when this path was already absent.
            saved = removed || _dirty.Count > 0 || _removed.Count > 0
                ? SaveLocked(forceWrite: true)
                : true;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    /// <summary>
    /// Rewrites one entry's path in a single document write, preserving every field (notes, pin
    /// state, dates, duration, format, recovered flag). The rename is atomic at the index level:
    /// the document either still names the old path or already names the new one, never neither.
    /// </summary>
    public bool TryRename(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return false;
        bool saved;
        lock (_lock)
        {
            var entry = _entries.FirstOrDefault(e => string.Equals(e.Path, oldPath, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                // Nothing to rewrite; an earlier failed save may still be pending though.
                return (_dirty.Count == 0 && _removed.Count == 0) || SaveLocked(forceWrite: true);
            }

            if (string.Equals(entry.Path, newPath, StringComparison.OrdinalIgnoreCase)) return true;

            // A stale entry may already name the destination (for example after an interrupted
            // rename whose index write landed twice). Keeping both would persist two paths for
            // one recording, so the stale claim is dropped and the renamed entry keeps its own
            // metadata.
            var duplicates = _entries
                .Where(e => !ReferenceEquals(e, entry) && string.Equals(e.Path, newPath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var duplicate in duplicates)
            {
                _entries.Remove(duplicate);
                _dirty.Add(duplicate.Path);
                _removed.Add(duplicate.Path);
            }

            entry.Path = newPath.Trim();
            _dirty.Add(oldPath);
            _removed.Add(oldPath);
            _dirty.Add(entry.Path);
            _removed.Remove(entry.Path);
            saved = SaveLocked(forceWrite: true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    public void Update(string path, Action<HistoryEntry> mutate)    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            if (e is null) return;
            mutate(e);
            _dirty.Add(e.Path);
            SaveLocked(forceWrite: true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Marks missing files (does not delete entries). Safe to call off the UI thread.</summary>
    public void RefreshExistence()
    {
        // Mutate only under the store lock: Save() serializes the same entry objects under
        // this lock, so writing Missing/SizeBytes outside it could persist a half-updated or
        // torn view of the index.
        lock (_lock)
        {
            foreach (var e in _entries)
            {
                try
                {
                    var fi = new FileInfo(e.Path);
                    var missing = !fi.Exists;
                    if (missing != e.Missing) e.Missing = missing;
                    if (fi.Exists && e.SizeBytes != fi.Length)
                    {
                        e.SizeBytes = fi.Length;
                        _dirty.Add(e.Path);
                    }
                }
                catch
                {
                    e.Missing = true;
                }
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save()
    {
        bool saved;
        lock (_lock)
        {
            saved = SaveLocked(forceWrite: false);
        }

        if (saved) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Writes the current index and reports whether it reached the disk.</summary>
    public bool TrySave()
    {
        bool ok;
        lock (_lock)
        {
            ok = SaveLocked(forceWrite: true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return ok;
    }

    /// <summary>Caller holds <see cref="_lock"/>. Returns false when the document did not reach disk.</summary>
    private bool SaveLocked(bool forceWrite)
    {
        LastSaveMergedExternalChanges = false;
        if (_readOnly)
        {
            LastSaveState = HistorySaveState.RefusedReadOnly;
            LastSaveError = "The portable folder is read-only; history is kept in memory and is not saved.";
            return false;
        }

        if (!CanSave)
        {
            // Access may have been restored inside this process lifetime. Re-read the primary
            // now; if it became a valid newer document, merge local edits on top instead of
            // refusing forever. A still-unreadable or damaged primary keeps the refusal.
            if (LoadState == HistoryLoadState.UnreadablePrimary)
            {
                var retry = TryReadState(_path);
                if (retry.State == HistoryFileState.Readable && retry.Text is not null)
                {
                    if (!TryMergeExternalLocked(retry.Text)) return false;
                    CanSave = true;
                    LoadState = HistoryLoadState.Readable;
                    LoadDetail = null;
                    PrimaryState = HistoryFileState.Readable;
                }
                else
                {
                    LastSaveState = HistorySaveState.RefusedUnreadable;
                    LastSaveError = string.IsNullOrWhiteSpace(LoadDetail)
                        ? $"history.json was not read from {_path}; refusing to overwrite the existing file. Restart FastVRecorder after resolving the access problem."
                        : LoadDetail;
                    return false;
                }
            }
            else
            {
                LastSaveState = HistorySaveState.RefusedUnreadable;
                LastSaveError = string.IsNullOrWhiteSpace(LoadDetail)
                    ? $"history.json was not read from {_path}; refusing to overwrite the existing file. Restart FastVRecorder after resolving the access problem."
                    : LoadDetail;
                return false;
            }
        }

        // Nothing meaningful changed: never rewrite (or create) an empty index just because a
        // save was requested. A caller that needs a durable write uses TrySave, which forces it.
        if (!forceWrite && _dirty.Count == 0 && _removed.Count == 0)
        {
            return true;
        }

        var current = TryReadState(_path);
        if (current.State == HistoryFileState.Readable && current.Text is not null)
        {
            var currentHash = HashText(current.Text);
            if (_lastDiskTextHash is null || !string.Equals(currentHash, _lastDiskTextHash, StringComparison.Ordinal))
            {
                // The document was created or replaced by another process after this store read
                // it. A newer valid document is merged; anything unreadable or malformed refuses
                // the stale write instead of destroying it.
                if (!TryMergeExternalLocked(current.Text)) return false;
            }
        }
        else if (current.State != HistoryFileState.Missing)
        {
            LastSaveState = HistorySaveState.RefusedUnreadable;
            LastSaveError = $"history.json cannot be read right now ({current.State}); refusing to overwrite it. Resolve the access problem and retry.";
            return false;
        }

        var keepBackup = !_suppressBackupOnce;
        try
        {
            var text = JsonSerializer.Serialize(_entries, Json);
            AtomicFile.WriteAllText(_path, text, keepBackup);
            _lastDiskTextHash = HashText(text);
            _primaryWasMissingAtLoad = false;
            _suppressBackupOnce = false;
            _dirty.Clear();
            _removed.Clear();
            PrimaryState = HistoryFileState.Readable;
            LastSaveError = null;
            if (LastSaveState != HistorySaveState.MergedExternalChanges) LastSaveState = HistorySaveState.Clean;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastSaveState = HistorySaveState.IoError;
            LastSaveError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Reconciles a document another process wrote after this store loaded. Entries this store
    /// touched (add/update/remove) are reapplied on top; every untouched entry keeps the newer
    /// on-disk value so external notes and pins survive.
    /// </summary>
    private bool TryMergeExternalLocked(string text)
    {
        var disk = TryParse(text);
        if (disk is null)
        {
            LastSaveState = HistorySaveState.RefusedMalformed;
            LastSaveError = "history.json was changed by another process into a malformed document; refusing to overwrite it. Resolve the file and restart FastVRecorder.";
            return false;
        }

        var memory = _entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var merged = new List<HistoryEntry>();
        var diskPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in disk)
        {
            diskPaths.Add(entry.Path);
            if (_removed.Contains(entry.Path)) continue;
            if (_dirty.Contains(entry.Path) && memory.TryGetValue(entry.Path, out var local))
            {
                merged.Add(local.Clone());
            }
            else
            {
                merged.Add(entry);
            }
        }

        foreach (var entry in _entries)
        {
            if (diskPaths.Contains(entry.Path)) continue;
            if (_dirty.Contains(entry.Path) && !_removed.Contains(entry.Path))
            {
                merged.Add(entry.Clone());
            }
        }

        _entries = merged;
        _lastDiskTextHash = HashText(text);
        LastSaveMergedExternalChanges = true;
        LastSaveState = HistorySaveState.MergedExternalChanges;
        return true;
    }

    private static List<HistoryEntry>? TryParse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            var result = new List<HistoryEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in document.RootElement.EnumerateArray())
            {
                // A null, non-object or otherwise malformed element is dropped; the rest of the
                // user's document stands instead of the whole index being declared corrupt.
                if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                HistoryEntry? entry;
                try
                {
                    entry = element.Deserialize<HistoryEntry>(Json);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    continue;
                }

                if (entry is null || string.IsNullOrWhiteSpace(entry.Path)) continue;
                entry.Path = entry.Path.Trim();
                if (!seen.Add(entry.Path)) continue;
                if (entry.Format is null) entry.Format = "WAV";
                result.Add(entry);
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps the damaged bytes without ever replacing an existing witness. The first free
    /// <c>.corrupt</c> / <c>.corrupt-N</c> name is used; returns the name actually written, or null
    /// when preservation failed.
    /// </summary>
    private string? PreserveCorrupt()
    {
        try
        {
            if (!File.Exists(_path)) return null;

            var target = _path + ".corrupt";
            for (var n = 1; n <= 1000 && (File.Exists(target) || Directory.Exists(target)); n++)
            {
                target = _path + ".corrupt-" + n;
            }

            if (File.Exists(target) || Directory.Exists(target)) return null;
            File.Copy(_path, target, overwrite: false);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DescribeUnreadablePrimary(HistoryFileState state) => state switch
    {
        HistoryFileState.AccessDenied =>
            "history.json exists but access was denied. The index is read-only until access is restored.",
        HistoryFileState.SharingViolation =>
            "history.json is locked by another program. The index is read-only until the lock clears.",
        _ =>
            "history.json exists but could not be read. The index is read-only until the file is accessible.",
    };

    private sealed record FileReadResult(HistoryFileState State, string? Text);

    private static FileReadResult TryReadState(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return new FileReadResult(HistoryFileState.Readable, reader.ReadToEnd());
            }
            catch (FileNotFoundException)
            {
                return new FileReadResult(HistoryFileState.Missing, null);
            }
            catch (DirectoryNotFoundException)
            {
                return new FileReadResult(HistoryFileState.Missing, null);
            }
            catch (UnauthorizedAccessException)
            {
                return new FileReadResult(HistoryFileState.AccessDenied, null);
            }
            catch (IOException ex)
            {
                var code = ex.HResult & 0xFFFF;
                var sharing = code is 32 or 33;
                if (!sharing || attempt == 2)
                {
                    return new FileReadResult(sharing ? HistoryFileState.SharingViolation : HistoryFileState.IoError, null);
                }

                Thread.Sleep(50);
            }
        }

        return new FileReadResult(HistoryFileState.IoError, null);
    }

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
