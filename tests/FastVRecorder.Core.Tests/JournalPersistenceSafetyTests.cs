using System.Text.Json;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Core.Tests;

public sealed class JournalPersistenceSafetyTests : TempDirectoryTest
{
    private string JournalPath => Path.Combine(Root, "config", "active-recordings.json");

    private static JournalEntry Entry(string part, string? state = null, string? final = null) => new()
    {
        PartPath = part,
        MetaPath = part + ".recovery.json",
        FinalPath = final,
        StartedUtc = DateTime.UtcNow,
        Format = "WAV",
        State = state ?? JournalStates.Recording,
    };

    private void WriteDocument(JournalEntry[] entries, out string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        text = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(JournalPath, text);
    }

    private FileStream LockPrimary() => new(JournalPath, FileMode.Open, FileAccess.Read, FileShare.None);

    [Fact]
    public void LockedPrimaryWithExistingReceipts_LoadsNothingButPreservesPendingAddAfterRelease()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        WriteDocument(new[] { Entry(a), Entry(b) }, out _);

        RecordingJournal journal;
        using (LockPrimary())
        {
            journal = new RecordingJournal(JournalPath);
            Assert.Equal(JournalLoadState.UnreadablePrimary, journal.LoadState);
            Assert.False(journal.CanSave);
            Assert.Empty(journal.Snapshot());

            var c = Path.Combine(Root, "Recordings", "c.wav.part");
            Assert.False(journal.Add(Entry(c)));
            Assert.True(journal.HasPendingChanges);
            // Only the unreadable primary's backup (none) plus the new in-memory receipt exist.
            Assert.Single(journal.Snapshot());
        }

