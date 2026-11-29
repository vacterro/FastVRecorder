using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FastVRecorder.Core.Files;

public interface ICounterStore
{
    /// <summary>
    /// Allocates the next number for <paramref name="key"/>. While the counter document is
    /// persistable a value is never handed out twice, across restarts either. When persistence is
    /// unavailable the value is unique within this store instance only (the application runs one
    /// store per process); naming still never overwrites an existing recording, because the file
    /// itself is created with <c>CreateNew</c>.
    /// </summary>
    int Next(string key);

    /// <summary>
    /// The value <see cref="Next"/> would allocate, without allocating it. It is a hint: another
    /// process may consume it first, so a caller must still create the file exclusively.
    /// </summary>
    int Peek(string key);
}

/// <summary>Thrown when a counter has reached the largest value it can represent.</summary>
public sealed class CounterExhaustedException : IOException
{
    public CounterExhaustedException(string key)
        : base($"The recording counter '{key}' reached its maximum value; no further number can be allocated without reusing one.") { }
}

public enum CounterLoadState
{
    /// <summary>No counter document and no backup existed.</summary>
    Missing,

    /// <summary>The primary document was read and parsed.</summary>
    Readable,

    /// <summary>The primary was unusable; a valid backup supplied the values.</summary>
    RecoveredFromBackup,

    /// <summary>The primary exists but is damaged; it was preserved and writes continue safely.</summary>
    DamagedPrimary,

    /// <summary>The primary exists but cannot be read right now; writes are refused.</summary>
    UnreadablePrimary,

    /// <summary>Both generations are damaged or unreadable; nothing may be written.</summary>
    DamagedBoth,
}

/// <summary>
/// Persistent counters stored as JSON next to the settings.
///
/// Persistence contract (mirrors the HistoryStore and RecordingJournal rules):
/// - A damaged primary is preserved as <c>.corrupt</c> (or the first free numbered variant) and
///   never rotated over a valid backup. When the damaged bytes cannot be copied aside, writes are
///   refused instead of silently destroying the evidence.
/// - An unreadable primary keeps the values from a readable backup in memory but refuses every
///   write until access returns, so a newer document is adopted instead of overwritten.
/// - Every write re-reads the document and compares its SHA-256 with the bytes this store last
///   read or wrote. A different valid document is merged with <c>max</c> per key, so counters never
///   move backwards across processes; an unreadable or malformed one refuses the stale write.
/// - The read-allocate-persist critical section is serialized across store instances and processes
///   through a bounded OS lock-file lease. When the lease cannot be acquired inside the bounded
///   wait, allocation continues in memory but the shared document is never written: the increment
///   stays pending and a later leased operation merges and persists it. The file itself is always
///   created with <c>CreateNew</c>, so existing audio is never overwritten.
/// - A load or a peek never writes anything, so inspecting a damaged document creates no files;
///   the damaged bytes are copied aside only by the first leased persist.
/// - Increments survive a failed write in memory and are persisted by the next successful write.
/// - Exhaustion throws instead of silently restarting at 1.
/// </summary>
public sealed class JsonCounterStore : ICounterStore
{
    private readonly string _path;
    private readonly bool _readOnly;
    private readonly object _lock = new();
    private Dictionary<string, int>? _values;
    private string? _lastDiskTextHash;
    private bool _suppressBackupOnce;
    private bool _loaded;
    private bool _preservationFailed;
    private bool _needsPreservation;

    /// <summary>
    /// Test seam: runs after a value is reserved and before it is persisted. The counter lease is
    /// held at this point, so a test can deterministically overlap two allocations.
    /// </summary>
    internal static readonly AsyncLocal<Action?> AllocationObservedHook = new();

    public JsonCounterStore(string path) : this(path, readOnly: false) { }

    /// <param name="readOnly">
    /// True when the portable folder cannot be written: allocation still advances in memory
    /// (names stay unique in this session) but no document is created or replaced.
    /// </param>
    public JsonCounterStore(string path, bool readOnly)
    {
        _path = path;
        _readOnly = readOnly;
    }

    /// <summary>Last write failure, if the counter document could not be persisted.</summary>
    public string? LastError { get; private set; }

    public CounterLoadState LoadState { get; private set; } = CounterLoadState.Missing;

    public string? LoadDetail { get; private set; }

    public string FilePath => _path;

