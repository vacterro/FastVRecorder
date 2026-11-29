using System.Text;

namespace FastVRecorder.Core.Files;

/// <summary>Crash-safe whole-file replacement: write temp, flush to disk, atomic replace with backup.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content, bool keepBackup = true)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(content);
        FileIdentity? scratchIdentity = null;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                scratchIdentity = OwnedFile.TryGetIdentity(fs.SafeFileHandle);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
        }
        catch
        {
            TryDeleteScratch(tmp, scratchIdentity);
            throw;
        }
        try
        {
            if (File.Exists(path))
            {
                if (keepBackup)
                {
                    File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, path, overwrite: true);
                }
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        finally
        {
            // Only the exact object this call created is removed; a replacement at the temporary
            // name keeps its bytes, and an identity that was never captured is left in place.
            TryDeleteScratch(tmp, scratchIdentity);
        }
    }

    private static void TryDeleteScratch(string path, FileIdentity? identity)
    {
        if (identity is null) return;
        try
        {
            using var owned = OwnedFile.TryOpen(path, identity);
            owned?.TryDelete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Best effort: an unremoved GUID-named scratch file is identifiable, while a
            // pathname delete could destroy somebody else's replacement.
        }
    }

    public static string? TryReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
