using System.Security.Cryptography;
using System.Text;

namespace FastVRecorder.Core.Files;

/// <summary>Mechanical read state of one small JSON document the app owns.</summary>
public enum DocumentReadState
{
    Missing,
    Readable,
    AccessDenied,
    SharingViolation,
    IoError,
}

public readonly record struct DocumentRead(DocumentReadState State, string? Text);

/// <summary>
/// Shared primitives for the app's small JSON documents (history, counters, recovery journal):
/// a sharing-tolerant read that distinguishes missing from unreadable, and a stable text hash
/// used as the document generation.
/// </summary>
public static class DocumentFile
{
    public static DocumentRead TryRead(string path, int attempts = 3, int sharingRetryDelayMs = 50)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return new DocumentRead(DocumentReadState.Readable, reader.ReadToEnd());
            }
            catch (FileNotFoundException)
            {
                return new DocumentRead(DocumentReadState.Missing, null);
            }
            catch (DirectoryNotFoundException)
            {
                return new DocumentRead(DocumentReadState.Missing, null);
            }
            catch (UnauthorizedAccessException)
            {
                return new DocumentRead(DocumentReadState.AccessDenied, null);
            }
            catch (IOException ex)
            {
                var code = ex.HResult & 0xFFFF;
                var sharing = code is 32 or 33;
                if (!sharing || attempt == attempts - 1)
                {
                    return new DocumentRead(sharing ? DocumentReadState.SharingViolation : DocumentReadState.IoError, null);
                }

                Thread.Sleep(sharingRetryDelayMs);
            }
        }

        return new DocumentRead(DocumentReadState.IoError, null);
    }

    public static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
