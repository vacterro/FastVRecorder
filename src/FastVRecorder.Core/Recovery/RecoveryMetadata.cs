using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Core.Recovery;

/// <summary>
/// Sidecar for a recording transaction, stored beside the audio and independently of the central
/// config documents. It starts as the `.wav.part` metadata and then becomes the durable receipt
/// for the committed recording, so a completed WAV/MP3 stays discoverable even when both the
/// History index and the central recording journal are unavailable.
/// </summary>
public sealed class RecoveryMetadata
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string RecordingId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Monotonic transaction revision. Every durable state transition increments it, so two
    /// receipts for the same transaction can be ordered without trusting wall-clock timestamps.
    /// </summary>
    public long Revision { get; set; }

    public string BaseName { get; set; } = string.Empty;

    /// <summary>Final path originally reserved for the finished recording (MP3 path for MP3 output).</summary>
    public string IntendedOutputPath { get; set; } = string.Empty;

    public string PartPath { get; set; } = string.Empty;

    /// <summary>Target sample encoding, e.g. <c>Pcm16</c>.</summary>
    public string Format { get; set; } = "WavPcm16";

    /// <summary>Committed audio format: <c>WAV</c> or <c>MP3</c>.</summary>
    public string OutputFormat { get; set; } = "WAV";

    /// <summary>
    /// Durable transaction state: <c>recording</c>, <c>committing</c> (exact final path
    /// reserved), <c>encoding</c> (exact MP3 destination reserved) or <c>published</c>
    /// (verified audio exists at <see cref="FinalPath"/>).
    /// </summary>
    public string State { get; set; } = JournalStates.Recording;

    /// <summary>The exact committed/intermediate audio path. Never inferred from a sibling name.</summary>
    public string? FinalPath { get; set; }

    /// <summary>For an MP3 transaction: the intermediate WAV that must survive until the MP3 is durable.</summary>
    public string? IntermediatePath { get; set; }

    public double? DurationSeconds { get; set; }

    public long? SizeBytes { get; set; }

    public DateTime? CommittedAtUtc { get; set; }

    public int SampleRate { get; set; } = 48000;

    public int Channels { get; set; } = 1;

    public int BitsPerSample { get; set; } = 16;

    public int BlockAlign { get; set; } = 2;

    public int ByteRate { get; set; } = 96000;

    public int SegmentIndex { get; set; }

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string AppVersion { get; set; } = "1.0.0";

    public DateTime? RecoveredAtUtc { get; set; }

    public string? RecoveredPath { get; set; }

    /// <summary>Length of the partial file at recovery time; markers are advisory only.</summary>
    public long? SourceLength { get; set; }

    /// <summary>SHA-256 of the recovered PCM payload, binding the output to this recording.</summary>
    public string? SourceDataSha256 { get; set; }

    /// <summary>
    /// SHA-256 of the PCM payload this transaction produced. Persisted before publication and
    /// rechecked before any destructive cleanup, so a same-length replacement WAV is detected.
    /// </summary>
    public string? SourceWavSha256 { get; set; }

    /// <summary>
    /// SHA-256 of the encoder-owned MP3 bytes, recorded before the temporary file is renamed into
    /// its final destination. Recovery deletes the intermediate WAV only after this exact
    /// identity is revalidated on the final file.
    /// </summary>
    public string? EncodedSha256 { get; set; }

    public string? RecoveryError { get; set; }
}

/// <summary>What the bytes at a receipt pathname actually are. Never inferred from the name.</summary>
public enum ReceiptOwnership
{
    /// <summary>No filesystem object carries the name.</summary>
    Missing,

    /// <summary>An app-created receipt, and the same transaction when one was expected.</summary>
    Owned,

    /// <summary>A valid app receipt for a different recording transaction.</summary>
    Conflicting,

    /// <summary>Some other document, damaged bytes or a shape this application never wrote.</summary>
    Malformed,

    /// <summary>The object exists but cannot be read right now (locked, denied, I/O).</summary>
    Unreadable,

    /// <summary>A reparse point, a directory or a multiply-linked file: never modified.</summary>
    Blocked,
}

/// <summary>Result of inspecting one receipt pathname without mutating it.</summary>
public readonly record struct ReceiptProbe(ReceiptOwnership Ownership, RecoveryMetadata? Metadata, string? Error)
{
    public bool IsMissing => Ownership == ReceiptOwnership.Missing;

    public bool IsOwned => Ownership == ReceiptOwnership.Owned;
}

