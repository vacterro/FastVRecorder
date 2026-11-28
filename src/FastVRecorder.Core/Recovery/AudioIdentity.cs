using System.Security.Cryptography;

namespace FastVRecorder.Core.Recovery;

/// <summary>
/// Streaming SHA-256 primitives that bind committed audio bytes to a recording transaction.
/// The PCM payload hash is compared across WAV files; the whole-file hash is used for opaque
/// encoder output (MP3), where lossy bytes can never be compared with the source PCM.
/// </summary>
public static class AudioIdentity
{
    /// <summary>
    /// Opens a file as a shared-read guard. While the handle lives, Windows refuses writers and
    /// deleters, so a verified file cannot be swapped between verification and destructive work.
    /// </summary>
    public static FileStream? TryOpenReadGuard(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>SHA-256 of the whole file, or null when it cannot be read.</summary>
    public static string? TryFileSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            return Sha256(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>SHA-256 of the whole file through an already-open stream positioned anywhere.</summary>
    public static string Sha256(Stream stream)
    {
        var position = stream.CanSeek ? stream.Position : 0;
        if (stream.CanSeek) stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        if (stream.CanSeek) stream.Position = position;
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>SHA-256 of exactly <paramref name="dataBytes"/> starting at <paramref name="dataOffset"/>.</summary>
    public static string? TryPcmSha256(string path, long dataOffset, long dataBytes)
    {
        if (dataOffset < 0 || dataBytes <= 0) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (stream.Length - dataOffset < dataBytes) return null;
            stream.Position = dataOffset;
            return PcmSha256(stream, dataBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>SHA-256 of exactly <paramref name="dataBytes"/> from the current stream position.</summary>
    public static string PcmSha256(Stream stream, long dataBytes)
    {
        if (dataBytes <= 0) throw new ArgumentOutOfRangeException(nameof(dataBytes));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        var remaining = dataBytes;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new EndOfStreamException("The audio payload ended before its recorded length.");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static bool MatchesFile(string path, string? expectedSha256) =>
        !string.IsNullOrWhiteSpace(expectedSha256) &&
        string.Equals(TryFileSha256(path), expectedSha256, StringComparison.OrdinalIgnoreCase);

    public static bool MatchesPcm(string path, long dataOffset, long dataBytes, string? expectedSha256) =>
        !string.IsNullOrWhiteSpace(expectedSha256) &&
        string.Equals(TryPcmSha256(path, dataOffset, dataBytes), expectedSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Monotonic per-transaction revision. Legacy receipts without one start at 1.</summary>
    public static long NextRevision(long current) => current < 0 ? 1 : current + 1;
}
