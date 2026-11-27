using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.Recovery;

/// <summary>One recording segment known to the portable folder journal.</summary>
public sealed class JournalEntry
{
    public required string PartPath { get; set; }

    /// <summary>Stable transaction identity shared with the beside-the-audio receipt.</summary>
    public string? TransactionId { get; set; }

    /// <summary>Monotonic revision of the transaction state, used to order conflicting receipts.</summary>
    public long Revision { get; set; }

    public string? MetaPath { get; set; }

    /// <summary>The desired or actually committed final path, depending on <see cref="State"/>.</summary>
    public string? FinalPath { get; set; }

    public DateTime StartedUtc { get; set; }

    public string Format { get; set; } = "WAV";

    /// <summary>
    /// Durable transaction state:
    /// <c>recording</c> (the part is still being written), <c>committing</c> (a final path has been
    /// reserved and the part is being renamed), <c>encoding</c> (an exact MP3 destination is
    /// reserved and the WAV is being converted), <c>published</c> (audio exists at
    /// <see cref="FinalPath"/> and the index has not been reconciled yet).
    /// </summary>
    public string State { get; set; } = JournalStates.Recording;

    /// <summary>For an MP3 transaction: the intermediate WAV that must survive until the MP3 is durable.</summary>
    public string? IntermediatePath { get; set; }

    public double? DurationSeconds { get; set; }

    public long? SizeBytes { get; set; }

    /// <summary>SHA-256 of the PCM payload this transaction produced.</summary>
    public string? SourceWavSha256 { get; set; }

    /// <summary>SHA-256 of the encoded MP3 bytes, recorded before the final rename.</summary>
    public string? EncodedSha256 { get; set; }

    public JournalEntry Clone() => new()
    {
        PartPath = PartPath,
        TransactionId = TransactionId,
        Revision = Revision,
        MetaPath = MetaPath,
        FinalPath = FinalPath,
        StartedUtc = StartedUtc,
        Format = Format,
        State = State,
        IntermediatePath = IntermediatePath,
        DurationSeconds = DurationSeconds,
        SizeBytes = SizeBytes,
        SourceWavSha256 = SourceWavSha256,
        EncodedSha256 = EncodedSha256,
    };
}

public static class JournalStates
{
    public const string Recording = "recording";
    public const string Committing = "committing";
    public const string Encoding = "encoding";
    public const string Published = "published";
}

/// <summary>Structural outcome of loading the journal document.</summary>
public enum JournalLoadState
{
    /// <summary>No primary and no backup existed; the journal starts empty and may be created.</summary>
    Missing,

    /// <summary>The primary document was read and parsed.</summary>
    Readable,

    /// <summary>The primary was missing/damaged and a valid backup supplied the entries.</summary>
    RecoveredFromBackup,

    /// <summary>The primary exists but could not be read; the in-memory list may come from the backup.</summary>
    UnreadablePrimary,

    /// <summary>The primary is malformed; it was preserved and no backup was rotated over.</summary>
    DamagedPrimary,

    /// <summary>The primary is malformed and the backup cannot be read either; nothing may be written.</summary>
    DamagedPrimaryBackupUnreadable,

    /// <summary>The primary is missing and its backup is malformed; the journal starts empty.</summary>
    DamagedBackup,
}

public enum JournalSaveState
{
    Clean,
    MergedExternalChanges,
    RefusedUnreadable,
    RefusedMalformed,
    RefusedConflict,
    RefusedReadOnly,
    IoError,
}