    public int Next(string key)
    {
        // The lease makes the read-allocate-persist section exclusive across instances and
        // processes; without it two stores can both observe the same generation and hand out the
        // same number. Acquisition is bounded so a wedged peer never blocks recording. When it
        // fails the value is allocated in memory only: the shared document is not written without
        // the lease, and the pending increment is merged by the next leased operation.
        using var lease = TryAcquireCounterLease(out var leaseError);
        lock (_lock)
        {
            var values = LoadLocked();
            // Adopt a generation another process wrote BEFORE allocating, so this store never hands
            // out a number that is already behind the on-disk sequence.
            TryRefreshFromDiskLocked(values);
            var next = values.TryGetValue(key, out var v) ? Math.Max(1, v) : 1;
            if (next >= int.MaxValue)
            {
                LastError = new CounterExhaustedException(key).Message;
                throw new CounterExhaustedException(key);
            }

            values[key] = next + 1;
            Prune(values);
            AllocationObservedHook.Value?.Invoke();
            PersistLocked(values, lease is not null, leaseError);
            return next;
        }
    }

    public int Peek(string key)
    {
        lock (_lock)
        {
            var values = LoadLocked();
            TryRefreshFromDiskLocked(values);
            var next = values.TryGetValue(key, out var v) ? Math.Max(1, v) : 1;
            if (next >= int.MaxValue) throw new CounterExhaustedException(key);
            return next;
        }
    }

    /// <summary>
    /// Acquires the cross-instance allocation lease with a bounded wait. The lease file is stable
    /// and reusable; this returns null when the directory is not writable or a peer holds it past
    /// the bound, in which case allocation continues without claiming serialization.
    /// </summary>
    private LockFileLease? TryAcquireCounterLease(out string? error)
    {
        error = null;
        if (_readOnly) return null;

        var leasePath = _path + ".lock";
        var deadline = Environment.TickCount64 + 2000;
        do
        {
            var lease = LockFileLease.TryAcquire(leasePath, out var state, out var attemptError);
            if (lease is not null) return lease;
            if (state == LockFileLeaseState.Unavailable)
            {
                error = attemptError;
                return null;
            }

            Thread.Sleep(10);
        }
        while (Environment.TickCount64 < deadline);

        error = "The counter lease was held by another instance for longer than the bounded wait.";
        return null;
    }

    /// <summary>
    /// Merges a newer valid generation written by another process (max per key, so a counter never
    /// moves backwards). Returns false when the current document cannot be trusted, in which case
    /// the caller keeps allocating in memory and <see cref="PersistLocked"/> refuses to write.
    /// </summary>
    private bool TryRefreshFromDiskLocked(Dictionary<string, int> values)
    {
        var current = TryReadState(_path);
        if (current.State == CounterFileState.Missing) return true;
        if (current.State != CounterFileState.Readable || current.Text is null) return false;

        var currentHash = HashText(current.Text);
        if (_lastDiskTextHash is not null && string.Equals(currentHash, _lastDiskTextHash, StringComparison.Ordinal))
        {
            return true;
        }

        var external = TryParse(current.Text);
        if (external is null) return false;
        foreach (var pair in external)
        {
            values[pair.Key] = values.TryGetValue(pair.Key, out var mine)
                ? Math.Max(mine, pair.Value)
                : pair.Value;
        }

        _lastDiskTextHash = currentHash;
        return true;
    }

    /// <summary>Forces a load so startup can report a damaged counter document before recording.</summary>
    public void EnsureLoaded()
    {
        lock (_lock) LoadLocked();
    }

