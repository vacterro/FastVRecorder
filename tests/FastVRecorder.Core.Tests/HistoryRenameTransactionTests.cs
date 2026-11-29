using System.Text.Json;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// History rename transaction: the index rewrite preserves every field, the intent is exclusive
/// and durable before the move, and recovery attaches metadata only to bytes it can prove are the
/// original recording.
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

    private HistoryEntry Entry(string path, string? note = "keep this note") => new()
    {
        Path = path,
        CreatedLocal = new DateTime(2026, 1, 2, 3, 4, 5),
        DurationSeconds = 12.5,
        SizeBytes = 4000,
        Format = "MP3",
        Recovered = true,
        Pinned = true,
        Note = note,
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });

    private static void WriteBytes(string path, params byte[] bytes) => File.WriteAllBytes(path, bytes);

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

    // ------------------------------------------------------------- WAVE B: fail closed

    [Fact]
    public void Commit_Success_PreservesMetadataAndRetiresTheIntent()
    {
        var oldPath = Path.Combine(Root, "ok-old.wav");
        var newPath = Path.Combine(Root, "ok-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 1, 2, 3);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.False(File.Exists(oldPath));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(newPath));
        Assert.False(File.Exists(RenamePath));

        var entry = Assert.Single(store.Snapshot());
        Assert.Equal(newPath, entry.Path);
        Assert.Equal("keep this note", entry.Note);
        Assert.True(entry.Pinned);
        Assert.Equal(newPath, Assert.Single(LoadedStore().Snapshot()).Path);
    }

    [Fact]
    public void Commit_WhenTheJournalIsUnreadable_RefusesToMove()
    {
        var oldPath = Path.Combine(Root, "refuse-old.wav");
        var newPath = Path.Combine(Root, "refuse-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 9);

        // A directory at the record path makes the existing record unreadable and creation
        // impossible; the rename must not move the recording behind no durable intent.
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        Directory.CreateDirectory(RenamePath);
        try
        {
            var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

            Assert.False(outcome.Succeeded);
            Assert.Equal(HistoryRenameStatus.RefusedUnresolvedIntent, outcome.Status);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
            Assert.True(File.Exists(oldPath));
            Assert.False(File.Exists(newPath));
            Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
        }
        finally
        {
            Directory.Delete(RenamePath);
        }
    }

    [Fact]
    public void Commit_WhenTheIntentCannotBeCreated_RefusesToMove()
    {
        var oldPath = Path.Combine(Root, "nodir-old.wav");
        var newPath = Path.Combine(Root, "nodir-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 4);

        // An existing non-file at the intent name that is still open: creation fails and the
        // unreadable record is never replaced.
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        var blockedJournal = RenamePath;
        Directory.CreateDirectory(blockedJournal);
        try
        {
            var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);
            Assert.False(outcome.Succeeded);
            Assert.True(File.Exists(oldPath));
            Assert.False(File.Exists(newPath));
        }
        finally
        {
            Directory.Delete(blockedJournal);
        }
    }

    [Fact]
    public void Commit_WhileHistoryIsReadOnly_RefusesWithoutMoving()
    {
        var oldPath = Path.Combine(Root, "ro-old.wav");
        var newPath = Path.Combine(Root, "ro-new.wav");
        WriteBytes(oldPath, 5);
        var store = LoadedStore(readOnly: true);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

        Assert.Equal(HistoryRenameStatus.RefusedReadOnly, outcome.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
        Assert.False(File.Exists(RenamePath));
    }

    [Fact]
    public void Commit_DestinationCreatedAfterTheIntent_IsNotOverwritten()
    {
        var oldPath = Path.Combine(Root, "collide-old.wav");
        var newPath = Path.Combine(Root, "collide-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 6);

        HistoryRenameCoordinator.BeforeMoveHook = (_, destination) =>
        {
            File.WriteAllBytes(destination, new byte[] { 42, 42 });
        };

        try
        {
            var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

            Assert.Equal(HistoryRenameStatus.FailedMove, outcome.Status);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
        }
        finally
        {
            HistoryRenameCoordinator.BeforeMoveHook = null;
        }

        Assert.True(File.Exists(oldPath));
        Assert.Equal(new byte[] { 42, 42 }, File.ReadAllBytes(newPath));
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Commit_WhenTheIndexCannotBeSaved_KeepsTheIntentAndRecoversLater()
    {
        var oldPath = Path.Combine(Root, "index-old.wav");
        var newPath = Path.Combine(Root, "index-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 7);

        HistoryRenameOutcome outcome;
        using (new FileStream(HistoryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);
        }

        Assert.Equal(HistoryRenameStatus.RefusedIndexWrite, outcome.Status);
        Assert.True(File.Exists(newPath));
        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(RenamePath));

        // The next start (or the next attempt) rolls the surviving intent forward.
        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.NotNull(note);
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(newPath, Assert.Single(LoadedStore().Snapshot()).Path);
        Assert.Equal("keep this note", Assert.Single(LoadedStore().Snapshot()).Note);
    }

    // ----------------------------------------------------- WAVE C: intent ownership

    [Fact]
    public void Commit_RefusesWhileAPendingIntentIsUnresolved()
    {
        var oldPath = Path.Combine(Root, "pending-old.wav");
        var newPath = Path.Combine(Root, "pending-new.wav");
        var secondOld = Path.Combine(Root, "second-old.wav");
        var secondNew = Path.Combine(Root, "second-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        Assert.True(store.TryAdd(Entry(secondOld)));
        WriteBytes(oldPath, 8);
        WriteBytes(secondOld, 9);
        // Both names exist, so the earlier intent cannot be reconciled without a decision.
        WriteBytes(newPath, 10);

        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-pending"), out var error), error);
        var originalIntent = File.ReadAllBytes(RenamePath);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, secondOld, secondNew);

        Assert.Equal(HistoryRenameStatus.RefusedUnresolvedIntent, outcome.Status);
        Assert.Equal(originalIntent, File.ReadAllBytes(RenamePath));
        Assert.True(File.Exists(secondOld));
        Assert.False(File.Exists(secondNew));
        Assert.True(File.Exists(oldPath));
    }

    [Fact]
    public void Commit_DoesNotReplaceAMalformedIntent()
    {
        var oldPath = Path.Combine(Root, "malformed-old.wav");
        var newPath = Path.Combine(Root, "malformed-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 11);
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        File.WriteAllText(RenamePath, "not a rename record");

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

        Assert.Equal(HistoryRenameStatus.RefusedUnresolvedIntent, outcome.Status);
        Assert.Equal("not a rename record", File.ReadAllText(RenamePath));
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
    }

    [Fact]
    public void Commit_DoesNotReplaceAValidForeignIntent()
    {
        var oldPath = Path.Combine(Root, "foreign-old.wav");
        var newPath = Path.Combine(Root, "foreign-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 12);

        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        var foreignPath = Path.Combine(Root, "foreign-source.wav");
        var foreignTarget = Path.Combine(Root, "foreign-target.wav");
        WriteBytes(foreignPath, 13);
        WriteBytes(foreignTarget, 14); // both exist: unresolved
        var foreign = new HistoryRenameJournal.Intent(foreignPath, foreignTarget, DateTime.UtcNow, "tx-foreign");
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, foreign, out var error), error);
        var originalBytes = File.ReadAllBytes(RenamePath);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

        Assert.Equal(HistoryRenameStatus.RefusedUnresolvedIntent, outcome.Status);
        Assert.Equal(originalBytes, File.ReadAllBytes(RenamePath));
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
    }

    [Fact]
    public void Commit_WhenCompleteFindsAReplacement_PreservesIt()
    {
        var oldPath = Path.Combine(Root, "rel-old.wav");
        var newPath = Path.Combine(Root, "rel-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 15);

        var otherOld = Path.Combine(Root, "other-old.wav");
        var otherNew = Path.Combine(Root, "other-new.wav");
        var replacement = new HistoryRenameJournal.Intent(otherOld, otherNew, DateTime.UtcNow, "tx-replacement");
        HistoryRenameCoordinator.BeforeCompleteHook = journal =>
        {
            File.Delete(journal);
            File.WriteAllText(journal, Json(replacement));
        };

        try
        {
            var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);
            Assert.Equal(HistoryRenameStatus.Committed, outcome.Status);
            Assert.False(string.IsNullOrWhiteSpace(outcome.Message));
        }
        finally
        {
            HistoryRenameCoordinator.BeforeCompleteHook = null;
        }

        Assert.True(File.Exists(RenamePath));
        Assert.Contains("tx-replacement", File.ReadAllText(RenamePath));
        Assert.Equal(newPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Commit_AfterReconcilingAPriorIntent_Succeeds()
    {
        var firstOld = Path.Combine(Root, "first-old.wav");
        var firstNew = Path.Combine(Root, "first-new.wav");
        var secondOld = Path.Combine(Root, "second-old.wav");
        var secondNew = Path.Combine(Root, "second-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(firstOld)));
        Assert.True(store.TryAdd(Entry(secondOld)));
        WriteBytes(firstOld, 16);
        WriteBytes(secondOld, 17);

        // A real move happened but the index write did not: the intent survives.
        var hash = AudioIdentity.TryFileSha256(firstOld);
        var intent = new HistoryRenameJournal.Intent(firstOld, firstNew, DateTime.UtcNow, "tx-first",
            hash, new FileInfo(firstOld).Length, File.GetLastWriteTimeUtc(firstOld));
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, intent, out var error), error);
        File.Move(firstOld, firstNew);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, secondOld, secondNew);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.False(File.Exists(RenamePath));
        Assert.True(File.Exists(secondNew));
        var entries = store.Snapshot();
        Assert.Contains(entries, e => e.Path == firstNew && e.Note == "keep this note");
        Assert.Contains(entries, e => e.Path == secondNew && e.Note == "keep this note");
        Assert.DoesNotContain(entries, e => e.Path == firstOld);
    }

    // ------------------------------------------------------ WAVE D: object identity

    [Fact]
    public void Recover_RefusesAnUnrelatedDestination()
    {
        var oldPath = Path.Combine(Root, "identity-old.wav");
        var newPath = Path.Combine(Root, "identity-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 18, 19, 20);
        var hash = AudioIdentity.TryFileSha256(oldPath);
        var intent = new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-identity",
            hash, new FileInfo(oldPath).Length, File.GetLastWriteTimeUtc(oldPath));
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, intent, out var error), error);

        // The original disappears and an unrelated file takes the destination name.
        File.Delete(oldPath);
        WriteBytes(newPath, 99, 98, 97);

        var note = HistoryRenameJournal.Recover(RenamePath, store);

        Assert.False(string.IsNullOrWhiteSpace(note));
        Assert.Contains("does not prove", note);
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
        Assert.Equal(new byte[] { 99, 98, 97 }, File.ReadAllBytes(newPath));
    }

    [Fact]
    public void Recover_RollsForwardACrashAfterTheFileMove()
    {
        var oldPath = Path.Combine(Root, "crash-old.wav");
        var newPath = Path.Combine(Root, "crash-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 1, 2, 3);
        var hash = AudioIdentity.TryFileSha256(oldPath);
        var intent = new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-crash",
            hash, new FileInfo(oldPath).Length, File.GetLastWriteTimeUtc(oldPath));
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, intent, out var error), error);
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
        Assert.Equal(newPath, Assert.Single(LoadedStore().Snapshot()).Path);
    }

    [Fact]
    public void Recover_DiscardsTheIntentWhenTheFileNeverMoved()
    {
        var oldPath = Path.Combine(Root, "nomove-old.wav");
        var newPath = Path.Combine(Root, "nomove-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 7);

        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-nomove"), out var error), error);
        Assert.Null(HistoryRenameJournal.Recover(RenamePath, store));
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Recover_KeepsTheIntentWhenBothNamesExist()
    {
        var oldPath = Path.Combine(Root, "both-old.wav");
        var newPath = Path.Combine(Root, "both-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 1);
        WriteBytes(newPath, 2);

        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-both"), out var error), error);
        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.NotNull(note);
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(newPath));
    }

    [Fact]
    public void Recover_KeepsTheIntentWhenAPathIsInaccessible()
    {
        var oldPath = Path.Combine(Root, "locked-old.wav");
        var newPath = Path.Combine(Root, "locked-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 21);
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-locked"), out var error), error);

        string? note;
        using (new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            note = HistoryRenameJournal.Recover(RenamePath, store);
        }

        Assert.False(string.IsNullOrWhiteSpace(note));
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Recover_AfterTheIndexWasAlreadyUpdated_RetiresTheIntentIdempotently()
    {
        var oldPath = Path.Combine(Root, "done-old.wav");
        var newPath = Path.Combine(Root, "done-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(newPath))); // the rewrite already landed
        WriteBytes(newPath, 22, 23);
        var hash = AudioIdentity.TryFileSha256(newPath);
        var intent = new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-done",
            hash, new FileInfo(newPath).Length, File.GetLastWriteTimeUtc(newPath));
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, intent, out var error), error);

        var first = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.NotNull(first);
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(newPath, Assert.Single(store.Snapshot()).Path);

        // Repeated recovery is a no-op.
        Assert.Null(HistoryRenameJournal.Recover(RenamePath, store));
        Assert.Equal(newPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Recover_ReplacedDestinationIsNotAdopted()
    {
        var oldPath = Path.Combine(Root, "swap-old.wav");
        var newPath = Path.Combine(Root, "swap-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));
        WriteBytes(oldPath, 24, 25);
        var hash = AudioIdentity.TryFileSha256(oldPath);
        var intent = new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow, "tx-swap",
            hash, new FileInfo(oldPath).Length, File.GetLastWriteTimeUtc(oldPath));
        Directory.CreateDirectory(Path.GetDirectoryName(RenamePath)!);
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath, intent, out var error), error);
        File.Move(oldPath, newPath);

        // A same-length replacement appears at the destination after a successful move.
        WriteBytes(newPath, 25, 24);

        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.False(string.IsNullOrWhiteSpace(note));
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Recover_LegacyIntentAcceptsAMovedFile()
    {
        var oldPath = Path.Combine(Root, "legacy-old.wav");
        var newPath = Path.Combine(Root, "legacy-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));

        WriteBytes(newPath, 26);
        // The moved file keeps its pre-request creation time. The intent has no identity evidence
        // (legacy shape), so this timestamp is the only safe inference.
        File.SetCreationTimeUtc(newPath, DateTime.UtcNow.AddHours(-1));
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow), out var error), error);

        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.NotNull(note);
        Assert.False(File.Exists(RenamePath));
        Assert.Equal(newPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Recover_LegacyIntentRefusesALaterReplacement()
    {
        var oldPath = Path.Combine(Root, "legacy2-old.wav");
        var newPath = Path.Combine(Root, "legacy2-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath)));

        var requestedAt = DateTime.UtcNow.AddMinutes(-5);
        WriteBytes(newPath, 27);
        File.SetCreationTimeUtc(newPath, requestedAt.AddMinutes(2));
        Assert.True(HistoryRenameJournal.TryCreate(RenamePath,
            new HistoryRenameJournal.Intent(oldPath, newPath, requestedAt), out var error), error);

        var note = HistoryRenameJournal.Recover(RenamePath, store);
        Assert.False(string.IsNullOrWhiteSpace(note));
        Assert.True(File.Exists(RenamePath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }

    [Fact]
    public void Commit_RemovesAStaleDestinationEntry()
    {
        var oldPath = Path.Combine(Root, "stale-old.wav");
        var newPath = Path.Combine(Root, "stale-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(Entry(oldPath, "recording notes")));
        // A stale entry already claims the destination, but its file is gone.
        Assert.True(store.TryAdd(new HistoryEntry
        {
            Path = newPath,
            CreatedLocal = new DateTime(2025, 1, 1),
            DurationSeconds = 1,
            SizeBytes = 1,
            Format = "WAV",
            Note = "stale duplicate",
        }));
        WriteBytes(oldPath, 28);

        var outcome = HistoryRenameCoordinator.Commit(store, RenamePath, oldPath, newPath);

        Assert.True(outcome.Succeeded, outcome.Message);
        var entries = store.Snapshot();
        var entry = Assert.Single(entries);
        Assert.Equal(newPath, entry.Path);
        Assert.Equal("recording notes", entry.Note);
        Assert.True(entry.Pinned);
        Assert.Single(LoadedStore().Snapshot());
    }
}
