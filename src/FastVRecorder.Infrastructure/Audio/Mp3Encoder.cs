using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.Recovery;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace FastVRecorder.Infrastructure.Audio;

/// <summary>
/// MP3 output through Windows Media Foundation (present on desktop Windows, no external codec).
/// The recorder always produces a recoverable WAV first; MP3 is encoded after the stop.
/// </summary>
public static class Mp3Encoder
{
    private static readonly object ProbeLock = new();
    private static bool? _available;

    public static bool IsAvailable
    {
        get
        {
            lock (ProbeLock)
            {
                _available ??= Probe();
                return _available.Value;
            }
        }
    }

    private static bool Probe()
    {
        var wav = Path.Combine(Path.GetTempPath(), $"fvr-mf-probe-{Environment.ProcessId}-{Guid.NewGuid():N}.wav");
        var mp3 = Path.ChangeExtension(wav, ".mp3");
        try
        {
            MediaFoundationApi.Startup();
            var format = TargetFormat.Standard;
            using (var writer = WavStreamWriter.CreateNew(wav, format))
            {
                var silence = new byte[format.BlockAlign * format.SampleRate / 10];
                writer.Write(silence);
                writer.Complete();
            }

            using (var reader = new WaveFileReader(wav))
            {
                MediaFoundationEncoder.EncodeToMp3(reader, mp3, 96_000);
            }

            return new FileInfo(mp3).Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            TryDelete(wav);
            TryDelete(mp3);
        }
    }

    /// <summary>
    /// Encodes a finished WAV through an owned temporary file, validates that the result is
    /// decodable and its duration is plausible, then publishes it without overwriting. The source
    /// WAV is never touched here; the caller keeps it until it has committed the result.
    /// </summary>
    public static bool TryEncode(string wavPath, string mp3Path, int bitrateKbps, ILog log, out string? error) =>
        TryEncode(wavPath, mp3Path, bitrateKbps, log, out _, out error);

    /// <summary>
    /// Same as <see cref="TryEncode(string, string, int, ILog, out string?)"/> but also reports the
    /// exact SHA-256 of the encoded bytes, established while the file is still encoder-owned.
    /// </summary>
    public static bool TryEncode(
        string wavPath,
        string mp3Path,
        int bitrateKbps,
        ILog log,
        out string? encodedSha256,
        out string? error)
    {
        encodedSha256 = null;
        if (!TryEncodeToTemporary(wavPath, mp3Path, bitrateKbps, log, out var temporary, out encodedSha256, out error))
        {
            return false;
        }

        try
        {
            return TryPublishTemporary(temporary!, mp3Path, encodedSha256, out error);
        }
        finally
        {
            TryDelete(temporary!);
        }
    }

    /// <summary>
    /// Encodes into an encoder-owned temporary file and returns its SHA-256 before any rename.
    /// The caller must persist that identity durably and then call
    /// <see cref="TryPublishTemporary"/>; cleanup of <paramref name="temporaryPath"/> is the
    /// caller's responsibility on every failure path.
    /// </summary>
    public static bool TryEncodeToTemporary(
        string wavPath,
        string destinationHint,
        int bitrateKbps,
        ILog log,
        out string? temporaryPath,
        out string? encodedSha256,
        out string? error) =>
        TryEncodeToTemporary(wavPath, destinationHint, bitrateKbps, log,
            out temporaryPath, out encodedSha256, out _, out error);