        // The unreadable primary was not replaced while it was locked.
        Assert.True(File.ReadAllText(JournalPath).Contains("a.wav.part", StringComparison.Ordinal));
        Assert.True(journal.TryReloadAfterAccessRestored());
        var persisted = new RecordingJournal(JournalPath);
        Assert.Equal(JournalLoadState.Readable, persisted.LoadState);
        var paths = persisted.Snapshot().Select(e => Path.GetFileName(e.PartPath)).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "a.wav.part", "b.wav.part", "c.wav.part" }, paths);
    }

    [Fact]
    public void BackupOnlyLoad_WithNewerPrimaryLocked_MergesUnrelatedReceiptsOnWrite()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        WriteDocument(new[] { Entry(a), Entry(b) }, out var primaryText);
        File.WriteAllText(JournalPath + ".bak", JsonSerializer.Serialize(new[] { Entry(a) },
            new JsonSerializerOptions { WriteIndented = true }));

        RecordingJournal journal;
        using (LockPrimary())
        {
            journal = new RecordingJournal(JournalPath);
            Assert.Equal(JournalLoadState.UnreadablePrimary, journal.LoadState);
            Assert.True(journal.LoadedFromBackup);
            Assert.Equal(new[] { "a.wav.part" }, journal.Snapshot().Select(e => Path.GetFileName(e.PartPath)));
            Assert.False(journal.Add(Entry(Path.Combine(Root, "Recordings", "c.wav.part"))));
        }

        Assert.Equal(primaryText, File.ReadAllText(JournalPath));
        Assert.True(journal.TrySave());
        var persisted = new RecordingJournal(JournalPath);
        var names = persisted.Snapshot().Select(e => Path.GetFileName(e.PartPath)).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "a.wav.part", "b.wav.part", "c.wav.part" }, names);
    }

    [Fact]
    public void MalformedPrimaryAndValidBackup_RestoresFromBackupAndNeverRotatesCorruptOverTheBackup()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        File.WriteAllText(JournalPath, "{ not json");
        var backupText = JsonSerializer.Serialize(new[] { Entry(a) }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(JournalPath + ".bak", backupText);

        var journal = new RecordingJournal(JournalPath);
        Assert.Equal(JournalLoadState.RecoveredFromBackup, journal.LoadState);
        Assert.True(File.Exists(JournalPath + ".corrupt"));

        var c = Path.Combine(Root, "Recordings", "c.wav.part");
        Assert.True(journal.Add(Entry(c)));
        Assert.Equal(backupText, File.ReadAllText(JournalPath + ".bak"));
        var persisted = new RecordingJournal(JournalPath);
        Assert.Equal(2, persisted.Snapshot().Count);
    }

    [Fact]
    public void ExternallyChangedDocument_IsMergedNotOverwritten()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        var c = Path.Combine(Root, "Recordings", "c.wav.part");
        WriteDocument(new[] { Entry(a) }, out _);

        var first = new RecordingJournal(JournalPath);
        var second = new RecordingJournal(JournalPath);
        Assert.True(second.Add(Entry(b)));
        Assert.True(first.Add(Entry(c)));
        Assert.True(first.LastSaveMergedExternalChanges);
        Assert.Equal(JournalSaveState.MergedExternalChanges, first.LastSaveState);

        var persisted = new RecordingJournal(JournalPath);
        var names = persisted.Snapshot().Select(e => Path.GetFileName(e.PartPath)).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "a.wav.part", "b.wav.part", "c.wav.part" }, names);
    }

    [Fact]
    public void ConflictingExternalUpdate_RefusesTheStaleMutationAndKeepsTheNewerDocument()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        WriteDocument(new[] { Entry(a) }, out _);

        var first = new RecordingJournal(JournalPath);
        var second = new RecordingJournal(JournalPath);
        Assert.True(second.Update(a, e =>
        {
            e.State = JournalStates.Published;
            e.FinalPath = Path.Combine(Root, "Recordings", "a.wav");
        }));
        var externalText = File.ReadAllText(JournalPath);

        Assert.False(first.Update(a, e => e.State = JournalStates.Committing));
        Assert.Equal(JournalSaveState.RefusedConflict, first.LastSaveState);
        Assert.Equal(externalText, File.ReadAllText(JournalPath));
        Assert.True(first.HasPendingChanges);
    }

    [Fact]
    public void FailedUpdate_KeepsTheMutationAndSucceedsAfterAccessIsRestored()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        WriteDocument(new[] { Entry(a) }, out _);
        var journal = new RecordingJournal(JournalPath);

        using (LockPrimary())
        {
            Assert.False(journal.Update(a, e => e.State = JournalStates.Committing));
            Assert.Equal(JournalSaveState.RefusedUnreadable, journal.LastSaveState);
            Assert.True(journal.HasPendingChanges);
            Assert.Equal(JournalStates.Committing, journal.Snapshot().Single().State);
        }

        Assert.True(journal.TrySave());
        var persisted = new RecordingJournal(JournalPath);
        Assert.Equal(JournalStates.Committing, persisted.Snapshot().Single().State);
    }

    [Fact]
    public void FailedRemove_KeepsTheTombstoneAndStillRemovesAfterAccessIsRestored()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        WriteDocument(new[] { Entry(a) }, out _);
        var journal = new RecordingJournal(JournalPath);

        using (LockPrimary())
        {
            Assert.False(journal.Remove(a));
            Assert.True(journal.HasPendingChanges);
            Assert.Empty(journal.Snapshot());
        }

        Assert.True(File.ReadAllText(JournalPath).Contains("a.wav.part", StringComparison.Ordinal));
        Assert.True(journal.TryReloadAfterAccessRestored());
        Assert.Empty(new RecordingJournal(JournalPath).Snapshot());
    }

    [Fact]
    public void FailedRemoveThenExternalAddOfSameReceipt_DoesNotResurrectTheRetiredTransaction()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        WriteDocument(new[] { Entry(a) }, out _);
        var journal = new RecordingJournal(JournalPath);

        // Retire A while the primary is inaccessible, then another session publishes B.
        using (LockPrimary())
        {
            Assert.False(journal.Remove(a));
        }

        var external = new RecordingJournal(JournalPath);
        external.Add(Entry(b));

        Assert.True(journal.TrySave());
        var persisted = new RecordingJournal(JournalPath);
        var names = persisted.Snapshot().Select(e => Path.GetFileName(e.PartPath)).ToList();
        Assert.Equal(new[] { "b.wav.part" }, names);
    }

    [Fact]
    public void AddPreservesAnnotationsAndTransactionIdentityOfOtherReceipts()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        var c = Path.Combine(Root, "Recordings", "c.wav.part");
        var original = Entry(a, JournalStates.Published, Path.Combine(Root, "Recordings", "a.wav"));
        original.DurationSeconds = 12.5;
        original.SizeBytes = 123456;
        WriteDocument(new[] { original }, out _);

        var journal = new RecordingJournal(JournalPath);
        Assert.True(journal.Add(Entry(c)));

        var persisted = new RecordingJournal(JournalPath);
        var kept = persisted.Snapshot().Single(e => e.PartPath == a);
        Assert.Equal(JournalStates.Published, kept.State);
        Assert.Equal(Path.Combine(Root, "Recordings", "a.wav"), kept.FinalPath);
        Assert.Equal(12.5, kept.DurationSeconds);
        Assert.Equal(123456, kept.SizeBytes);
        Assert.Equal(original.StartedUtc, kept.StartedUtc);
    }

    [Fact]
    public void ReadOnlyJournal_KeepsEntriesInMemoryAndReportsStructuredRefusal()
    {
        var journal = new RecordingJournal(JournalPath, readOnly: true);
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        Assert.False(journal.Add(Entry(a)));
        Assert.Equal(JournalSaveState.RefusedReadOnly, journal.LastSaveState);
        Assert.Single(journal.Snapshot());
        Assert.False(File.Exists(JournalPath));
    }
}