    private Dictionary<string, int> LoadLocked()
    {
        if (_loaded && _values is not null) return _values;
        _loaded = true;

        var primary = TryReadState(_path);
        var backup = TryReadState(_path + ".bak");
        _suppressBackupOnce = false;

        if (primary.State == CounterFileState.Readable && primary.Text is not null)
        {
            _lastDiskTextHash = HashText(primary.Text);
            var parsed = TryParse(primary.Text);
            if (parsed is not null)
            {
                LoadState = CounterLoadState.Readable;
                return _values = parsed;
            }

            // Readable but damaged: the bytes are kept and never rotated into the backup slot. The
            // witness copy is deferred to the first leased persist, so loading or peeking stays
            // non-mutating even when the document is damaged.
            _suppressBackupOnce = true;
            _needsPreservation = true;
            LoadState = CounterLoadState.DamagedPrimary;
            LoadDetail = _readOnly
                ? "counters.json is damaged; counters run read-only, so no document is written."
                : "counters.json is damaged; the damaged file will be kept as " +
                  Path.GetFileName(NextFreeCorruptName()) + " on the next counter update.";

            if (backup.State == CounterFileState.Readable && backup.Text is not null &&
                TryParse(backup.Text) is { } fromBackup)
            {
                return _values = fromBackup;
            }

            if (backup.State != CounterFileState.Missing)
            {
                LoadState = CounterLoadState.DamagedBoth;
                LoadDetail += " Its backup could not be used either; nothing will be overwritten.";
            }

            return _values = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        if (primary.State == CounterFileState.Missing)
        {
            if (backup.State == CounterFileState.Readable && backup.Text is not null &&
                TryParse(backup.Text) is { } fromBackup)
            {
                LoadState = CounterLoadState.RecoveredFromBackup;
                LoadDetail = "counters.json was missing; the previous values were restored from counters.json.bak.";
                return _values = fromBackup;
            }

            if (backup.State != CounterFileState.Missing)
            {
                // The previous values may exist but cannot be read: writing now could reuse one.
                LoadState = CounterLoadState.DamagedBoth;
                LoadDetail = "counters.json is missing and its backup cannot be used; counters are in memory only.";
            }
            else
            {
                LoadState = CounterLoadState.Missing;
            }

            return _values = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        // The primary exists but was not read (locked/denied/I/O). Never corruption, never a
        // reason to write over it: use the backup in memory and refuse writes until access returns.
        LoadState = CounterLoadState.UnreadablePrimary;
        LoadDetail = "counters.json exists but could not be read; counters are kept in memory and no document will be overwritten.";
        return _values = backup.State == CounterFileState.Readable && backup.Text is not null &&
                         TryParse(backup.Text) is { } backupValues
            ? backupValues
            : new Dictionary<string, int>(StringComparer.Ordinal);
    }

    private void PersistLocked(Dictionary<string, int> values, bool leaseHeld, string? leaseError)
    {
        if (_readOnly)
        {
            LastError = "The portable folder is read-only; counters are kept in memory.";
            return;
        }

        if (!leaseHeld)
        {
            // The shared document belongs to the lease holder. Allocating in memory is safe (the
            // file itself is created with CreateNew), but writing here would race the owner.
            LastError = (leaseError ?? "The counter lease could not be acquired.") +
                        " The increment was kept in memory and no counter document was written.";
            return;
        }

        if (_needsPreservation)
        {
            // The damaged generation is copied aside before the first write, under the lease.
            _needsPreservation = false;
            var preserved = PreserveCorrupt();
            if (preserved is not null)
            {
                LoadDetail = "counters.json is damaged; the damaged file was kept as " + Path.GetFileName(preserved) + ".";
            }
            else if (!File.Exists(_path))
            {
                // The damaged document disappeared before it could be copied aside; there is no
                // evidence left to overwrite, so the next generation can be written.
                LoadDetail = "counters.json is damaged; it disappeared before it could be copied aside and a new document will be written.";
            }
            else
            {
                _preservationFailed = true;
                LoadDetail = "counters.json is damaged and its bytes could not be copied aside; no counter document will be overwritten until the file is resolved.";
            }
        }

        if (_preservationFailed)
        {
            LastError = LoadDetail ?? "The damaged counter document could not be preserved; it was not overwritten.";
            return;
        }

        var canWrite = LoadState is CounterLoadState.Missing or CounterLoadState.Readable
            or CounterLoadState.RecoveredFromBackup or CounterLoadState.DamagedPrimary;
        if (!canWrite && LoadState == CounterLoadState.UnreadablePrimary)
        {
            // Access may have been restored inside this process lifetime. Re-read the primary now;
            // a valid document is adopted (max per key) instead of refusing forever.
            var retry = TryReadState(_path);
            if (retry.State == CounterFileState.Readable && retry.Text is not null &&
                TryParse(retry.Text) is { } recovered)
            {
                foreach (var pair in recovered)
                {
                    values[pair.Key] = values.TryGetValue(pair.Key, out var mine)
                        ? Math.Max(mine, pair.Value)
                        : pair.Value;
                }

                _lastDiskTextHash = HashText(retry.Text);
                LoadState = CounterLoadState.Readable;
                LoadDetail = null;
                canWrite = true;
            }
        }

        if (!canWrite)
        {
            LastError = LoadDetail ?? "The counter document cannot be trusted right now; the increment was kept in memory.";
            return;
        }

        // External change detection: a document written by another process is adopted (max per
        // key) instead of being overwritten; an unreadable or malformed one refuses the write.
        var current = TryReadState(_path);
        if (current.State == CounterFileState.Readable && current.Text is not null)
        {
            var currentHash = HashText(current.Text);
            if (_lastDiskTextHash is null || !string.Equals(currentHash, _lastDiskTextHash, StringComparison.Ordinal))
            {
                var external = TryParse(current.Text);
                if (external is null)
                {
                    LastError = "counters.json was changed by another process into a damaged document; refusing to overwrite it.";
                    return;
                }

                foreach (var pair in external)
                {
                    values[pair.Key] = values.TryGetValue(pair.Key, out var mine)
                        ? Math.Max(mine, pair.Value)
                        : pair.Value;
                }

                _lastDiskTextHash = currentHash;
            }
        }
        else if (current.State != CounterFileState.Missing)
        {
            LastError = "counters.json cannot be read right now; refusing to overwrite it.";
            return;
        }

        try
        {
            var text = JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.WriteAllText(_path, text, keepBackup: !_suppressBackupOnce);
            _lastDiskTextHash = HashText(text);
            _suppressBackupOnce = false;
            if (LoadState == CounterLoadState.Missing) LoadState = CounterLoadState.Readable;
            LastError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The in-memory value stays allocated; the next successful write persists it.
            LastError = ex.Message;
        }
    }

    /// <summary>Keeps day-scoped counters for the last 14 days only.</summary>
    private static void Prune(Dictionary<string, int> values)
    {
        var cutoff = DateTime.Today.AddDays(-14);
        foreach (var key in values.Keys.Where(k => k.StartsWith("day:", StringComparison.Ordinal)).ToList())
        {
            if (DateTime.TryParseExact(key[4..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff)
                values.Remove(key);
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

            var target = NextFreeCorruptName();
            if (File.Exists(target) || Directory.Exists(target)) return null;
            File.Copy(_path, target, overwrite: false);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The witness name preservation would use, computed without writing anything.</summary>
    private string NextFreeCorruptName()
    {
        var target = _path + ".corrupt";
        for (var n = 1; n <= 1000 && (File.Exists(target) || Directory.Exists(target)); n++)
        {
            target = _path + ".corrupt-" + n;
        }

        return target;
    }

    private static Dictionary<string, int>? TryParse(string text)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, int>>(text);
            if (parsed is null) return null;
            var copy = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in parsed)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                copy[pair.Key] = Math.Max(1, pair.Value);
            }

            return copy;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private enum CounterFileState
    {
        Missing,
        Readable,
        AccessDenied,
        SharingViolation,
        IoError,
    }

    private readonly record struct FileReadResult(CounterFileState State, string? Text);

    private static FileReadResult TryReadState(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return new FileReadResult(CounterFileState.Readable, reader.ReadToEnd());
            }
            catch (FileNotFoundException)
            {
                return new FileReadResult(CounterFileState.Missing, null);
            }
            catch (DirectoryNotFoundException)
            {
                return new FileReadResult(CounterFileState.Missing, null);
            }
            catch (UnauthorizedAccessException)
            {
                return new FileReadResult(CounterFileState.AccessDenied, null);
            }
            catch (IOException ex)
            {
                var code = ex.HResult & 0xFFFF;
                var sharing = code is 32 or 33;
                if (!sharing || attempt == 2)
                {
                    return new FileReadResult(sharing ? CounterFileState.SharingViolation : CounterFileState.IoError, null);
                }

                Thread.Sleep(50);
            }
        }

        return new FileReadResult(CounterFileState.IoError, null);
    }

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

public sealed class InMemoryCounterStore : ICounterStore
{
    private readonly Dictionary<string, int> _values = new();
    public int Next(string key)
    {
        lock (_values)
        {
            var n = _values.TryGetValue(key, out var v) ? v : 1;
            if (n >= int.MaxValue) throw new CounterExhaustedException(key);
            _values[key] = n + 1;
            return n;
        }
    }
    public int Peek(string key)
    {
        lock (_values) return _values.TryGetValue(key, out var v) ? v : 1;
    }
}