    /// <summary>
    /// Same as <see cref="TryEncodeToTemporary(string, string, int, ILog, out string?, out string?, out string?)"/>
    /// and also reports the identity of the scratch object it created, so a failed encode can be
    /// cleaned up by handle even when no content hash was ever established.
    /// </summary>
    public static bool TryEncodeToTemporary(
        string wavPath,
        string destinationHint,
        int bitrateKbps,
        ILog log,
        out string? temporaryPath,
        out string? encodedSha256,
        out FileIdentity? temporaryIdentity,
        out string? error)
    {
        temporaryPath = destinationHint + ".tmp-" + Guid.NewGuid().ToString("N") + ".mp3";
        encodedSha256 = null;
        temporaryIdentity = null;
        error = null;
        try
        {
            MediaFoundationApi.Startup();
            using var source = new WaveFileReader(wavPath);
            MediaFoundationEncoder.EncodeToMp3(source, temporaryPath, Math.Clamp(bitrateKbps, 32, 320) * 1000);

            var info = new FileInfo(temporaryPath);
            if (!info.Exists || info.Length < 512)
            {
                error = "The MP3 encoder produced no usable data.";
                return false;
            }

            using (var check = new MediaFoundationReader(temporaryPath))
            {
                if (check.TotalTime <= TimeSpan.Zero)
                {
                    error = "The MP3 output has no decodable duration.";
                    return false;
                }

                var sourceDuration = source.TotalTime;
                var tolerance = TimeSpan.FromSeconds(Math.Max(2.0, sourceDuration.TotalSeconds * 0.1));
                if (Math.Abs((check.TotalTime - sourceDuration).TotalSeconds) > tolerance.TotalSeconds)
                {
                    error = $"The MP3 duration {check.TotalTime} is not plausible for a {sourceDuration} source.";
                    return false;
                }
            }

            encodedSha256 = AudioIdentity.TryFileSha256(temporaryPath);
            if (encodedSha256 is null)
            {
                error = "The encoded MP3 bytes could not be read back for identity verification.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            log.Error($"MP3 encoding failed for {Path.GetFileName(wavPath)}", ex);
            error = ex.Message;
            return false;
        }
        finally
        {
            temporaryIdentity = TryReadIdentity(temporaryPath);
        }
    }

    /// <summary>Identity of the scratch object, or null when it does not exist / cannot be opened.</summary>
    private static FileIdentity? TryReadIdentity(string path)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            return OwnedFile.TryGetIdentity(stream.SafeFileHandle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves a verified encoder-owned temporary file to its final destination without overwriting,
    /// then revalidates the final bytes against the expected identity. A mismatch keeps the file
    /// (receipts already name it) and reports failure instead of claiming the conversion.
    /// </summary>
    public static bool TryPublishTemporary(string temporaryPath, string mp3Path, string? expectedSha256, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            error = "The encoded MP3 identity is missing; refusing to publish unbound bytes.";
            return false;
        }

        if (File.Exists(mp3Path))
        {
            error = "The MP3 destination already exists; refusing to overwrite it.";
            return false;
        }

        if (!string.Equals(AudioIdentity.TryFileSha256(temporaryPath), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            error = "The encoder-owned temporary file no longer matches its recorded identity; refusing to publish it.";
            return false;
        }

        File.Move(temporaryPath, mp3Path, overwrite: false);
        if (!AudioIdentity.MatchesFile(mp3Path, expectedSha256))
        {
            error = "The published MP3 does not match its recorded identity; the file was kept for recovery and the WAV is preserved.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Verifies that an existing file is a decodable MP3 whose duration is plausible for the
    /// recorded source. Recovery must never adopt a positive-length file merely because it exists.
    /// </summary>
    public static bool TryVerifyMp3(string mp3Path, TimeSpan? expectedDuration, out TimeSpan duration, out string? error)
    {
        duration = TimeSpan.Zero;
        error = null;
        try
        {
            var info = new FileInfo(mp3Path);
            if (!info.Exists || info.Length < 512)
            {
                error = "The MP3 file is missing or too small to be a real recording.";
                return false;
            }

            MediaFoundationApi.Startup();
            using var reader = new MediaFoundationReader(mp3Path);
            duration = reader.TotalTime;
            if (duration <= TimeSpan.Zero)
            {
                error = "The MP3 has no decodable duration.";
                return false;
            }

            if (expectedDuration is { } expected && expected > TimeSpan.Zero)
            {
                var tolerance = TimeSpan.FromSeconds(Math.Max(2.0, expected.TotalSeconds * 0.1));
                if (Math.Abs((duration - expected).TotalSeconds) > tolerance.TotalSeconds)
                {
                    error = $"The MP3 duration {duration} is not plausible for the recorded {expected} source.";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or NotSupportedException)
        {
            error = "The MP3 cannot be decoded: " + ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            // Media Foundation unavailable or refused: the file cannot be claimed as verified.
            error = "MP3 verification is unavailable: " + ex.Message;
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // probe cleanup only
        }
    }
}
