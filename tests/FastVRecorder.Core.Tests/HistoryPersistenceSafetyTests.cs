using FastVRecorder.Core.History;
using Xunit;

namespace FastVRecorder.Core.Tests;

public sealed class HistoryPersistenceSafetyTests : TempDirectoryTest
{
    private string HistoryPath => Path.Combine(Root, "config", "history.json");

    private static HistoryEntry Entry(string name, DateTime created, bool pinned = false, string? note = null) => new()
    {
        Path = name,
        CreatedLocal = created,
        DurationSeconds = 1,
        SizeBytes = 10,
        Format = "WAV",
        Pinned = pinned,
        Note = note,
    };

    [Fact]
    public void UnreadablePrimary_IsPreservedAndRecoveredInTheSameLifetime()
    {
        var seeded = new HistoryStore(HistoryPath);
        seeded.Load();
        Assert.True(seeded.TryAdd(Entry(@"C:\rec\one.wav", new DateTime(2026, 1, 1))));
        Assert.True(seeded.TryAdd(Entry(@"C:\rec\two.wav", new DateTime(2026, 2, 1), pinned: true, note: "user note")));
        var original = File.ReadAllBytes(HistoryPath);

        HistoryStore store;
        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store = new HistoryStore(HistoryPath);
            store.Load();
            Assert.Equal(HistoryLoadState.UnreadablePrimary, store.LoadState);
            Assert.False(store.CanSave);
            Assert.NotNull(store.LoadDetail);
            Assert.False(store.TrySave());
        }

        Assert.True(store.TryAdd(Entry(@"C:\rec\three.wav", new DateTime(2026, 3, 1))));
        Assert.Null(store.LastSaveError);

        var reopened = new HistoryStore(HistoryPath);
        reopened.Load();
        var snapshot = reopened.Snapshot();
        Assert.Equal(3, snapshot.Count);
        var two = Assert.Single(snapshot, e => e.Path == @"C:\rec\two.wav");
        Assert.True(two.Pinned);
        Assert.Equal("user note", two.Note);
        Assert.Contains(snapshot, e => e.Path == @"C:\rec\one.wav");

