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

/// <summary>
/// Reads and writes the beside-the-audio transaction sidecar. Writes are atomic and never follow
/// a planted reparse point; the result is always reported so callers can keep a verified
/// recording in a discoverable recovery state instead of claiming durable success.
/// </summary>
public static class RecoverySidecar
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static RecoveryMetadata? TryRead(string path, out string? error)
    {
        error = null;
        var text = AtomicFile.TryReadAllText(path);
        if (text is null) return null;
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

    public static bool TryWrite(string path, RecoveryMetadata metadata, out string? error)
    {
        error = null;
        try
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                error = "The recovery sidecar path is a reparse point; refusing to write through it.";
                return false;
            }

            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(metadata, Json));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>True when the metadata is an app-created completed-recording claim worth verifying.</summary>
    public static bool IsCompletedClaim(RecoveryMetadata metadata) =>
        metadata.SchemaVersion is > 0 and <= RecoveryMetadata.CurrentSchemaVersion &&
        !string.IsNullOrWhiteSpace(metadata.RecordingId) &&
        !string.IsNullOrWhiteSpace(metadata.BaseName) &&
        !string.IsNullOrWhiteSpace(metadata.PartPath) &&
        !string.Equals(metadata.State, JournalStates.Recording, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(metadata.FinalPath);
}