/// <summary>
/// Reads and writes the beside-the-audio transaction sidecar under an explicit ownership
/// contract:
///
/// 1. A receipt name is reserved while the recording name is reserved, so initial creation never
///    lands on an unrelated document and never replaces one.
/// 2. An existing pathname is only ever updated when it holds a valid app receipt for the same
///    transaction (same <c>RecordingId</c> and <c>PartPath</c>). Anything else - a foreign
///    document, damaged bytes, another transaction's receipt, a link - is preserved and reported.
/// 3. Every update is written through the handle whose bytes were classified, so a replacement
///    between classification and mutation is neither truncated nor overwritten. The handle binds
///    the file object, not its bytes against a peer that opened it with write sharing: no
///    cross-process serialization of concurrent receipt writes is claimed.
/// 4. The previous generation is written to <c>.bak</c> first, and recovery reads that generation
///    when the primary is damaged.
/// </summary>
public static class RecoverySidecar
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Deterministic test seam: invoked after an existing receipt was classified as owned and
    /// before the destination is reopened for mutation. A test uses it to prove that a replacement
    /// appearing in that window is preserved instead of inheriting the earlier classification.
    /// Thread-local on purpose: test classes run in parallel, so a process-wide hook would let one
    /// test's mutation land in another test's receipt.
    /// </summary>
    [ThreadStatic]
    private static Action<string>? _beforeMutationHook;

    public static Action<string>? BeforeMutationHook
    {
        get => _beforeMutationHook;
        set => _beforeMutationHook = value;
    }

    /// <summary>Legacy shape: unclassified read. Prefer <see cref="Probe"/> for ownership decisions.</summary>
    public static RecoveryMetadata? TryRead(string path, out string? error)
    {
        var probe = Probe(path, expected: null);
        error = probe.Error;
        return probe.Metadata;
    }

    /// <summary>
    /// Reads the newest valid generation of a receipt: the primary when it is a valid app receipt,
    /// otherwise the backup. Two readable generations are ordered by <see cref="RecoveryMetadata.Revision"/>.
    /// </summary>
    public static RecoveryMetadata? TryReadLatest(string path, out string? error, out bool fromBackup)
    {
        fromBackup = false;
        var primary = Probe(path, expected: null);
        var backup = Probe(path + ".bak", expected: null);
        var primaryValid = primary.Ownership == ReceiptOwnership.Owned && primary.Metadata is not null;
        var backupValid = backup.Ownership == ReceiptOwnership.Owned && backup.Metadata is not null;

        if (primaryValid && backupValid)
        {
            if (backup.Metadata!.Revision > primary.Metadata!.Revision)
            {
                fromBackup = true;
                error = null;
                return backup.Metadata;
            }

            error = null;
            return primary.Metadata;
        }

        if (primaryValid)
        {
            error = null;
            return primary.Metadata;
        }

        if (backupValid)
        {
            fromBackup = true;
            error = "The receipt was recovered from its previous generation: " + Describe(primary);
            return backup.Metadata;
        }

        error = Describe(primary);
        return null;
    }

    /// <summary>
    /// Classifies the bytes at <paramref name="path"/>. When <paramref name="expected"/> is supplied,
    /// a valid receipt for a different transaction is reported as <see cref="ReceiptOwnership.Conflicting"/>.
    /// </summary>
    public static ReceiptProbe Probe(string path, RecoveryMetadata? expected)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ReceiptProbe(ReceiptOwnership.Malformed, null, "No receipt path was supplied.");
        }

        using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.Read, out var openError);
        if (file is null)
        {
            if (GuardedFile.IsMissing(path)) return new ReceiptProbe(ReceiptOwnership.Missing, null, null);
            var blocked = openError is not null &&
                          (openError.Contains("reparse", StringComparison.OrdinalIgnoreCase) ||
                           openError.Contains("hard link", StringComparison.OrdinalIgnoreCase) ||
                           openError.Contains("directory", StringComparison.OrdinalIgnoreCase));
            return new ReceiptProbe(blocked ? ReceiptOwnership.Blocked : ReceiptOwnership.Unreadable, null, openError);
        }

        var text = ReadText(file.Stream);
        if (text is null)
        {
            return new ReceiptProbe(ReceiptOwnership.Malformed, null, "The recovery sidecar is not valid UTF-8 text.");
        }

        var metadata = Parse(text, out var parseError);
        if (metadata is null)
        {
            return new ReceiptProbe(ReceiptOwnership.Malformed, null, parseError);
        }

        if (!IsAppReceipt(metadata))
        {
            return new ReceiptProbe(ReceiptOwnership.Malformed, metadata,
                "The document is not an app-created recording receipt.");
        }

        if (expected is not null && !BelongsToSameTransaction(metadata, expected))
        {
            return new ReceiptProbe(ReceiptOwnership.Conflicting, metadata,
                "The receipt belongs to a different recording transaction (" +
                (string.IsNullOrWhiteSpace(metadata.RecordingId) ? "no recording id" : metadata.RecordingId) +
                "); it was preserved.");
        }

        return new ReceiptProbe(ReceiptOwnership.Owned, metadata, null);
    }

    /// <summary>
    /// Creates the receipt when the name is free, or rewrites it when it already holds this exact
    /// transaction's receipt. Never replaces an unrelated document, another transaction's receipt,
    /// a reparse point or a multiply-linked file.
    /// </summary>
    public static bool TryWrite(string path, RecoveryMetadata metadata, out string? error) =>
        TryWrite(path, metadata, out error, out _);

    /// <summary>
    /// Same contract as <see cref="TryWrite(string, RecoveryMetadata, out string?)"/>, and also
    /// reports when the previous generation could not be kept in the backup slot even though the
    /// primary update succeeded. A null <paramref name="warning"/> means the update was fully
    /// crash-safe; a non-null warning is durability information, never a reason to retry blindly.
    /// </summary>
    public static bool TryWrite(string path, RecoveryMetadata metadata, out string? error, out string? warning)
    {
        error = null;
        warning = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No receipt path was supplied.";
            return false;
        }

        var bytes = Serialize(metadata);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var probe = Probe(path, metadata);
            switch (probe.Ownership)
            {
                case ReceiptOwnership.Missing:
                {
                    using var created = GuardedFile.TryCreateNew(path, out var createError);
                    if (created is null)
                    {
                        // Lost a race for the name: re-classify instead of writing blind.
                        if (attempt < 2) continue;
                        error = createError;
                        return false;
                    }

                    return WriteThrough(created, bytes, out error);
                }

                case ReceiptOwnership.Owned:
                {
                    BeforeMutationHook?.Invoke(path);
                    using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.ReadWrite, out var openError);
                    if (file is null)
                    {
                        error = openError;
                        return false;
                    }

                    // Re-classify the bytes behind this handle: the object must still be ours.
                    // The handle binds the object, not its bytes against a peer that shares write
                    // access; cross-process serialization of the write itself is not claimed.
                    var current = ReadText(file.Stream);
                    var currentMetadata = current is null ? null : Parse(current, out _);
                    if (currentMetadata is null || !IsAppReceipt(currentMetadata) ||
                        !BelongsToSameTransaction(currentMetadata, metadata))
                    {
                        error = "The receipt object changed between classification and update; it was preserved.";
                        return false;
                    }

                    // A newer durable generation is the truth; an older submission (a stale caller
                    // object) would roll it back, so it is refused instead of written.
                    if (metadata.Revision < currentMetadata.Revision)
                    {
                        error = "The receipt already holds a newer generation (revision " +
                                currentMetadata.Revision + " > " + metadata.Revision +
                                "); the older update was refused and the receipt preserved.";
                        return false;
                    }

                    WritePreviousGeneration(path, current!, currentMetadata, out warning);
                    return WriteThrough(file, bytes, out error);
                }

                default:
                    error = probe.Error ?? "The receipt path is not owned by this transaction; it was preserved.";
                    return false;
            }
        }

        error = "The receipt path kept changing; it was preserved.";
        return false;
    }

    /// <summary>
    /// Writes the first generation through the stream that already reserved the name exclusively.
    /// The stream belongs to this process and cannot be a foreign document.
    /// </summary>
    public static bool TryWriteReserved(Stream stream, RecoveryMetadata metadata, out string? error)
    {
        error = null;
        try
        {
            var bytes = Serialize(metadata);
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            if (stream is FileStream fs) fs.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Deletes the receipt and its backup only when each pathname is an app receipt for
    /// <paramref name="expected"/> (or, when no transaction is named, any app receipt). A damaged
    /// document, a foreign document and a link are always preserved.
    /// </summary>
    public static bool TryDelete(string path, RecoveryMetadata? expected, out string? error)
    {
        error = null;
        var ok = TryDeleteOne(path, expected, out error);
        var backup = TryDeleteOne(path + ".bak", expected, out var backupError);
        if (ok && !backup)
        {
            error = backupError;
            return false;
        }

        return ok;
    }

    /// <summary>Deletes a receipt when it belongs to the named transaction id and part path.</summary>
    public static bool TryDeleteByTransaction(string path, string? recordingId, string? partPath, out string? error)
    {
        var probe = Probe(path, expected: null);
        if (probe.Ownership == ReceiptOwnership.Missing)
        {
            error = null;
            return true;
        }

        if (probe.Ownership != ReceiptOwnership.Owned || probe.Metadata is null)
        {
            error = probe.Error ?? "The receipt is not an app receipt.";
            return false;
        }

        var matches = string.Equals(probe.Metadata.RecordingId, recordingId, StringComparison.Ordinal) &&
                      SamePath(probe.Metadata.PartPath, partPath);
        if (!matches)
        {
            error = "The receipt belongs to a different transaction; it was preserved.";
            return false;
        }

        return TryDelete(path, probe.Metadata, out error);
    }

    private static bool TryDeleteOne(string path, RecoveryMetadata? expected, out string? error)
    {
        error = null;
        var probe = Probe(path, expected);
        if (probe.Ownership == ReceiptOwnership.Missing) return true;
        if (probe.Ownership != ReceiptOwnership.Owned)
        {
            error = probe.Error ?? "The receipt is not owned by this transaction; it was preserved.";
            return false;
        }

        using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.ReadDelete, out var openError);
        if (file is null)
        {
            error = openError;
            return false;
        }

        var current = ReadText(file.Stream);
        var currentMetadata = current is null ? null : Parse(current, out _);
        if (currentMetadata is null || !IsAppReceipt(currentMetadata) ||
            (expected is not null && !BelongsToSameTransaction(currentMetadata, expected)))
        {
            error = "The receipt object changed before retirement; it was preserved.";
            return false;
        }

        if (!file.TryDelete())
        {
            error = "Handle-bound deletion was refused; the receipt was preserved.";
            return false;
        }

        return true;
    }

    private static bool WriteThrough(GuardedFile file, byte[] bytes, out string? error)
    {
        error = null;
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
            return false;
        }
    }

    /// <summary>
    /// Keeps the generation that is about to be replaced. The backup slot is only written when it
    /// provably belongs to this transaction and holds no newer generation; a foreign, damaged,
    /// unreadable, newer or replaced backup keeps every byte and the failure is reported through
    /// <paramref name="warning"/>. A missing backup is created exclusively.
    /// </summary>
    private static bool WritePreviousGeneration(
        string path,
        string previousText,
        RecoveryMetadata previous,
        out string? warning)
    {
        warning = null;
        var backupPath = path + ".bak";
        var probe = Probe(backupPath, previous);
        switch (probe.Ownership)
        {
            case ReceiptOwnership.Missing:
            {
                using var created = GuardedFile.TryCreateNew(backupPath, out var createError);
                if (created is null)
                {
                    warning = "The previous receipt generation could not be preserved at " + backupPath +
                              " (" + createError + "); the primary was updated without a backup.";
                    return false;
                }

                return WriteTextThrough(created.Stream, previousText, backupPath, out warning);
            }

            case ReceiptOwnership.Owned:
            {
                // Never replace a newer durable generation with an older one: the backup is then
                // the last durable receipt and must not be downgraded.
                if (probe.Metadata is { } held && held.Revision > previous.Revision)
                {
                    warning = "The receipt backup holds a newer generation than the primary (" +
                              held.Revision + " > " + previous.Revision + "); it was preserved and not downgraded.";
                    return false;
                }

                BeforeMutationHook?.Invoke(backupPath);
                using var file = GuardedFile.TryOpenExisting(backupPath, GuardedAccess.ReadWrite, out var openError);
                if (file is null)
                {
                    warning = "The previous receipt generation could not be preserved at " + backupPath +
                              " (" + openError + "); the primary was updated without a backup.";
                    return false;
                }

                // The same classification is repeated on the bytes behind the acquired handle, so
                // a replacement in the classification-to-mutation window is never overwritten.
                var current = ReadText(file.Stream);
                var currentMetadata = current is null ? null : Parse(current, out _);
                if (currentMetadata is null || !IsAppReceipt(currentMetadata) ||
                    !BelongsToSameTransaction(currentMetadata, previous))
                {
                    warning = "The receipt backup changed between classification and update; it was preserved.";
                    return false;
                }

                // The initial probe is not the decision: the backup may have advanced in the same
                // transaction inside the mutation window. Its newer generation is the last durable
                // receipt, so it is kept instead of downgraded. Same-revision divergent bytes are
                // ambiguous and equally preserved; only byte-identical content is a safe rewrite.
                if (currentMetadata.Revision > previous.Revision)
                {
                    warning = "The receipt backup now holds a newer generation than the primary (" +
                              currentMetadata.Revision + " > " + previous.Revision +
                              "); it was preserved and not downgraded.";
                    return false;
                }

                if (currentMetadata.Revision == previous.Revision &&
                    !string.Equals(current, previousText, StringComparison.Ordinal))
                {
                    warning = "The receipt backup holds different bytes at the same revision; it was preserved.";
                    return false;
                }

                return WriteTextThrough(file.Stream, previousText, backupPath, out warning);
            }

            default:
                warning = "The receipt backup is not owned by this transaction and was preserved (" +
                          (probe.Error ?? probe.Ownership.ToString()) +
                          "); the primary was updated without a backup.";
                return false;
        }
    }

    private static bool WriteTextThrough(Stream stream, string text, string path, out string? warning)
    {
        warning = null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            if (stream is FileStream fs) fs.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            warning = "The previous receipt generation could not be written to " + path +
                      " (" + ex.Message + "); the primary was updated without a backup.";
            return false;
        }
    }

    private static string? ReadText(Stream stream)
    {
        try
        {
            if (stream.Length > 4 * 1024 * 1024) return null;
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 4096, leaveOpen: true);
            var text = reader.ReadToEnd();
            stream.Position = 0;
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static RecoveryMetadata? Parse(string text, out string? error)
    {
        error = null;
        try
        {
            var metadata = JsonSerializer.Deserialize<RecoveryMetadata>(text, Json);
            if (metadata is null)
            {
                error = "The recovery sidecar is empty or invalid.";
                return null;
            }

            return metadata;
        }
        catch (JsonException ex)
        {
            error = "The recovery sidecar is malformed: " + ex.Message;
            return null;
        }
        catch (NotSupportedException ex)
        {
            error = "The recovery sidecar is malformed: " + ex.Message;
            return null;
        }
    }

    /// <summary>Shape of a receipt this application wrote; the only shape it may ever rewrite.</summary>
    public static bool IsAppReceipt(RecoveryMetadata metadata) =>
        metadata.SchemaVersion is > 0 and <= RecoveryMetadata.CurrentSchemaVersion &&
        !string.IsNullOrWhiteSpace(metadata.RecordingId) &&
        !string.IsNullOrWhiteSpace(metadata.BaseName) &&
        !string.IsNullOrWhiteSpace(metadata.PartPath);

    /// <summary>True when both documents describe the same recording transaction.</summary>
    public static bool BelongsToSameTransaction(RecoveryMetadata candidate, RecoveryMetadata expected) =>
        IsAppReceipt(candidate) &&
        string.Equals(candidate.RecordingId, expected.RecordingId, StringComparison.Ordinal) &&
        SamePath(candidate.PartPath, expected.PartPath);

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static byte[] Serialize(RecoveryMetadata metadata) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(metadata, Json));

    private static string Describe(ReceiptProbe probe) => probe.Ownership switch
    {
        ReceiptOwnership.Missing => "no receipt exists",
        ReceiptOwnership.Malformed => probe.Error ?? "the receipt is malformed",
        ReceiptOwnership.Conflicting => probe.Error ?? "the receipt belongs to another transaction",
        ReceiptOwnership.Blocked => probe.Error ?? "the receipt is a link or a directory",
        ReceiptOwnership.Unreadable => probe.Error ?? "the receipt is currently unreadable",
        _ => probe.Error ?? "the receipt could not be used",
    };

    /// <summary>True when the metadata is an app-created completed-recording claim worth verifying.</summary>
    public static bool IsCompletedClaim(RecoveryMetadata metadata) =>
        IsAppReceipt(metadata) &&
        !string.Equals(metadata.State, JournalStates.Recording, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(metadata.FinalPath);
}
