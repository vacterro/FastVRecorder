using System.Text.Json;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.Recovery;

/// <summary>One recording segment known to the portable folder journal.</summary>
public sealed class JournalEntry
{
    public required string PartPath { get; set; }

    public string? MetaPath { get; set; }

    /// <summary>The desired or actually committed final path, depending on <see cref="State"/>.</summary>
    public string? FinalPath { get; set; }

    public DateTime StartedUtc { get; set; }

    public string Format { get; set; } = "WAV";

    /// <summary>
    /// Durable transaction state:
    /// <c>recording</c> (the part is still being written), <c>committing</c> (a final path has been
    /// reserved and the part is being renamed), <c>published</c> (audio exists at
    /// <see cref="FinalPath"/> and the index has not been reconciled yet).
    /// </summary>
    public string State { get; set; } = JournalStates.Recording;

    public double? DurationSeconds { get; set; }

    public long? SizeBytes { get; set; }

    public JournalEntry Clone() => new()
    {
        PartPath = PartPath,
        MetaPath = MetaPath,
        FinalPath = FinalPath,
        StartedUtc = StartedUtc,
        Format = Format,
        State = State,
        DurationSeconds = DurationSeconds,
        SizeBytes = SizeBytes,
    };
}

public static class JournalStates
{
    public const string Recording = "recording";
    public const string Committing = "committing";
    public const string Published = "published";
}

/// <summary>
/// config/active-recordings.json: lets the next process find partial recordings even when the
/// configured recording folder is on a temporarily unavailable drive. Write failures are
/// observable: a caller must not retire recovery information it could not persist.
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
    private readonly List<JournalEntry> _entries;

    public RecordingJournal(string path) : this(path, readOnly: false) { }

    public RecordingJournal(string path, bool readOnly)
    {
        _path = path;
        _readOnly = readOnly;
        _entries = Load(out var loadError, out var loadState);
        LoadError = loadError;
        LoadState = loadState;
    }

    public string? LastError { get; private set; }

    /// <summary>Read state of the journal document at construction.</summary>
    public JournalFileState LoadState { get; } = JournalFileState.Missing;

    /// <summary>Non-null when the journal existed but could not be read.</summary>
    public string? LoadError { get; }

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
            _entries.RemoveAll(e => SamePath(e.PartPath, entry.PartPath));
            _entries.Add(entry.Clone());
            return SaveLocked();
        }
    }

    /// <summary>Replaces the journal entry for <paramref name="partPath"/> and persists the change.</summary>
    public bool Update(string partPath, Action<JournalEntry> mutate)
    {
        lock (_lock)
        {
            var entry = _entries.FirstOrDefault(e => SamePath(e.PartPath, partPath));
            if (entry is null) return false;
            mutate(entry);
            return SaveLocked();
        }
    }

    public bool Remove(string partPath)
    {
        lock (_lock)
        {
            if (_entries.RemoveAll(e => SamePath(e.PartPath, partPath)) > 0)
            {
                return SaveLocked();
            }

            return true;
        }
    }

    /// <summary>Journal entries may be stored absolute or relative; aliases are the same file.</summary>
    private static bool SamePath(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private List<JournalEntry> Load(out string? error, out JournalFileState state)
    {
        error = null;
        state = JournalFileState.Missing;
        var problems = new List<string>();
        foreach (var candidate in new[] { _path, _path + ".bak" })
        {
            var read = TryRead(candidate);
            if (read.State == JournalFileState.Missing) continue;
            if (read.State != JournalFileState.Readable || read.Text is null)
            {
                state = read.State;
                problems.Add($"{candidate}: {read.State}");
                continue;
            }

            try
            {
                var entries = JsonSerializer.Deserialize<List<JournalEntry?>>(read.Text, Json);
                if (entries is not null)
                {
                    state = JournalFileState.Readable;
                    return entries
                        .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.PartPath))
                        .Select(e => e!)
                        .ToList();
                }

                state = JournalFileState.Malformed;
                problems.Add(candidate + ": malformed");
            }
            catch (JsonException)
            {
                state = JournalFileState.Malformed;
                problems.Add(candidate + ": malformed");
            }
        }

        if (problems.Count > 0) error = string.Join("; ", problems);
        return new List<JournalEntry>();
    }

    private sealed record JournalRead(JournalFileState State, string? Text);

    private static JournalRead TryRead(string path)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return new JournalRead(JournalFileState.Readable, reader.ReadToEnd());
        }
        catch (FileNotFoundException)
        {
            return new JournalRead(JournalFileState.Missing, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new JournalRead(JournalFileState.Missing, null);
        }
        catch (UnauthorizedAccessException)
        {
            return new JournalRead(JournalFileState.AccessDenied, null);
        }
        catch (IOException ex)
        {
            var code = ex.HResult & 0xFFFF;
            return new JournalRead(code is 32 or 33 ? JournalFileState.SharingViolation : JournalFileState.IoError, null);
        }
    }

    private bool SaveLocked()
    {
        if (_readOnly)
        {
            LastError = "The portable folder is read-only; the recording journal is kept in memory and is not saved.";
            return false;
        }

        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_entries, Json));
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The journal is an optimization; recovery also scans the recording folder. Callers
            // still get false so they do not claim durable recovery information was retired.
            LastError = ex.Message;
            return false;
        }
    }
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