/// <summary>
/// config/active-recordings.json: lets the next process find partial recordings even when the
/// configured recording folder is on a temporarily unavailable drive.
///
/// An unreadable primary is never collapsed into "no entries" and never overwritten: the store
/// keeps the genuinely loaded generation, refuses to lose a valid backup behind a malformed
/// primary, re-reads the document before every write, merges a newer valid document path-by-path,
/// and refuses a stale mutation whose target was changed or retired by another process.
/// Failed saves keep their pending add/update/remove state so a retry can still commit.
/// </summary>
public sealed class RecordingJournal
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };
    private readonly string _path;
    private readonly bool _readOnly;
    private readonly object _lock = new();
    private List<JournalEntry> _entries = new();
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _removedFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _loadedFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastDiskTextHash;
    private bool _suppressBackupOnce;
    private bool _backupProvidedEntries;

    public RecordingJournal(string path) : this(path, readOnly: false) { }

    public RecordingJournal(string path, bool readOnly)
    {
        _path = path;
        _readOnly = readOnly;
        Load();
    }

    public string FilePath => _path;

    public string? LastError { get; private set; }

    /// <summary>Structural load state of the journal document at the last load.</summary>
    public JournalLoadState LoadState { get; private set; } = JournalLoadState.Missing;

    public JournalFileState PrimaryState { get; private set; } = JournalFileState.Missing;

    public JournalFileState BackupState { get; private set; } = JournalFileState.Missing;

    public string? LoadDetail { get; private set; }

    /// <summary>True when the in-memory entries were supplied by the backup document.</summary>
    public bool LoadedFromBackup => _backupProvidedEntries;

    /// <summary>False while an unreadable/damaged primary blocks a safe write.</summary>
    public bool CanSave { get; private set; } = true;

    public JournalSaveState LastSaveState { get; private set; } = JournalSaveState.Clean;

    /// <summary>True when the last save merged transactions written by another process.</summary>
    public bool LastSaveMergedExternalChanges { get; private set; }

    /// <summary>SHA-256 of the document text the in-memory state is based on. Null when no primary existed.</summary>
    public string? LoadedDocumentHash { get; private set; }

    /// <summary>True when pending adds/updates/removals have not reached the disk yet.</summary>
    public bool HasPendingChanges
    {
        get
        {
            lock (_lock) return _dirty.Count > 0 || _removed.Count > 0;
        }
    }

    public void Load()
    {
        lock (_lock)
        {
            // An explicit reload must not silently drop a mutation whose save failed. Pending
            // adds/updates and tombstones are re-applied on top of the newly loaded document.
            var pendingDirty = _dirty.ToList();
            var pendingRemoved = _removed.ToList();
            var pendingEntries = _entries
                .GroupBy(e => Key(e.PartPath), StringComparer.OrdinalIgnoreCase)
                .Where(g => pendingDirty.Contains(g.Key))
                .ToDictionary(g => g.Key, g => g.Last().Clone(), StringComparer.OrdinalIgnoreCase);

            var backupPath = _path + ".bak";
            var primary = DocumentFile.TryRead(_path);
            var backup = DocumentFile.TryRead(backupPath);
            PrimaryState = Map(primary.State);
            BackupState = Map(backup.State);
            _suppressBackupOnce = false;
            _backupProvidedEntries = false;
            _lastDiskTextHash = null;
            LoadedDocumentHash = null;
            _dirty.Clear();
            _removed.Clear();
            _removedFingerprints.Clear();
            _loadedFingerprints.Clear();
            LastSaveMergedExternalChanges = false;
            LastSaveState = JournalSaveState.Clean;
            LastError = null;
            LoadDetail = null;
            CanSave = true;

            var loaded = new List<JournalEntry>();
            if (primary.State == DocumentReadState.Readable && primary.Text is not null)
            {
                _lastDiskTextHash = DocumentFile.HashText(primary.Text);
                LoadedDocumentHash = _lastDiskTextHash;
                if (TryParse(primary.Text) is { } entries)
                {
                    loaded = entries.Entries;
                    if (entries.Skipped > 0 || entries.Duplicates > 0)
                    {
                        PreservePartiallyParseable(primary.Text, entries);
                        LoadState = JournalLoadState.Readable;
                        LoadDetail = "active-recordings.json contained " + entries.Skipped +
                                     " unreadable and " + entries.Duplicates +
                                     " duplicate transaction entries; the original bytes were kept as active-recordings.json.partial-corrupt.";
                    }
                    else
                    {
                        LoadState = JournalLoadState.Readable;
                    }
                }
                else
                {
                    // Readable but malformed. Preserve the bytes, and never rotate this document
                    // into the valid-backup slot on the next write.
                    PreserveCorrupt();
                    _suppressBackupOnce = true;
                    if (backup.State == DocumentReadState.Readable && backup.Text is not null &&
                        TryParse(backup.Text) is { } fromBackup)
                    {
                        loaded = fromBackup.Entries;
                        _backupProvidedEntries = true;
                        LoadState = JournalLoadState.RecoveredFromBackup;
                        LoadDetail = "active-recordings.json is damaged; the previous valid journal was restored from its backup.";
                    }
                    else if (backup.State is DocumentReadState.AccessDenied or DocumentReadState.SharingViolation or DocumentReadState.IoError)
                    {
                        LoadState = JournalLoadState.DamagedPrimaryBackupUnreadable;
                        CanSave = false;
                        LoadDetail = "active-recordings.json is damaged AND its backup cannot be read; nothing will be overwritten until the backup is accessible.";
                    }
                    else
                    {
                        LoadState = JournalLoadState.DamagedPrimary;
                        LoadDetail = "active-recordings.json is damaged; the damaged file was kept as active-recordings.json.corrupt and the journal starts empty.";
                    }
                }
            }
            else if (primary.State == DocumentReadState.Missing)
            {
                if (backup.State == DocumentReadState.Readable && backup.Text is not null)
                {
                    if (TryParse(backup.Text) is { } fromBackup)
                    {
                        loaded = fromBackup.Entries;
                        _backupProvidedEntries = true;
                        LoadState = JournalLoadState.RecoveredFromBackup;
                        LoadDetail = "active-recordings.json was missing; the previous valid journal was restored from its backup.";
                    }
                    else
                    {
                        LoadState = JournalLoadState.DamagedBackup;
                        LoadDetail = "active-recordings.json is missing and its backup is damaged; the journal starts empty.";
                    }
                }
                else if (backup.State is DocumentReadState.AccessDenied or DocumentReadState.SharingViolation or DocumentReadState.IoError)
                {
                    // The primary is gone but the only surviving generation is unreadable. Writing
                    // now would rotate that unreadable backup away on the following save, so the
                    // journal starts empty in memory and refuses writes until it can be adopted.
                    LoadState = JournalLoadState.UnreadablePrimary;
                    CanSave = false;
                    LoadDetail = "active-recordings.json is missing and its backup is currently unreadable; journal writes are refused until the backup can be read.";
                }
                else
                {
                    LoadState = JournalLoadState.Missing;
                }
            }
            else
            {
                // The primary exists but was not read (locked, denied, I/O error). This is never
                // corruption: use a readable backup in memory but refuse every write until access
                // is restored so the newer primary can be adopted instead of overwritten.
                CanSave = false;
                LoadState = JournalLoadState.UnreadablePrimary;
                LoadDetail = DescribeUnreadablePrimary(Map(primary.State));
                if (backup.State == DocumentReadState.Readable && backup.Text is not null &&
                    TryParse(backup.Text) is { } backupEntries)
                {
                    loaded = backupEntries.Entries;
                    _backupProvidedEntries = true;
                }
            }

            _entries = loaded;
            RememberFingerprints(loaded);
            ReapplyPendingLocked(pendingDirty, pendingEntries, pendingRemoved);
        }
    }

    private void ReapplyPendingLocked(
        IReadOnlyCollection<string> dirty,
        IReadOnlyDictionary<string, JournalEntry> pendingEntries,
        IReadOnlyCollection<string> removed)
    {
        foreach (var key in dirty)
        {
            _entries.RemoveAll(e => string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase));
            if (pendingEntries.TryGetValue(key, out var entry))
            {
                _entries.Add(entry);
                _dirty.Add(key);
            }
        }

        foreach (var key in removed)
        {
            if (_removedFingerprints.TryGetValue(key, out var fingerprint))
            {
                // A tombstone retires the transaction instance it was created for, never a
                // genuinely new receipt that later reused the same part path.
                _entries.RemoveAll(e =>
                    string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Fingerprint(e), fingerprint, StringComparison.Ordinal));
            }
            else
            {
                _entries.RemoveAll(e => string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase));
            }

            _removed.Add(key);
        }
    }

    /// <summary>
    /// Retries a load that failed only because the primary could not be read. Pending in-memory
    /// mutations are committed through the normal merge path instead of being discarded.
    /// Returns true when the journal can write again.
    /// </summary>
    public bool TryReloadAfterAccessRestored()
    {
        lock (_lock)
        {
            if (CanSave && !HasPendingChangesLocked) return true;
            if (HasPendingChangesLocked) return SaveLocked();
            Load();
            return CanSave;
        }
    }

    public IReadOnlyList<JournalEntry> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Select(e => e.Clone()).ToList();
        }
    }

    public bool Add(JournalEntry entry)
    {
        lock (_lock)
        {
            var key = Key(entry.PartPath);
            _entries.RemoveAll(e => string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase));
            _entries.Add(entry.Clone());
            _dirty.Add(key);
            _removed.Remove(key);
            _removedFingerprints.Remove(key);
            return SaveLocked();
        }
    }

    /// <summary>Replaces the journal entry for <paramref name="partPath"/> and persists the change.</summary>
    public bool Update(string partPath, Action<JournalEntry> mutate)
    {
        lock (_lock)
        {
            var key = Key(partPath);
            var entry = _entries.FirstOrDefault(e => string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            mutate(entry);
            _dirty.Add(key);
            _removed.Remove(key);
            _removedFingerprints.Remove(key);
            return SaveLocked();
        }
    }

    public bool Remove(string partPath)
    {
        lock (_lock)
        {
            var key = Key(partPath);
            var existing = _entries.FirstOrDefault(e => string.Equals(Key(e.PartPath), key, StringComparison.OrdinalIgnoreCase));
            if (existing is null && !_removed.Contains(key))
            {
                // Nothing to retire. Return the write state: an earlier failed save may still be
                // pending and the caller must not be told the journal is clean.
                return !HasPendingChangesLocked || SaveLocked();
            }

            if (existing is not null)
            {
                _entries.Remove(existing);
                // Remember exactly which transaction instance the tombstone retires so a later
                // receipt that reuses the same path is not deleted by a stale tombstone.
                _removedFingerprints[key] = Fingerprint(existing);
            }

            _dirty.Remove(key);
            _removed.Add(key);
            return SaveLocked();
        }
    }

    /// <summary>Retries any pending add/update/remove without changing the in-memory journal.</summary>
    public bool TrySave()
    {
        lock (_lock) return SaveLocked();
    }

    /// <summary>Journal entries may be stored absolute or relative; aliases are the same file.</summary>
    internal static bool SamePath(string left, string right) =>
        string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase);

    private bool HasPendingChangesLocked => _dirty.Count > 0 || _removed.Count > 0;

    private static string Key(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path ?? string.Empty;
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static JournalFileState Map(DocumentReadState state) => state switch
    {
        DocumentReadState.Missing => JournalFileState.Missing,
        DocumentReadState.Readable => JournalFileState.Readable,
        DocumentReadState.AccessDenied => JournalFileState.AccessDenied,
        DocumentReadState.SharingViolation => JournalFileState.SharingViolation,
        _ => JournalFileState.IoError,
    };

    private readonly record struct JournalParse(List<JournalEntry> Entries, int Skipped, int Duplicates);

    private static JournalParse? TryParse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            // First appearance order is preserved; a duplicate transaction keeps the receipt with
            // the highest transaction revision (never merely the last line in the file).
            var order = new List<string>();
            var byKey = new Dictionary<string, JournalEntry>(StringComparer.OrdinalIgnoreCase);
            var skipped = 0;
            var duplicates = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    skipped++;
                    continue;
                }

                JournalEntry? entry;
                try
                {
                    entry = element.Deserialize<JournalEntry>(Json);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    skipped++;
                    continue;
                }

                if (entry is null || string.IsNullOrWhiteSpace(entry.PartPath))
                {
                    skipped++;
                    continue;
                }

                if (entry.State is null) entry.State = JournalStates.Recording;
                if (string.IsNullOrWhiteSpace(entry.Format)) entry.Format = "WAV";
                var key = Key(entry.PartPath);
                if (byKey.TryGetValue(key, out var existing))
                {
                    duplicates++;
                    byKey[key] = PreferDuplicate(existing, entry);
                }
                else
                {
                    byKey[key] = entry;
                    order.Add(key);
                }
            }

            return new JournalParse(order.Select(k => byKey[k]).ToList(), skipped, duplicates);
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

    private static JournalEntry PreferDuplicate(JournalEntry first, JournalEntry second)
    {
        if (second.Revision != first.Revision) return second.Revision > first.Revision ? second : first;
        var firstRank = StateRank(first.State);
        var secondRank = StateRank(second.State);
        if (secondRank != firstRank) return secondRank > firstRank ? second : first;
        if (string.IsNullOrWhiteSpace(first.FinalPath) && !string.IsNullOrWhiteSpace(second.FinalPath)) return second;
        if (!string.IsNullOrWhiteSpace(first.FinalPath) && string.IsNullOrWhiteSpace(second.FinalPath)) return first;
        if (!string.IsNullOrWhiteSpace(second.EncodedSha256) && string.IsNullOrWhiteSpace(first.EncodedSha256)) return second;
        return first;
    }

    private static int StateRank(string? state) => state?.ToLowerInvariant() switch
    {
        JournalStates.Published => 4,
        JournalStates.Encoding => 3,
        JournalStates.Committing => 2,
        JournalStates.Recording => 1,
        _ => 0,
    };

    private static string Fingerprint(JournalEntry entry) => DocumentFile.HashText(JsonSerializer.Serialize(entry, Json));

    private void RememberFingerprints(IEnumerable<JournalEntry> entries)
    {
        _loadedFingerprints = entries.ToDictionary(
            e => Key(e.PartPath),
            Fingerprint,
            StringComparer.OrdinalIgnoreCase);
    }

    private bool SaveLocked()
    {
        LastSaveMergedExternalChanges = false;
        if (_readOnly)
        {
            LastSaveState = JournalSaveState.RefusedReadOnly;
            LastError = "The portable folder is read-only; the recording journal is kept in memory and is not saved.";
            return false;
        }

        if (!CanSave)
        {
            // Access may have been restored inside this process lifetime. Re-read the primary
            // now; a valid newer document is merged under the local mutations instead of being
            // overwritten, and a still-unreadable/damaged primary keeps the refusal.
            if (LoadState == JournalLoadState.UnreadablePrimary)
            {
                var retry = DocumentFile.TryRead(_path);
                if (retry.State == DocumentReadState.Readable && retry.Text is not null)
                {
                    if (!TryMergeExternalLocked(retry.Text)) return false;
                    CanSave = true;
                    LoadState = JournalLoadState.Readable;
                    LoadDetail = null;
                    PrimaryState = JournalFileState.Readable;
                }
                else if (retry.State == DocumentReadState.Missing)
                {
                    // The primary vanished and the earlier load was blocked by its unreadable
                    // backup. Re-run the load now that access may have been restored; pending
                    // mutations are re-applied rather than discarded.
                    Load();
                    if (!CanSave)
                    {
                        LastSaveState = JournalSaveState.RefusedUnreadable;
                        LastError = string.IsNullOrWhiteSpace(LoadDetail)
                            ? $"active-recordings.json was not read from {_path}; refusing to overwrite it. Resolve the access problem and retry."
                            : LoadDetail;
                        return false;
                    }
                }
                else
                {
                    LastSaveState = JournalSaveState.RefusedUnreadable;
                    LastError = string.IsNullOrWhiteSpace(LoadDetail)
                        ? $"active-recordings.json was not read from {_path}; refusing to overwrite it. Resolve the access problem and retry."
                        : LoadDetail;
                    return false;
                }
            }
            else
            {
                LastSaveState = JournalSaveState.RefusedUnreadable;
                LastError = string.IsNullOrWhiteSpace(LoadDetail)
                    ? $"active-recordings.json was not read from {_path}; refusing to overwrite it. Resolve the access problem and retry."
                    : LoadDetail;
                return false;
            }
        }

        if (!HasPendingChangesLocked)
        {
            LastError = null;
            return true;
        }

        // Serialize the generation check and the replacement across processes: without an
        // OS-enforced lease another session could write between the re-read and AtomicFile.
        using var writeLease = LockFileLease.TryAcquire(_path + ".lock", out var leaseState, out var leaseError);
        if (writeLease is null)
        {
            LastSaveState = JournalSaveState.RefusedConflict;
            LastError = leaseState == LockFileLeaseState.Held
                ? "Another process is writing active-recordings.json; the journal write was deferred and will be retried. " + leaseError
                : "The journal write lease could not be acquired (" + leaseState + "); the write was deferred. " + leaseError;
            return false;
        }

        var current = DocumentFile.TryRead(_path);
        if (current.State == DocumentReadState.Readable && current.Text is not null)
        {
            var currentHash = DocumentFile.HashText(current.Text);
            if (_lastDiskTextHash is null || !string.Equals(currentHash, _lastDiskTextHash, StringComparison.Ordinal))
            {
                // The document was created or replaced by another process after this store read
                // it. A newer valid document is merged; anything unreadable or malformed refuses
                // the stale write instead of destroying it.
                if (!TryMergeExternalLocked(current.Text)) return false;
            }
        }
        else if (current.State != DocumentReadState.Missing)
        {
            LastSaveState = JournalSaveState.RefusedUnreadable;
            LastError = $"active-recordings.json cannot be read right now ({current.State}); refusing to overwrite it. Resolve the access problem and retry.";
            return false;
        }

        var keepBackup = !_suppressBackupOnce;
        try
        {
            var text = JsonSerializer.Serialize(_entries, Json);
            AtomicFile.WriteAllText(_path, text, keepBackup);
            _lastDiskTextHash = DocumentFile.HashText(text);
            LoadedDocumentHash = _lastDiskTextHash;
            _suppressBackupOnce = false;
            _dirty.Clear();
            _removed.Clear();
            _removedFingerprints.Clear();
            RememberFingerprints(_entries);
            PrimaryState = JournalFileState.Readable;
            LastError = null;
            if (LastSaveState != JournalSaveState.MergedExternalChanges) LastSaveState = JournalSaveState.Clean;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The pending mutations stay in _entries/_dirty/_removed so a retry can commit them;
            // the caller gets false and must not claim durable recovery information was retired.
            LastSaveState = JournalSaveState.IoError;
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Reconciles a document another process wrote after this store loaded. Transactions this
    /// store added/updated/removed are reapplied on top only when their target did not change on
    /// disk; every untouched transaction keeps the newer on-disk value. A stale mutation whose
    /// target was changed or retired externally is refused instead of silently resolving a conflict.
    /// </summary>
    private bool TryMergeExternalLocked(string text)
    {
        var disk = TryParse(text);
        if (disk is null)
        {
            LastSaveState = JournalSaveState.RefusedMalformed;
            LastError = "active-recordings.json was changed by another process into a malformed document; refusing to overwrite it. Resolve the file and restart FastVRecorder.";
            return false;
        }

        if (disk.Value.Skipped > 0 || disk.Value.Duplicates > 0)
        {
            PreservePartiallyParseable(text, disk.Value);
        }

        var memory = _entries
            .GroupBy(e => Key(e.PartPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        var merged = new List<JournalEntry>();
        var diskKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflict = false;

        foreach (var entry in disk.Value.Entries)
        {
            var key = Key(entry.PartPath);
            diskKeys.Add(key);
            if (_removed.Contains(key) &&
                (!_removedFingerprints.TryGetValue(key, out var retiredFingerprint) ||
                 string.Equals(Fingerprint(entry), retiredFingerprint, StringComparison.Ordinal)))
            {
                // The tombstone belongs to this exact transaction instance. A receipt that
                // reused the path afterwards is a new transaction and survives.
                continue;
            }
            if (_dirty.Contains(key))
            {
                if (!memory.TryGetValue(key, out var local))
                {
                    conflict = true;
                    continue;
                }

                if (_loadedFingerprints.TryGetValue(key, out var prior) &&
                    !string.Equals(Fingerprint(entry), prior, StringComparison.Ordinal))
                {
                    // Another process changed this exact transaction while this store tried to
                    // update it: neither version can be proven newer.
                    conflict = true;
                    continue;
                }

                merged.Add(local.Clone());
            }
            else
            {
                merged.Add(entry);
            }
        }

        foreach (var entry in _entries)
        {
            var key = Key(entry.PartPath);
            if (diskKeys.Contains(key) || _removed.Contains(key)) continue;
            if (_dirty.Contains(key))
            {
                if (_loadedFingerprints.ContainsKey(key))
                {
                    // Locally updated, but another process retired the transaction.
                    conflict = true;
                    continue;
                }

                merged.Add(entry.Clone());
            }
        }

        if (conflict)
        {
            LastSaveState = JournalSaveState.RefusedConflict;
            LastError = "active-recordings.json was changed by another process and conflicts with a pending journal update; the stale write was refused. Restart FastVRecorder to adopt the newer journal.";
            return false;
        }

        _entries = merged;
        _lastDiskTextHash = DocumentFile.HashText(text);
        RememberFingerprints(merged);
        LastSaveMergedExternalChanges = true;
        LastSaveState = JournalSaveState.MergedExternalChanges;
        return true;
    }

    private void PreserveCorrupt()
    {
        try
        {
            if (File.Exists(_path)) File.Copy(_path, _path + ".corrupt", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Keeps the exact bytes of a document that was mostly parseable but lost individual
    /// transactions, so a partially recoverable receipt is never silently rewritten away.
    /// </summary>
    private void PreservePartiallyParseable(string text, JournalParse parse)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_path + ".partial-corrupt", text, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string DescribeUnreadablePrimary(JournalFileState state) => state switch
    {
        JournalFileState.AccessDenied =>
            "active-recordings.json exists but access was denied. Recovery journal writes are refused until access is restored.",
        JournalFileState.SharingViolation =>
            "active-recordings.json is locked by another program. Recovery journal writes are refused until the lock clears.",
        _ =>
            "active-recordings.json exists but could not be read. Recovery journal writes are refused until the file is accessible.",
    };
}

public enum JournalFileState
{
    Missing,
    Readable,
    AccessDenied,
    SharingViolation,
    IoError,
    Malformed,
}
