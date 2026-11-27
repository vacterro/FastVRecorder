using System.Text.Json;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// Residual journal safety: partially recoverable documents keep their original bytes, duplicate
/// transactions resolve by revision instead of file order, an explicit reload never discards a
/// pending mutation, a stale tombstone cannot retire a newer transaction instance, and a missing
/// primary with an unreadable backup refuses to rotate that backup away.
/// </summary>
public sealed class JournalResidualSafetyTests : TempDirectoryTest
{
    private string JournalPath => Path.Combine(Root, "config", "active-recordings.json");

    private static JournalEntry Entry(string part, string state = JournalStates.Recording, string? final = null, long revision = 0) => new()
    {
        PartPath = part,
        TransactionId = "tx-" + Path.GetFileNameWithoutExtension(part),
        Revision = revision,
        MetaPath = part + ".recovery.json",
        FinalPath = final,
        StartedUtc = DateTime.UtcNow,
        Format = "WAV",
        State = state,
    };

    private void WriteDocument(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        File.WriteAllText(JournalPath, json);
    }

    [Fact]
    public void PartiallyUnreadableDocumentKeepsValidEntriesAndPreservesOriginalBytes()
    {
        var good = Path.Combine(Root, "Recordings", "good.wav.part");
        var newer = Entry(good, JournalStates.Published, Path.Combine(Root, "Recordings", "good.wav"), revision: 4);
        var stale = Entry(good, JournalStates.Committing, Path.Combine(Root, "Recordings", "good.wav"), revision: 2);
        var json = "[" + JsonSerializer.Serialize(stale) + "," + JsonSerializer.Serialize(newer) + ",{\"PartPath\":123},null]";
        WriteDocument(json);

        var journal = new RecordingJournal(JournalPath);

        Assert.Equal(JournalLoadState.Readable, journal.LoadState);
        var entry = Assert.Single(journal.Snapshot());
        Assert.Equal(4, entry.Revision);
        Assert.Equal(JournalStates.Published, entry.State);
        Assert.True(File.Exists(JournalPath + ".partial-corrupt"));
        Assert.Equal(json, File.ReadAllText(JournalPath + ".partial-corrupt"));
        Assert.Contains("duplicate", journal.LoadDetail, StringComparison.OrdinalIgnoreCase);

        // The surviving transaction is still writable and the document can be repaired.
        Assert.True(journal.Update(good, e => e.SizeBytes = 42));
        var persisted = new RecordingJournal(JournalPath);
        Assert.Equal(42, Assert.Single(persisted.Snapshot()).SizeBytes);
    }

    [Fact]
    public void ExplicitReloadPreservesAPendingMutationThatFailedToSave()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        WriteDocument(JsonSerializer.Serialize(new[] { Entry(a) }));
        var journal = new RecordingJournal(JournalPath);

        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        using (new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(journal.Add(Entry(b)));
            Assert.True(journal.HasPendingChanges);

            journal.Load();

            Assert.True(journal.HasPendingChanges);
            Assert.Contains(journal.Snapshot(), e => Path.GetFileName(e.PartPath) == "b.wav.part");
        }

        Assert.True(journal.TrySave());
        var names = new RecordingJournal(JournalPath).Snapshot()
            .Select(e => Path.GetFileName(e.PartPath)).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "a.wav.part", "b.wav.part" }, names);
    }

    [Fact]
    public void StaleTombstoneDoesNotRetireANewerTransactionThatReusedThePath()
    {
        var a = Path.Combine(Root, "Recordings", "reused.wav.part");
        WriteDocument(JsonSerializer.Serialize(new[] { Entry(a, JournalStates.Published, Path.Combine(Root, "Recordings", "reused.wav"), revision: 3) }));
        var journal = new RecordingJournal(JournalPath);

        using (new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(journal.Remove(a));
            Assert.True(journal.HasPendingChanges);
        }

        // A new transaction instance legitimately reused the path after the failed retirement.
        var replacement = Entry(a, JournalStates.Encoding, Path.Combine(Root, "Recordings", "reused.mp3"), revision: 9);
        replacement.StartedUtc = DateTime.UtcNow.AddMinutes(1);
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        File.WriteAllText(JournalPath, JsonSerializer.Serialize(new[] { replacement }));

        Assert.True(journal.TrySave());
        var kept = Assert.Single(new RecordingJournal(JournalPath).Snapshot());
        Assert.Equal(9, kept.Revision);
        Assert.Equal(JournalStates.Encoding, kept.State);
    }

    [Fact]
    public void MissingPrimaryWithUnreadableBackupRefusesWritesAndAdoptsTheBackupAfterAccessReturns()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        var backupText = JsonSerializer.Serialize(new[] { Entry(a, JournalStates.Published, Path.Combine(Root, "Recordings", "a.wav"), revision: 2) });
        File.WriteAllText(JournalPath + ".bak", backupText);

        RecordingJournal journal;
        var b = Path.Combine(Root, "Recordings", "b.wav.part");
        using (new FileStream(JournalPath + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            journal = new RecordingJournal(JournalPath);
            Assert.Equal(JournalLoadState.UnreadablePrimary, journal.LoadState);
            Assert.False(journal.CanSave);
            Assert.Empty(journal.Snapshot());
            Assert.False(journal.Add(Entry(b)));
        }

        Assert.Equal(backupText, File.ReadAllText(JournalPath + ".bak"));
        Assert.True(journal.TryReloadAfterAccessRestored());
        Assert.True(File.Exists(JournalPath));
        var persisted = new RecordingJournal(JournalPath);
        Assert.Equal(new[] { "a.wav.part", "b.wav.part" },
            persisted.Snapshot().Select(e => Path.GetFileName(e.PartPath)).OrderBy(x => x).ToList());
    }

    [Fact]
    public void CrossProcessWriteLeaseDefersASaveUntilTheOtherWriterReleases()
    {
        var a = Path.Combine(Root, "Recordings", "a.wav.part");
        WriteDocument(JsonSerializer.Serialize(Array.Empty<JournalEntry>()));
        var journal = new RecordingJournal(JournalPath);

        using var lease = LockFileLease.TryAcquire(JournalPath + ".lock", out var state, out _);
        Assert.NotNull(lease);
        Assert.Equal(LockFileLeaseState.Acquired, state);

        using (var second = LockFileLease.TryAcquire(JournalPath + ".lock", out var blocked, out _))
        {
            Assert.Null(second);
            Assert.Equal(LockFileLeaseState.Held, blocked);
        }

        Assert.False(journal.Add(Entry(a)));
        Assert.Equal(JournalSaveState.RefusedConflict, journal.LastSaveState);
        Assert.True(journal.HasPendingChanges);

        lease!.Dispose();
        Assert.True(journal.TrySave());
        Assert.Single(new RecordingJournal(JournalPath).Snapshot());
    }
}
