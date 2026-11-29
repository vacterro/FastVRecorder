namespace FastVRecorder.Core.Settings;

using FastVRecorder.Core.Files;

/// <summary>
/// Resolves all application paths relative to the folder that contains the executable
/// (never the process working directory), so the whole folder can be moved.
/// </summary>
public sealed class PortableRoot
{
    public PortableRoot(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public static PortableRoot FromExecutable()
    {
        var exe = Environment.ProcessPath;
        var dir = !string.IsNullOrEmpty(exe) ? Path.GetDirectoryName(exe)! : AppContext.BaseDirectory;
        return new PortableRoot(dir);
    }

    public string Root { get; }
    public string ConfigDir => Path.Combine(Root, "config");
    public string SettingsPath => Path.Combine(ConfigDir, "settings.json");
    public string HistoryPath => Path.Combine(ConfigDir, "history.json");
    public string CountersPath => Path.Combine(ConfigDir, "counters.json");
    public string JournalPath => Path.Combine(ConfigDir, "active-recordings.json");
    public string RecoveryScanCursorPath => Path.Combine(ConfigDir, "recovery-scan.json");
    public string LogPath => Path.Combine(ConfigDir, "logs", "fastvrecorder.log");
    public string MediaDir => Path.Combine(Root, "media");
    public string ThemesDir => Path.Combine(Root, "themes");
    public string LanguagesDir => Path.Combine(Root, "languages");
    public string DefaultRecordingsDir => Path.Combine(Root, "Recordings");

    /// <summary>Absolute recording folder for a stored setting (relative values are portable).</summary>
    public string ResolveRecordingFolder(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return DefaultRecordingsDir;
        var s = stored.Trim();
        return Path.IsPathRooted(s) ? Path.GetFullPath(s) : Path.GetFullPath(Path.Combine(Root, s));
    }

    /// <summary>Stores folders inside the portable root as relative paths, others as absolute.</summary>
    public string ToStoredFolder(string absolute)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absolute));
        if (string.Equals(full, DefaultRecordingsDir, StringComparison.OrdinalIgnoreCase)) return "";
        var rootWithSep = Root + Path.DirectorySeparatorChar;
        if (full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return Path.GetRelativePath(Root, full);
        return full;
    }

    /// <summary>
    /// Checks whether the configuration folder is writable (read-only media etc.) without ever
    /// replacing a file that is already there: the probe is created exclusively under a unique
    /// name, and only the object this call created is removed again.
    /// </summary>
    public bool CanWriteConfig(out string? error)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"The portable folder {Root} is read-only ({ex.Message}). Settings and history cannot be saved; move FastVRecorder to a writable folder.";
            return false;
        }

        // The process id alone is predictable: two instances, or a user file that happens to carry
        // that name, must never collide with the probe.
        var probe = Path.Combine(ConfigDir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        FileIdentity? identity = null;
        try
        {
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None);
            identity = OwnedFile.TryGetIdentity(stream.SafeFileHandle);
            stream.WriteByte(1);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"The portable folder {Root} is read-only ({ex.Message}). Settings and history cannot be saved; move FastVRecorder to a writable folder.";
            return false;
        }

        if (identity is { } probeIdentity)
        {
            // Identity-bound cleanup: a replacement at the probe name keeps its own bytes.
            using var owned = OwnedFile.TryOpen(probe, probeIdentity);
            owned?.TryDelete();
        }

        error = null;
        return true;
    }
}
