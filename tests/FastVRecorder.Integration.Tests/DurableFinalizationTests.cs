using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Infrastructure.Audio;
using FastVRecorder.Infrastructure.Recovery;
using FastVRecorder.Infrastructure.Recording;
using Xunit;
using Xunit.Abstractions;

namespace FastVRecorder.Integration.Tests;

/// <summary>
/// Crash injection against the real finalization ordering: a committed file must survive, be
/// discoverable on the next launch, be indexed exactly once, and never leave a false claim that
/// nothing was saved.
/// </summary>
public sealed class DurableFinalizationTests : TempDirectoryTest
{
    private readonly ITestOutputHelper _output;

    public DurableFinalizationTests(ITestOutputHelper output) => _output = output;

    private static readonly SourceFormat Source = new(48000, 1, 16, IsFloat: false);

    private sealed record Harness(
        PortableRoot Paths,
        AppSettings Settings,
        RecordingEngine Engine,
        HistoryStore History,
        RecordingJournal Journal,
        string Folder);

    private Harness CreateHarness(bool readOnlyHistory = false, bool readOnlyJournal = false, OutputFormat format = OutputFormat.Wav)
    {
        var paths = new PortableRoot(Root);
        var settings = new AppSettings();
        settings.Recording.Format = format;
        settings.Recording.Preset = QualityPreset.Custom;
        settings.Recording.SampleRate = 48000;
        settings.Recording.Channels = 1;
        settings.Recording.Encoding = SampleEncoding.Pcm16;
        settings.Files.RecordingFolder = "Recordings";
        settings.Advanced.RecoveryFlushSeconds = 0.5;
        settings.Advanced.LowDiskSpaceMb = 10;

        var history = new HistoryStore(paths.HistoryPath, readOnlyHistory);
        history.Load();
        var journal = new RecordingJournal(paths.JournalPath, readOnlyJournal);
        var namer = new FileNamer(new InMemoryCounterStore());
        var engine = new RecordingEngine(
            paths,
            new FakeCaptureFactory(Source),
            namer,
            history,
            journal,
            NullLog.Instance,
            () => settings);
        Directory.CreateDirectory(paths.ResolveRecordingFolder(settings.Files.RecordingFolder));
        return new Harness(paths, settings, engine, history, journal,
            paths.ResolveRecordingFolder(settings.Files.RecordingFolder));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMs) throw new TimeoutException("condition was not met");
            await Task.Delay(15);
        }
    }

    private static RecoveryService NewRecovery(
        Harness harness,
        out HistoryStore history,
        out RecordingJournal journal,
        Func<string, TimeSpan?, bool>? verifyMp3 = null)
    {
        history = new HistoryStore(harness.Paths.HistoryPath);
        history.Load();
        journal = new RecordingJournal(harness.Paths.JournalPath);
        return new RecoveryService(harness.Paths, journal, history, NullLog.Instance, () => harness.Settings,
            isActivePart: null, verifyMp3: verifyMp3);
    }

    private static string[] WavFiles(string folder) => Directory.GetFiles(folder, "*.wav");
    private static string[] Mp3Files(string folder) => Directory.GetFiles(folder, "*.mp3");
    private static string[] PartFiles(string folder) => Directory.GetFiles(folder, "*.wav.part");
    private static string[] Sidecars(string folder) => Directory.GetFiles(folder, "*.recovery.json");

    private static RecoveryMetadata ReadSingleSidecar(string folder)
    {
        var path = Assert.Single(Sidecars(folder));
        var metadata = RecoverySidecar.TryRead(path, out var error);
        Assert.NotNull(metadata);
        Assert.Null(error);
        return metadata!;
    }

    private static async Task RecordAndStop(RecordingEngine engine, Action<string>? hook)
    {
        engine.CommitStageHook = hook;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(120));
        await engine.StopAsync();
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    [Fact]
    public async Task CrashBeforeRename_PartIsRecoveredAndJournalRetired()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "journal-committing") throw new IOException("simulated crash before rename");
        });

        var part = Assert.Single(Directory.GetFiles(harness.Folder, "*.wav.part"));
        var journalBefore = new RecordingJournal(harness.Paths.JournalPath);
        var entry = Assert.Single(journalBefore.Snapshot());
        Assert.Equal(JournalStates.Committing, entry.State);
        Assert.False(File.Exists(entry.FinalPath));

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();

        Assert.Single(report.Recovered);
        Assert.True(File.Exists(part));
        var recovered = Assert.Single(Directory.GetFiles(harness.Folder, "*_RECOVERED.wav"));
        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(recovered, indexed.Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterRename_ReconciliationIndexesTheCommittedFileExactlyOnce()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "journal-published") throw new IOException("simulated crash after rename");
        });

        var committed = Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.part"));
        var journalBefore = new RecordingJournal(harness.Paths.JournalPath);
        var entry = Assert.Single(journalBefore.Snapshot());
        Assert.Equal(JournalStates.Published, entry.State);
        Assert.Equal(committed, entry.FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Directory.GetFiles(harness.Folder, "*_RECOVERED.wav"));
    }

    [Fact]
    public async Task HistoryPersistenceFailure_KeepsTheReceiptAndIndexesOnNextLaunch()
    {
        var harness = CreateHarness(readOnlyHistory: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        var committed = Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.NotEmpty(harness.Journal.Snapshot());
        Assert.False(File.Exists(harness.Paths.HistoryPath));
        Assert.Single(harness.History.Snapshot());

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task JournalWriteFailure_IsObservableAndDoesNotBlockTheRecording()
    {
        var harness = CreateHarness(readOnlyJournal: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Single(harness.History.Snapshot());
        Assert.False(string.IsNullOrWhiteSpace(harness.Journal.LastError));
        Assert.False(File.Exists(harness.Paths.JournalPath));
    }

    // ------------------------------------------------------------ sidecar durability

    [Fact]
    public async Task JournalUnavailable_HistoryAvailable_CompletesWithoutLeavingAReceipt()
    {
        var harness = CreateHarness(readOnlyJournal: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        Assert.Single(WavFiles(harness.Folder));
        Assert.Single(harness.History.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(PartFiles(harness.Folder));

        NewRecovery(harness, out var history, out var journal).RecoverAll();
        Assert.Single(history.Snapshot());
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task HistoryUnavailable_JournalAvailable_ReconcilesExactlyOnce()
    {
        var harness = CreateHarness(readOnlyHistory: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(Sidecars(harness.Folder));
        Assert.Single(new RecordingJournal(harness.Paths.JournalPath).Snapshot());

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task BothCentralStoresUnavailable_SidecarAloneMakesTheCompletedWavDiscoverable()
    {
        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(Sidecars(harness.Folder));
        Assert.False(File.Exists(harness.Paths.JournalPath));

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(committed));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task BothCentralStoresUnavailable_CrashImmediatelyAfterRename_RecoversTheExactFile()
    {
        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "renamed") throw new IOException("simulated crash before published receipts");
        });

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Empty(PartFiles(harness.Folder));
        var sidecar = ReadSingleSidecar(harness.Folder);
        Assert.Equal(JournalStates.Committing, sidecar.State);
        Assert.Equal(committed, sidecar.FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(committed));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Directory.GetFiles(harness.Folder, "*_RECOVERED.wav"));
    }

    [Fact]
    public async Task CrashBeforeAnyReceiptPersistence_LeavesTheVerifiedPartRecoverable()
    {
        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true);
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "receipts-before") throw new IOException("simulated crash before receipts");
        });

        Assert.Empty(WavFiles(harness.Folder));
        var part = Assert.Single(PartFiles(harness.Folder));
        Assert.Single(Sidecars(harness.Folder));

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Single(report.Recovered);
        var recovered = Assert.Single(Directory.GetFiles(harness.Folder, "*_RECOVERED.wav"));
        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(recovered, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(part));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterWriterCompletion_LeavesACompletePartForRecovery()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "writer-completed") throw new IOException("simulated crash after WAV completion");
        });

        var part = Assert.Single(PartFiles(harness.Folder));
        Assert.True(new FileInfo(part).Length > 0);

        var recovery = NewRecovery(harness, out var history, out var journal);
        Assert.Single(recovery.RecoverAll().Recovered);
        Assert.Single(history.Snapshot());
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CollisionResolvedWav_WithCentralStoresUnavailable_SidecarNamesTheExactCommittedPath()
    {
        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true);
        using var engine = harness.Engine;
        string? occupied = null;
        engine.TargetReservedHook = target =>
        {
            occupied = target.FinalPath;
            File.WriteAllText(target.FinalPath, "pre-existing user file");
        };

        await RecordAndStop(engine, stage =>
        {
            if (stage == "renamed") throw new IOException("simulated crash after collision rename");
        });

        Assert.NotNull(occupied);
        Assert.Equal("pre-existing user file", File.ReadAllText(occupied!));
        var committed = Assert.Single(WavFiles(harness.Folder), p => !string.Equals(p, occupied, StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith("_001.wav", committed, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(committed, ReadSingleSidecar(harness.Folder).FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Equal("pre-existing user file", File.ReadAllText(occupied!));
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task DisconnectedRecordingFolder_KeepsTheTransactionThenRecoversAfterReconnect()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "journal-committing") throw new IOException("simulated crash before rename");
        });

        Assert.Single(PartFiles(harness.Folder));
        Assert.Single(new RecordingJournal(harness.Paths.JournalPath).Snapshot());

        var offline = harness.Folder + ".offline";
        Directory.Move(harness.Folder, offline);
        try
        {
            var first = NewRecovery(harness, out _, out var journalWhileOffline);
            var offlineReport = first.RecoverAll();
            Assert.Empty(offlineReport.Recovered);
            Assert.Single(journalWhileOffline.Snapshot());
        }
        finally
        {
            Directory.Move(offline, harness.Folder);
        }

        var second = NewRecovery(harness, out var history, out var journal);
        Assert.Single(second.RecoverAll().Recovered);
        Assert.Single(history.Snapshot());
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterHistoryPersistence_DoesNotDuplicateOrLoseTheEntry()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "history") throw new IOException("simulated crash after History persistence");
        });

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(new RecordingJournal(harness.Paths.JournalPath).Snapshot());

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task SegmentRotation_ProducesTwoVerifiedIndexedSegments()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        engine.SegmentLimitBytesOverride = 128 * 1024;

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromSeconds(2.0));
        await engine.StopAsync();
        Assert.Equal(RecordingState.Idle, engine.State);

        Assert.Equal(2, WavFiles(harness.Folder).Length);
        Assert.Empty(PartFiles(harness.Folder));
        Assert.Equal(2, harness.History.Snapshot().Count);
        Assert.Empty(new RecordingJournal(harness.Paths.JournalPath).Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task DeferredWriterFinalization_ReconcilesOnceWithoutDuplicateEvents()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        engine.WriterJoinTimeout = TimeSpan.Zero;

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));
        await engine.StopAsync();
        await WaitUntil(() => engine.State == RecordingState.Idle, timeoutMs: 10000);

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(harness.History.Snapshot());
        Assert.Empty(new RecordingJournal(harness.Paths.JournalPath).Snapshot());
        Assert.Empty(Sidecars(harness.Folder));

        NewRecovery(harness, out var history, out var journal).RecoverAll();
        Assert.Single(history.Snapshot());
        Assert.Equal(committed, history.Snapshot()[0].Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task UnrelatedPositiveLengthMp3_IsRejectedAndTheVerifiedWavIsKept()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "collide");
        var wavPath = stem + ".wav";
        using (var writer = WavStreamWriter.CreateNew(wavPath, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond / 2]);
            writer.Complete();
        }

        var mp3Path = stem + ".mp3";
        var garbage = new byte[4096];
        new Random(5).NextBytes(garbage);
        File.WriteAllBytes(mp3Path, garbage);
        var partPath = stem + ".wav.part";
        harness.Journal.Add(new JournalEntry
        {
            PartPath = partPath,
            MetaPath = stem + ".wav" + FileNamer.MetaSuffix,
            State = JournalStates.Published,
            Format = "MP3",
            FinalPath = mp3Path,
            IntermediatePath = wavPath,
            StartedUtc = DateTime.UtcNow,
            DurationSeconds = 0.5,
        });

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(wavPath, indexed.Path, ignoreCase: true);
        Assert.Equal(garbage, File.ReadAllBytes(mp3Path));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public void Mp3DecoderUnavailable_FallsBackToTheVerifiedWavAndNeverDeletesTheMp3()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "decoder-gone");
        var wavPath = stem + ".wav";
        using (var writer = WavStreamWriter.CreateNew(wavPath, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond / 2]);
            writer.Complete();
        }

        var mp3Path = stem + ".mp3";
        File.WriteAllBytes(mp3Path, new byte[2048]);
        harness.Journal.Add(new JournalEntry
        {
            PartPath = stem + ".wav.part",
            MetaPath = stem + ".wav" + FileNamer.MetaSuffix,
            State = JournalStates.Published,
            Format = "MP3",
            FinalPath = mp3Path,
            IntermediatePath = wavPath,
            StartedUtc = DateTime.UtcNow,
            DurationSeconds = 0.5,
        });

        var recovery = NewRecovery(harness, out var history, out var journal, verifyMp3: (_, _) => false);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(wavPath, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(mp3Path));
        Assert.Empty(journal.Snapshot());
    }

    // ------------------------------------------------------------ MP3 transaction identity

    [Fact]
    public async Task BothCentralStoresUnavailable_Mp3Transaction_RecoversVerifiedMp3AndRemovesTheWav()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true, format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        Assert.Single(WavFiles(harness.Folder));
        var sidecar = ReadSingleSidecar(harness.Folder);
        Assert.Equal(JournalStates.Published, sidecar.State);
        Assert.Equal("MP3", sidecar.OutputFormat);
        Assert.Equal(mp3, sidecar.FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(mp3, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(mp3));
        Assert.Empty(WavFiles(harness.Folder));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterVerifiedMp3Publication_ReconcilesMp3AndCleansTheWav()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "mp3-encoded") throw new IOException("simulated crash after MP3 publication");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var sidecar = ReadSingleSidecar(harness.Folder);
        Assert.Equal(JournalStates.Encoding, sidecar.State);
        Assert.Equal(mp3, sidecar.FinalPath, ignoreCase: true);
        Assert.Equal(wav, sidecar.IntermediatePath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(mp3, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(mp3));
        Assert.Empty(WavFiles(harness.Folder));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterMp3IndexingBeforeJournalUpdate_DoesNotDuplicateOrLoseTheMp3()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "mp3-history") throw new IOException("simulated crash after MP3 indexing");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var onDiskIndex = new HistoryStore(harness.Paths.HistoryPath);
        onDiskIndex.Load();
        Assert.Contains(onDiskIndex.Snapshot(), e => string.Equals(e.Path, mp3, StringComparison.OrdinalIgnoreCase));

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Single(history.Snapshot());
        Assert.Equal(mp3, history.Snapshot()[0].Path, ignoreCase: true);
        Assert.Empty(WavFiles(harness.Folder));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task Mp3FailureDuringJournalAndHistoryOutage_KeepsBothFilesAndACommittedClaim()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(readOnlyHistory: true, readOnlyJournal: true, format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var sidecar = ReadSingleSidecar(harness.Folder);
        Assert.Equal("MP3", sidecar.OutputFormat);
        Assert.Equal(mp3, sidecar.FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(mp3, indexed.Path, ignoreCase: true);
        Assert.False(File.Exists(wav));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task IntermediateWavCleanupFailure_KeepsBothFilesUntilARetryCanRemoveTheWav()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        FileStream? hold = null;
        engine.CommitStageHook = stage =>
        {
            if (stage == "history")
            {
                var wav = WavFiles(harness.Folder).Single();
                hold = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        };

        try
        {
            Assert.True(await engine.StartAsync());
            await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(120));
            await engine.StopAsync();
            Assert.Equal(RecordingState.Idle, engine.State);
        }
        finally
        {
            hold?.Dispose();
        }

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.True(File.Exists(wav));
        var onDisk = new HistoryStore(harness.Paths.HistoryPath);
        onDisk.Load();
        Assert.Contains(onDisk.Snapshot(), e => string.Equals(e.Path, mp3, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(onDisk.Snapshot(), e => string.Equals(e.Path, wav, StringComparison.OrdinalIgnoreCase));

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Single(history.Snapshot());
        Assert.Equal(mp3, history.Snapshot()[0].Path, ignoreCase: true);
        Assert.False(File.Exists(wav));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task CollisionResolvedMp3_IsReservedInTheReceiptsBeforeEncoding()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(readOnlyHistory: true, format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        string? occupied = null;
        engine.TargetReservedHook = target =>
        {
            occupied = Path.ChangeExtension(target.FinalPath, ".mp3");
            File.WriteAllText(occupied, "pre-existing user mp3");
        };

        await RecordAndStop(engine, stage =>
        {
            if (stage == "mp3-reserved")
            {
                var metadata = ReadSingleSidecar(harness.Folder);
                Assert.Equal("MP3", metadata.OutputFormat);
                Assert.EndsWith("_001.mp3", metadata.FinalPath, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(JournalStates.Encoding, metadata.State);
            }
        });

        Assert.NotNull(occupied);
        Assert.Equal("pre-existing user mp3", File.ReadAllText(occupied!));
        var committed = Assert.Single(Mp3Files(harness.Folder), p => !string.Equals(p, occupied, StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith("_001.mp3", committed, StringComparison.OrdinalIgnoreCase);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.Equal("pre-existing user mp3", File.ReadAllText(occupied!));
        Assert.Empty(WavFiles(harness.Folder));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task EncodingFailure_KeepsTheWavAndRetiresTheTransaction()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        engine.Mp3EncodeHook = (_, _, _) => "simulated encoder failure";
        await RecordAndStop(engine, hook: null);

        Assert.Empty(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(harness.History.Snapshot());
        Assert.Equal(wav, harness.History.Snapshot()[0].Path, ignoreCase: true);
        Assert.Empty(new RecordingJournal(harness.Paths.JournalPath).Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task PublishedMp3VerificationFailure_KeepsTheWavAndNeverIndexesTheMp3()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        engine.Mp3EncodeHook = (_, _, _) => null;
        engine.Mp3VerifyHook = (_, _) => (false, "simulated decoder refusal");
        await RecordAndStop(engine, hook: null);

        Assert.Empty(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.Equal(wav, Assert.Single(harness.History.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(new RecordingJournal(harness.Paths.JournalPath).Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public void ValidButUnrelatedMp3Sibling_IsRejectedByDurationAndTheWavIsIndexed()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var otherWav = Path.Combine(Root, "other-source.wav");
        using (var writer = WavStreamWriter.CreateNew(otherWav, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond / 2]);
            writer.Complete();
        }

        var stem = Path.Combine(harness.Folder, "claimed");
        var wavPath = stem + ".wav";
        using (var writer = WavStreamWriter.CreateNew(wavPath, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond * 20]);
            writer.Complete();
        }

        var mp3Path = stem + ".mp3";
        Assert.True(Mp3Encoder.TryEncode(otherWav, mp3Path, 96, NullLog.Instance, out var encodeError), encodeError);
        var mp3Bytes = File.ReadAllBytes(mp3Path);

        harness.Journal.Add(new JournalEntry
        {
            PartPath = stem + ".wav.part",
            MetaPath = stem + ".wav" + FileNamer.MetaSuffix,
            State = JournalStates.Published,
            Format = "MP3",
            FinalPath = mp3Path,
            IntermediatePath = wavPath,
            StartedUtc = DateTime.UtcNow,
            DurationSeconds = 20,
        });

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(wavPath, indexed.Path, ignoreCase: true);
        Assert.Equal(mp3Bytes, File.ReadAllBytes(mp3Path));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task ProcessKill_ImmediatelyAfterRename_RecoversTheCommittedFileOnTheNextLaunch()
    {
        var harness = CreateHarness();
        var harnessDll = LocateCrashHarness();
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var startInfo = new System.Diagnostics.ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(harnessDll);
        startInfo.ArgumentList.Add(Root);
        startInfo.ArgumentList.Add("renamed");

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            await process.WaitForExitAsync(timeout.Token);
        }

        var stdout = await stdoutTask;
        _ = await stderrTask;

        Assert.Contains("STAGE:renamed", stdout, StringComparison.Ordinal);
        Assert.NotEqual(0, process.ExitCode);

        var committed = Assert.Single(WavFiles(harness.Folder));
        Assert.Empty(PartFiles(harness.Folder));
        var sidecar = ReadSingleSidecar(harness.Folder);
        Assert.Equal(JournalStates.Committing, sidecar.State);
        Assert.Equal(committed, sidecar.FinalPath, ignoreCase: true);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        var indexed = Assert.Single(history.Snapshot());
        Assert.Equal(committed, indexed.Path, ignoreCase: true);
        Assert.True(File.Exists(committed));
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(journal.Snapshot());
    }

    private static string LocateCrashHarness()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FastVRecorder.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var debug = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        var configuration = debug ? "Debug" : "Release";
        var path = Path.Combine(directory!.FullName, "tests", "FastVRecorder.CrashHarness", "bin",
            configuration, "net10.0-windows", "FastVRecorder.CrashHarness.dll");
        Assert.True(File.Exists(path), "crash harness was not built: " + path);
        return path;
    }
}
