using System.Text.Json;
using FastVRecorder.Core.Files;

namespace FastVRecorder.Infrastructure.Recovery;

/// <summary>
/// Persists the recovery scan position so a recording tree with more candidates than one bounded
/// pass can process does not endlessly revisit its first batch. The cursor is a lexicographic
/// path watermark; a run only retries items at or before it when an earlier item was inconclusive.
/// </summary>
internal sealed class RecoveryScanCursor
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;

    private RecoveryScanCursor(string path, string? after)
    {
        _path = path;
        After = after;
    }

    public string? After { get; private set; }

    public static RecoveryScanCursor Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new RecoveryScanCursor(string.Empty, null);
        var text = AtomicFile.TryReadAllText(path);
        if (text is null) return new RecoveryScanCursor(path, null);
        try
        {
            using var document = JsonDocument.Parse(text);
            var after = document.RootElement.TryGetProperty("after", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            return new RecoveryScanCursor(path, string.IsNullOrWhiteSpace(after) ? null : after);
        }
        catch (JsonException)
        {
            return new RecoveryScanCursor(path, null);
        }
    }

    public void Save(string? after)
    {
        if (string.IsNullOrWhiteSpace(_path)) return;
        After = after;
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(new { after }, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cursor is an optimization; a read-only config folder must not fail recovery.
        }
    }
}
