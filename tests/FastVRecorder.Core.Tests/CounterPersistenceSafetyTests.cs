using FastVRecorder.Core.Files;
using FastVRecorder.Core.Settings;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// Counter persistence: a damaged or unreadable document is preserved and never replaced by a
/// silently restarted sequence; increments survive a failed write in memory; external edits are
/// merged instead of overwritten; exhaustion throws instead of reusing a number.
/// </summary>
public sealed class CounterPersistenceSafetyTests : TempDirectoryTest
{
    private string CountersPath => Path.Combine(Root, "config", "counters.json");

    private JsonCounterStore NewStore(bool readOnly = false) => new(CountersPath, readOnly);

    private string ReadDocument() => File.ReadAllText(CountersPath);

    private void WriteDocument(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CountersPath)!);
        File.WriteAllText(CountersPath, text);
    }

    [Fact]
    public void Restart_ContinuesFromThePersistedValue()
    {
        var first = NewStore();
        Assert.Equal(1, first.Next("global"));
        Assert.Equal(2, first.Next("global"));

        var second = NewStore();
        Assert.Equal(3, second.Next("global"));
        Assert.Equal(CounterLoadState.Readable, second.LoadState);
    }

    [Fact]
    public void LockedPrimary_KeepsTheIncrementThenPersistsAfterUnlock()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));

        int locked;
        using (new FileStream(CountersPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            locked = store.Next("global");
            Assert.Equal(2, locked);
            Assert.False(string.IsNullOrWhiteSpace(store.LastError));
        }

        Assert.Equal(3, store.Next("global"));
        Assert.Equal(CounterLoadState.Readable, store.LoadState);
        Assert.Null(store.LastError);

        // The value that was only in memory during the lock is on disk too: no reuse after restart.
        var restarted = NewStore();
        Assert.Equal(4, restarted.Next("global"));
    }

    [Fact]
    public async Task LeaseFailure_DefersTheCorruptionWitnessAndLeavesTheDamagedDocument()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));
        Assert.Equal(2, store.Next("global")); // a valid backup generation exists
        File.WriteAllText(CountersPath, "{ damaged");
        var damaged = File.ReadAllBytes(CountersPath);

        var holder = NewStore();
        var blocked = NewStore();
        using var allocated = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var observed = 0;

        JsonCounterStore.AllocationObservedHook.Value = () =>
        {
            if (Interlocked.Exchange(ref observed, 1) == 0)
            {
                allocated.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The test never released the lease holder.");
            }
        };

        try
        {
            var holderTask = Task.Run(() => holder.Next("global"));
            Assert.True(allocated.Wait(TimeSpan.FromSeconds(10)), "The lease holder never reached the hook.");

            var blockedValue = await Task.Run(() => blocked.Next("global")).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(2, blockedValue);
            Assert.Equal(damaged, File.ReadAllBytes(CountersPath));
            Assert.False(File.Exists(CountersPath + ".corrupt"));
            Assert.Contains("lease", blocked.LastError!, StringComparison.OrdinalIgnoreCase);

            release.Set();
            Assert.Equal(2, await holderTask.WaitAsync(TimeSpan.FromSeconds(10)));

            // The lease holder preserved the damaged bytes under its lease and advanced the document.
            Assert.True(File.Exists(CountersPath + ".corrupt"));
            Assert.Equal("{ damaged", File.ReadAllText(CountersPath + ".corrupt"));

            // The blocked store's pending increment is merged and persisted by its next leased call.
            Assert.Equal(3, blocked.Next("global"));
            var merged = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
            Assert.Equal(4, merged["global"]);
            Assert.Null(blocked.LastError);
        }
        finally
        {
            JsonCounterStore.AllocationObservedHook.Value = null;
            release.Set();
        }
    }

    [Fact]
    public void CorruptPrimaryWithValidBackup_UsesTheBackupAndPreservesTheDamagedBytes()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));
        Assert.Equal(2, store.Next("global")); // writes the .bak generation

        File.WriteAllText(CountersPath, "{ this is damaged");
        var damaged = File.ReadAllText(CountersPath);

        var restarted = NewStore();
        restarted.EnsureLoaded();
        Assert.Equal(CounterLoadState.DamagedPrimary, restarted.LoadState);
        Assert.Equal(2, restarted.Peek("global"));

        // Loading and peeking are read-only: the witness appears only on the first leased persist.
        Assert.False(File.Exists(CountersPath + ".corrupt"));

        Assert.Equal(2, restarted.Next("global"));

        // The damaged bytes are kept as evidence and are never rotated into the backup slot.
        Assert.True(File.Exists(CountersPath + ".corrupt"));
        Assert.Equal(damaged, File.ReadAllText(CountersPath + ".corrupt"));
        Assert.Equal(2, ParseBackup(restarted)["global"]);
    }

    private static Dictionary<string, int> ParseBackup(JsonCounterStore store)
    {
        var backup = store.FilePath + ".bak";
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(backup))
               ?? new Dictionary<string, int>();
    }

    [Fact]
    public void MissingPrimaryWithUnreadableBackup_RefusesToWriteAndKeepsInMemoryUniqueness()
    {
        WriteDocument("{\"global\":5}");
        // Simulate a backup that cannot be parsed and a primary that is gone.
        File.Move(CountersPath, CountersPath + ".bak");
        File.WriteAllText(CountersPath + ".bak", "not json");
        var backupBytes = File.ReadAllBytes(CountersPath + ".bak");

        var store = NewStore();
        store.EnsureLoaded();
        Assert.Equal(CounterLoadState.DamagedBoth, store.LoadState);
        Assert.Equal(1, store.Next("global"));
        Assert.Equal(2, store.Next("global"));

        // Nothing was written over the unreadable backup, and no primary appeared.
        Assert.False(File.Exists(CountersPath));
        Assert.Equal(backupBytes, File.ReadAllBytes(CountersPath + ".bak"));
        Assert.False(string.IsNullOrWhiteSpace(store.LastError));
    }

    [Fact]
    public void ExternalValidEdit_IsMergedNotOverwritten()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));

        // Another process moved the counter far ahead while this store holds 2. The external
        // generation is adopted before allocating, so no number behind the disk is handed out.
        WriteDocument("{\"global\": 40}");

        Assert.Equal(40, store.Next("global"));
        var onDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
        Assert.Equal(41, onDisk["global"]);
    }

    [Fact]
    public void ExternalMalformedEdit_RefusesTheStaleWrite()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));

        WriteDocument("damaged by another program {");
        var damaged = File.ReadAllText(CountersPath);

        Assert.Equal(2, store.Next("global"));
        Assert.Equal(damaged, File.ReadAllText(CountersPath));
        Assert.False(string.IsNullOrWhiteSpace(store.LastError));
    }

    [Fact]
    public void TwoStoresOnOneDocument_NeverAllocateTheSameValue()
    {
        var first = NewStore();
        var second = NewStore();

        Assert.Equal(1, first.Next("global"));
        Assert.Equal(2, second.Next("global"));
        Assert.Equal(3, first.Next("global"));
        Assert.Equal(4, second.Next("global"));

        var onDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
        Assert.Equal(5, onDisk["global"]);
    }

    [Fact]
    public async Task OverlappingAllocationsInTwoInstances_AreSerialized()
    {
        var first = NewStore();
        var second = NewStore();
        using var allocated = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var observed = 0;

        JsonCounterStore.AllocationObservedHook.Value = () =>
        {
            // Only the first allocation (which holds the lease) blocks here.
            if (Interlocked.Exchange(ref observed, 1) == 0)
            {
                allocated.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The test never released the first allocation.");
            }
        };

        try
        {
            var firstTask = Task.Run(() => first.Next("global"));
            Assert.True(allocated.Wait(TimeSpan.FromSeconds(10)), "The first allocation never reached the hook.");

            // Started while the first store holds the lease and has not persisted yet.
            var secondTask = Task.Run(() => second.Next("global"));
            await Task.Delay(150);
            release.Set();

            var firstValue = await firstTask.WaitAsync(TimeSpan.FromSeconds(10));
            var secondValue = await secondTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, firstValue);
            Assert.Equal(2, secondValue);
        }
        finally
        {
            JsonCounterStore.AllocationObservedHook.Value = null;
            release.Set();
        }
    }

    [Fact]
    public async Task ManyConcurrentAllocations_AcrossTwoStores_AreUnique()
    {
        var stores = new[] { NewStore(), NewStore() };
        var tasks = Enumerable.Range(0, 40)
            .Select(i => Task.Run(() => stores[i % 2].Next("global")))
            .ToArray();

        var values = await Task.WhenAll(tasks);

        Assert.Equal(40, values.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 40), values.OrderBy(v => v));
    }

    [Fact]
    public void DamagedPrimary_DoesNotReplaceAnExistingCorruptionWitness()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));

        var existingWitness = "a valuable earlier corruption report";
        File.WriteAllText(CountersPath + ".corrupt", existingWitness);
        File.WriteAllText(CountersPath, "{ damaged now");
        var damaged = File.ReadAllText(CountersPath);

        var restarted = NewStore();
        restarted.EnsureLoaded();

        Assert.Equal(CounterLoadState.DamagedPrimary, restarted.LoadState);
        Assert.Contains("counters.json.corrupt-1", restarted.LoadDetail);
        // The load itself writes nothing.
        Assert.False(File.Exists(CountersPath + ".corrupt-1"));

        Assert.Equal(1, restarted.Next("global"));

        Assert.Equal(existingWitness, File.ReadAllText(CountersPath + ".corrupt"));
        Assert.Equal(damaged, File.ReadAllText(CountersPath + ".corrupt-1"));
        Assert.Contains("counters.json.corrupt-1", restarted.LoadDetail);
    }

    [Fact]
    public void ReadOnlyInspectionOfDamagedCounters_CreatesNoFiles()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));
        Assert.Equal(2, store.Next("global")); // a valid backup generation exists
        File.WriteAllText(CountersPath, "{ damaged");
        var damaged = File.ReadAllBytes(CountersPath);

        var inspection = new JsonCounterStore(CountersPath, readOnly: true);
        inspection.EnsureLoaded();
        Assert.Equal(CounterLoadState.DamagedPrimary, inspection.LoadState);
        Assert.Equal(2, inspection.Peek("global"));

        // A read-only instance never creates a corruption witness or touches the document.
        Assert.Equal(damaged, File.ReadAllBytes(CountersPath));
        Assert.False(File.Exists(CountersPath + ".corrupt"));
        Assert.False(File.Exists(CountersPath + ".corrupt-1"));
    }

    [Fact]
    public void PeekOnAWritableStore_DoesNotCreateACorruptionWitness()
    {
        var store = NewStore();
        Assert.Equal(1, store.Next("global"));
        File.WriteAllText(CountersPath, "{ damaged");
        var damaged = File.ReadAllBytes(CountersPath);

        var inspection = NewStore();
        Assert.Equal(1, inspection.Peek("global"));

        Assert.Equal(damaged, File.ReadAllBytes(CountersPath));
        Assert.False(File.Exists(CountersPath + ".corrupt"));
    }

    [Fact]
    public async Task LeaseHolder_BlocksAnotherStoresWrite_AndTheIncrementPersistsLater()
    {
        WriteDocument("{\"global\": 1}");
        var first = NewStore();
        var second = NewStore();
        using var allocated = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var observed = 0;

        JsonCounterStore.AllocationObservedHook.Value = () =>
        {
            if (Interlocked.Exchange(ref observed, 1) == 0)
            {
                allocated.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The test never released the lease holder.");
            }
        };

        try
        {
            var firstTask = Task.Run(() => first.Next("global"));
            Assert.True(allocated.Wait(TimeSpan.FromSeconds(10)), "The lease holder never reached the hook.");
            var before = ReadDocument();

            // The lease holder has not persisted yet. The second store cannot acquire the lease, so
            // it allocates in memory but must not write the shared document.
            var secondValue = await Task.Run(() => second.Next("global")).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(1, secondValue);
            Assert.Equal(before, ReadDocument());
            Assert.Contains("lease", second.LastError!, StringComparison.OrdinalIgnoreCase);

            release.Set();
            Assert.Equal(1, await firstTask.WaitAsync(TimeSpan.FromSeconds(10)));
            var afterFirst = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
            Assert.Equal(2, afterFirst["global"]);

            // The second store now acquires the lease, merges the external generation and persists
            // its pending increment.
            Assert.Equal(2, second.Next("global"));
            var merged = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
            Assert.Equal(3, merged["global"]);
            Assert.Null(second.LastError);
        }
        finally
        {
            JsonCounterStore.AllocationObservedHook.Value = null;
            release.Set();
        }
    }

    [Fact]
    public void Exhaustion_ThrowsInsteadOfRestartingTheSequence()
    {
        WriteDocument("{\"global\": " + (int.MaxValue - 1) + "}");
        var store = NewStore();
        Assert.Equal(int.MaxValue - 1, store.Next("global"));
        Assert.Throws<CounterExhaustedException>(() => store.Next("global"));
        Assert.Throws<CounterExhaustedException>(() => store.Peek("global"));

        // Nothing was silently restarted.
        var onDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
        Assert.Equal(int.MaxValue, onDisk["global"]);
    }

    [Fact]
    public void ReadOnlyMode_AllocatesInMemoryOnly()
    {
        var store = NewStore(readOnly: true);
        Assert.Equal(1, store.Next("global"));
        Assert.Equal(2, store.Next("global"));
        Assert.False(File.Exists(CountersPath));
        Assert.False(string.IsNullOrWhiteSpace(store.LastError));
    }

    [Fact]
    public void DailyCounters_ArePrunedAfterFourteenDays()
    {
        var old = DateTime.Today.AddDays(-20).ToString("yyyy-MM-dd");
        var recent = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd");
        WriteDocument("{\"day:" + old + "\": 3, \"day:" + recent + "\": 7, \"global\": 2}");

        var store = NewStore();
        Assert.Equal(1, store.Next("day:" + DateTime.Today.ToString("yyyy-MM-dd")));

        var onDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(ReadDocument())!;
        Assert.False(onDisk.ContainsKey("day:" + old));
        Assert.True(onDisk.ContainsKey("day:" + recent));
    }

    [Fact]
    public void FileNamer_NeverOverwritesAnExistingRecordingEvenWhenCountersCannotPersist()
    {
        var store = NewStore(readOnly: true);
        var namer = new FileNamer(store, () => new DateTime(2026, 5, 6, 7, 8, 9));
        var options = new NamingOptions(NamingPreset.Counter, "Rec", false);

        using (var first = namer.Reserve(Root, options))
        {
            File.WriteAllBytes(first.FinalPath, new byte[] { 1, 2, 3 });
        }

        using var second = namer.Reserve(Root, options);
        Assert.NotEqual(Path.Combine(Root, "Rec_0001.wav"), second.FinalPath);
    }

    [Fact]
    public void PortableProbe_LeavesAPreexistingProbeLikeFileUntouched()
    {
        var paths = new PortableRoot(Root);
        Directory.CreateDirectory(paths.ConfigDir);
        var preexisting = Path.Combine(paths.ConfigDir, $".write-probe-{Environment.ProcessId}");
        var userBytes = new byte[] { 9, 8, 7 };
        File.WriteAllBytes(preexisting, userBytes);
        var attributes = File.GetAttributes(preexisting);

        Assert.True(paths.CanWriteConfig(out var error));
        Assert.Null(error);
        Assert.Equal(userBytes, File.ReadAllBytes(preexisting));
        Assert.Equal(attributes, File.GetAttributes(preexisting));
    }

    [Fact]
    public void PortableProbe_LeavesNoResidueAfterSuccess()
    {
        var paths = new PortableRoot(Root);
        Assert.True(paths.CanWriteConfig(out _));
        Assert.Empty(Directory.GetFiles(paths.ConfigDir, ".write-probe-*"));
    }

    [Fact]
    public void ReadOnlyPortableRoot_IsNonMutating()
    {
        var paths = new PortableRoot(Root);
        // A file where the config folder should be makes the folder unusable the same way a
        // read-only medium does, without requiring an ACL change.
        File.WriteAllText(paths.ConfigDir, "occupied");

        Assert.False(paths.CanWriteConfig(out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal("occupied", File.ReadAllText(paths.ConfigDir));
        Assert.Empty(Directory.GetFiles(Root, ".write-probe-*"));
    }
}