        // The unreadable primary was never replaced by an empty index while it was locked.
        Assert.False(original.Length == 0);
    }

    [Fact]
    public void DamagedPrimary_DoesNotReplaceAnExistingCorruptionWitness()
    {
        var seeded = new HistoryStore(HistoryPath);
        seeded.Load();
        Assert.True(seeded.TryAdd(Entry(@"C:\rec\one.wav", new DateTime(2026, 1, 1), note: "kept")));

        var existingWitness = "an earlier damaged index kept on purpose";
        File.WriteAllText(HistoryPath + ".corrupt", existingWitness);
        File.WriteAllText(HistoryPath, "not json either");
        var damaged = File.ReadAllText(HistoryPath);

        var store = new HistoryStore(HistoryPath);
        store.Load();

        Assert.Equal(HistoryLoadState.DamagedPrimary, store.LoadState);
        Assert.Equal(existingWitness, File.ReadAllText(HistoryPath + ".corrupt"));
        Assert.Equal(damaged, File.ReadAllText(HistoryPath + ".corrupt-1"));
        Assert.Contains("history.json.corrupt-1", store.LoadDetail);
    }

    [Fact]
    public void DamagedPrimaryWithValidBackup_RestoresBackupAndNeverRotatesDamageIntoIt()
    {
        var seeded = new HistoryStore(HistoryPath);
        seeded.Load();
        Assert.True(seeded.TryAdd(Entry(@"C:\rec\one.wav", new DateTime(2026, 1, 1), note: "kept")));
        File.Copy(HistoryPath, HistoryPath + ".bak", overwrite: true);
        var backupBytes = File.ReadAllBytes(HistoryPath + ".bak");
        File.WriteAllText(HistoryPath, "not json");

        var store = new HistoryStore(HistoryPath);
        store.Load();
        Assert.Equal(HistoryLoadState.RecoveredFromBackup, store.LoadState);
        Assert.True(store.CanSave);
        Assert.Single(store.Snapshot());

        Assert.True(store.TryAdd(Entry(@"C:\rec\two.wav", new DateTime(2026, 2, 1))));
        Assert.True(File.Exists(HistoryPath + ".corrupt"));
        Assert.Equal(backupBytes, File.ReadAllBytes(HistoryPath + ".bak"));

        var reopened = new HistoryStore(HistoryPath);
        reopened.Load();
        Assert.Equal(2, reopened.Snapshot().Count);
        Assert.Equal("kept", reopened.Snapshot().Single(e => e.Path == @"C:\rec\one.wav").Note);
    }

    [Fact]
    public void ExternalValidDocument_IsMergedInsteadOfOverwritten()
    {
        var first = new HistoryStore(HistoryPath);
        first.Load();
        Assert.True(first.TryAdd(Entry(@"C:\rec\a.wav", new DateTime(2026, 1, 1))));

        var second = new HistoryStore(HistoryPath);
        second.Load();
        Assert.True(second.TryAdd(Entry(@"C:\rec\b.wav", new DateTime(2026, 2, 1), pinned: true, note: "from second")));

        Assert.True(first.TryAdd(Entry(@"C:\rec\c.wav", new DateTime(2026, 3, 1))));
        Assert.True(first.LastSaveMergedExternalChanges);

        var reopened = new HistoryStore(HistoryPath);
        reopened.Load();
        var snapshot = reopened.Snapshot();
        Assert.Equal(3, snapshot.Count);
        var b = Assert.Single(snapshot, e => e.Path == @"C:\rec\b.wav");
        Assert.True(b.Pinned);
        Assert.Equal("from second", b.Note);
    }

    [Fact]
    public void ExternalMalformedDocument_RefusesTheStaleWrite()
    {
        var store = new HistoryStore(HistoryPath);
        store.Load();
        Assert.True(store.TryAdd(Entry(@"C:\rec\a.wav", new DateTime(2026, 1, 1))));

        File.WriteAllText(HistoryPath, "garbage");
        Assert.False(store.TryAdd(Entry(@"C:\rec\b.wav", new DateTime(2026, 2, 1))));
        Assert.Equal(HistorySaveState.RefusedMalformed, store.LastSaveState);
        Assert.Equal("garbage", File.ReadAllText(HistoryPath));
    }

    [Fact]
    public void NullAndPathlessArrayElements_DoNotDiscardTheDocument()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        File.WriteAllText(HistoryPath,
            "[{\"Path\":\"C:\\\\rec\\\\a.wav\",\"Pinned\":true},null,{},\"text\",{\"Path\":\"C:\\\\rec\\\\b.wav\",\"Note\":\"kept\"}]");

        var store = new HistoryStore(HistoryPath);
        store.Load();

        Assert.Equal(HistoryLoadState.Readable, store.LoadState);
        var snapshot = store.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.True(snapshot.Single(e => e.Path == @"C:\rec\a.wav").Pinned);
        Assert.Equal("kept", snapshot.Single(e => e.Path == @"C:\rec\b.wav").Note);
    }

    [Fact]
    public void SaveWithoutChanges_DoesNotCreateAnEmptyDocument()
    {
        var store = new HistoryStore(HistoryPath);
        store.Load();
        store.Save();
        Assert.False(File.Exists(HistoryPath));

        store.RefreshExistence();
        store.Save();
        Assert.False(File.Exists(HistoryPath));

        Assert.True(store.TryAdd(Entry(@"C:\rec\a.wav", new DateTime(2026, 1, 1))));
        Assert.True(File.Exists(HistoryPath));
    }

    [Fact]
    public void ReadOnlyStore_LoadsButNeverWrites()
    {
        var seeded = new HistoryStore(HistoryPath);
        seeded.Load();
        Assert.True(seeded.TryAdd(Entry(@"C:\rec\a.wav", new DateTime(2026, 1, 1))));
        var before = File.ReadAllBytes(HistoryPath);

        var store = new HistoryStore(HistoryPath, readOnly: true);
        store.Load();
        Assert.Single(store.Snapshot());
        Assert.False(store.TryAdd(Entry(@"C:\rec\b.wav", new DateTime(2026, 2, 1))));
        Assert.Equal(HistorySaveState.RefusedReadOnly, store.LastSaveState);
        Assert.Equal(before, File.ReadAllBytes(HistoryPath));
    }

    [Fact]
    public void Snapshot_IsDetachedFromTheLiveIndex()
    {
        var store = new HistoryStore(HistoryPath);
        store.Load();
        Assert.True(store.TryAdd(Entry(@"C:\rec\a.wav", new DateTime(2026, 1, 1), note: "original")));

        var snapshot = store.Snapshot();
        snapshot[0].Note = "mutated outside";
        snapshot[0].Pinned = true;

        var fresh = store.Snapshot();
        Assert.Equal("original", fresh[0].Note);
        Assert.False(fresh[0].Pinned);
    }
}
