using FastVRecorder.Core.History;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// History rename: the index rewrite is one document write that preserves every field, and an
/// intent record makes a crash between the file move and the index save recoverable.
/// </summary>
public sealed class HistoryRenameTransactionTests : TempDirectoryTest
{
    private string HistoryPath => Path.Combine(Root, "config", "history.json");

    private string RenamePath => HistoryPath + ".rename.json";

    private HistoryStore LoadedStore(bool readOnly = false)
    {
        var store = new HistoryStore(HistoryPath, readOnly);
        store.Load();
        return store;
    }

    private HistoryEntry Entry(string path) => new()
    {
        Path = path,
        CreatedLocal = new DateTime(2026, 1, 2, 3, 4, 5),
        DurationSeconds = 12.5,
        SizeBytes = 4000,
        Format = "MP3",
        Recovered = true,
        Pinned = true,
        Note = "keep this note",
    };

    [Fact]
    public void Rename_PreservesEveryFieldAndWritesOnce()
    {
        var oldPath = Path.Combine(Root, "old.wav");
        var newPath = Path.Combine(Root, "new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));

        Assert.True(store.TryRename(oldPath, newPath));

        var entry = Assert.Single(store.Snapshot());
        Assert.Equal(newPath, entry.Path);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), entry.CreatedLocal);
        Assert.Equal(12.5, entry.DurationSeconds);
        Assert.Equal(4000, entry.SizeBytes);
        Assert.Equal("MP3", entry.Format);
        Assert.True(entry.Recovered);
        Assert.True(entry.Pinned);
        Assert.Equal("keep this note", entry.Note);

        var reloaded = LoadedStore();
        var persisted = Assert.Single(reloaded.Snapshot());
        Assert.Equal(newPath, persisted.Path);
        Assert.Equal("keep this note", persisted.Note);
        Assert.True(persisted.Pinned);
        // The old path is not left behind as a second entry.
        Assert.DoesNotContain(reloaded.Snapshot(), e => string.Equals(e.Path, oldPath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rename_OnALockedDocument_ReportsFailureWithoutLosingTheEntry()
    {
        var oldPath = Path.Combine(Root, "locked-old.wav");
        var newPath = Path.Combine(Root, "locked-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));

        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(store.TryRename(oldPath, newPath));
            Assert.False(string.IsNullOrWhiteSpace(store.LastSaveError));
        }

        var entry = Assert.Single(store.Snapshot());
        Assert.Equal(newPath, entry.Path);
        Assert.Equal("keep this note", entry.Note);
        Assert.True(entry.Pinned);

        // Nothing was lost and nothing was written; the document on disk still names the old path.
        var onDisk = Assert.Single(LoadedStore().Snapshot());
        Assert.Equal(oldPath, onDisk.Path);
    }

    [Fact]
    public void RenameJournal_RollsForwardACrashAfterTheFileMove()
    {
        var oldPath = Path.Combine(Root, "crash-old.wav");
        var newPath = Path.Combine(Root, "crash-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));

        Assert.True(HistoryRenameJournal.Begin(RenamePath, oldPath, newPath, out var error), error);
        File.WriteAllBytes(oldPath, new byte[] { 1, 2, 3 });
        File.Move(oldPath, newPath);

        var restarted = LoadedStore();
        Assert.Equal(oldPath, Assert.Single(restarted.Snapshot()).Path);

        var note = HistoryRenameJournal.Recover(RenamePath, restarted);
        Assert.NotNull(note);
        Assert.False(File.Exists(RenamePath));

        var repaired = Assert.Single(restarted.Snapshot());
        Assert.Equal(newPath, repaired.Path);
        Assert.Equal("keep this note", repaired.Note);
        Assert.True(repaired.Pinned);

        // And it is durable now.
        Assert.Equal(newPath, Assert.Single(LoadedStore().Snapshot()).Path);
    }

    [Fact]
    public void RenameJournal_DiscardsTheIntentWhenTheFileNeverMoved()
    {
        var oldPath = Path.Combine(Root, "nomove-old.wav");
        var newPath = Path.Combine(Root, "nomove-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        File.WriteAllBytes(oldPath, new byte[] { 7 });

        Assert.True(HistoryRenameJournal.Begin(RenamePath, oldPath, newPath, out _));
        Assert.Null(HistoryRenameJournal.Recover(RenamePath, store));
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void RenameJournal_KeepsTheIntentWhenBothNamesExist()
    {
        var oldPath = Path.Combine(Root, "both-old.wav");
        var newPath = Path.Combine(Root, "both-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        File.WriteAllBytes(oldPath, new byte[] { 1 });
        File.WriteAllBytes(newPath, new byte[] { 2 });

        Assert.True(HistoryRenameJournal.Begin(RenamePath, oldPath, newPath, out _));
        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.NotNull(note);
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(newPath));
    }

    [Fact]
    public void RenameJournal_LeavesAMalformedRecordAlone()
    {
        var store = LoadedStore();
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        File.WriteAllText(RenamePath, "not a rename record");

        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.False(string.IsNullOrWhiteSpace(note));
        Assert.Equal("not a rename record", File.ReadAllText(RenamePath));
    }
}
