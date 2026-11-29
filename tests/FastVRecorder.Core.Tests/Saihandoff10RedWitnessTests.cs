using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// SAIHANDOFF-10 reproducers written against APIs that already existed before the fix. The same
/// file fails on the pre-fix tree for every finding and passes on the corrected tree, so the
/// witnesses are not merely new tests for new code.
/// </summary>
public sealed class Saihandoff10RedWitnessTests : TempDirectoryTest
{
    private string HistoryPath => Path.Combine(Root, "config", "history.json");

    private string CountersPath => Path.Combine(Root, "config", "counters.json");

    private HistoryStore LoadedStore()
    {
        var store = new HistoryStore(HistoryPath);
        store.Load();
        return store;
    }

    private static RecoveryMetadata Receipt(string partPath, long revision) => new()
    {
        RecordingId = "session-red",
        BaseName = Path.GetFileNameWithoutExtension(partPath),
        PartPath = partPath,
        IntendedOutputPath = partPath.Replace(".part", string.Empty, StringComparison.OrdinalIgnoreCase),
        State = JournalStates.Committing,
        FinalPath = partPath.Replace(".part", ".wav", StringComparison.OrdinalIgnoreCase),
        Revision = revision,
    };

    [Fact]
    public void LegacyIntent_UnrelatedOlderDestination_IsNotAdopted()
    {
        var oldPath = Path.Combine(Root, "witness-legacy-old.wav");
        var newPath = Path.Combine(Root, "witness-legacy-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(new HistoryEntry
        {
            Path = oldPath,
            CreatedLocal = new DateTime(2026, 1, 2, 3, 4, 5),
            DurationSeconds = 1,
            SizeBytes = 1,
            Format = "WAV",
            Note = "keep me",
        }));

        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        File.WriteAllBytes(newPath, new byte[] { 5, 6, 7 });
        File.SetCreationTimeUtc(newPath, DateTime.UtcNow.AddHours(-2));
        var journalPath = HistoryPath + ".rename.json";
        Assert.True(HistoryRenameJournal.TryCreate(journalPath,
            new HistoryRenameJournal.Intent(oldPath, newPath, DateTime.UtcNow), out var error), error);

        var note = HistoryRenameJournal.Recover(journalPath, store);

        Assert.NotNull(note);
        Assert.True(File.Exists(journalPath));
        var entry = Assert.Single(store.Snapshot());
        Assert.Equal(oldPath, entry.Path);
        Assert.Equal("keep me", entry.Note);
        Assert.Equal(new byte[] { 5, 6, 7 }, File.ReadAllBytes(newPath));
    }

    [Fact]
    public void BackupAdvancedInsideTheMutationWindow_IsNotDowngraded()
    {
        var path = Path.Combine(Root, "witness.wav.meta.json");
        var backup = path + ".bak";
        var metadata = Receipt(Path.Combine(Root, "witness.wav.part"), revision: 2);
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);
        metadata.Revision = 3;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out error), error); // backup now holds revision 2

        var newer = Receipt(metadata.PartPath, revision: 9);
        var newerBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(newer, new JsonSerializerOptions { WriteIndented = true }));
        RecoverySidecar.BeforeMutationHook = mutated =>
        {
            if (!string.Equals(mutated, backup, StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllBytes(backup, newerBytes);
        };

        try
        {
            metadata.Revision = 4;
            Assert.True(RecoverySidecar.TryWrite(path, metadata, out error, out var warning), error);
            Assert.False(string.IsNullOrWhiteSpace(warning));
        }
        finally
        {
            RecoverySidecar.BeforeMutationHook = null;
        }

        Assert.Equal(newerBytes, File.ReadAllBytes(backup));
        Assert.Equal(9, RecoverySidecar.TryRead(backup, out _)!.Revision);
    }

    [Fact]
    public async Task StoreWithoutLease_DoesNotWriteTheSharedDocument()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CountersPath)!);
        File.WriteAllText(CountersPath, "{\"global\": 1}");
        var first = new JsonCounterStore(CountersPath);
        var second = new JsonCounterStore(CountersPath);
        using var allocated = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var observed = 0;

        JsonCounterStore.AllocationObservedHook.Value = () =>
        {
            if (Interlocked.Exchange(ref observed, 1) == 0)
            {
                allocated.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The lease holder was never released.");
            }
        };

        try
        {
            var firstTask = Task.Run(() => first.Next("global"));
            Assert.True(allocated.Wait(TimeSpan.FromSeconds(10)), "The lease holder never reached the hook.");
            var before = File.ReadAllText(CountersPath);

            var secondValue = await Task.Run(() => second.Next("global")).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(1, secondValue);
            Assert.Equal(before, File.ReadAllText(CountersPath));
            Assert.Contains("lease", second.LastError ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            release.Set();
            Assert.Equal(1, await firstTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            JsonCounterStore.AllocationObservedHook.Value = null;
            release.Set();
        }
    }

    [Fact]
    public void PeekOnDamagedCounters_CreatesNoWitness()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CountersPath)!);
        File.WriteAllText(CountersPath, "{\"global\": 1}");
        var seed = new JsonCounterStore(CountersPath);
        Assert.Equal(1, seed.Next("global"));

        File.WriteAllText(CountersPath, "{ damaged");
        var inspection = new JsonCounterStore(CountersPath);
        Assert.Equal(1, inspection.Peek("global"));

        Assert.False(File.Exists(CountersPath + ".corrupt"));
    }

    [Fact]
    public void ReplacedSourceObject_IsNotMoved()
    {
        var oldPath = Path.Combine(Root, "witness-source-old.wav");
        var newPath = Path.Combine(Root, "witness-source-new.wav");
        var store = LoadedStore();
        Assert.True(store.TryAdd(new HistoryEntry
        {
            Path = oldPath,
            CreatedLocal = new DateTime(2026, 1, 2, 3, 4, 5),
            DurationSeconds = 1,
            SizeBytes = 1,
            Format = "WAV",
            Note = "keep me",
        }));
        File.WriteAllBytes(oldPath, new byte[] { 1, 2, 3 });

        HistoryRenameCoordinator.BeforeMoveHook = (source, _) =>
        {
            File.Delete(source);
            File.WriteAllBytes(source, new byte[] { 9, 9 });
        };

        try
        {
            var outcome = HistoryRenameCoordinator.Commit(store, HistoryPath + ".rename.json", oldPath, newPath);
            Assert.False(outcome.Succeeded, outcome.Message);
        }
        finally
        {
            HistoryRenameCoordinator.BeforeMoveHook = null;
        }

        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(oldPath));
        Assert.False(File.Exists(newPath));
        Assert.Equal(oldPath, Assert.Single(store.Snapshot()).Path);
    }
}
