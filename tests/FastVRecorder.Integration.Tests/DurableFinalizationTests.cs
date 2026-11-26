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

namespace FastVRecorder.Integration.Tests;

/// <summary>
/// Crash injection against the real finalization ordering: a committed file must survive, be
/// discoverable on the next launch, be indexed exactly once, and never leave a false claim that
/// nothing was saved.
/// </summary>
public sealed class DurableFinalizationTests : TempDirectoryTest
{
    private static readonly SourceFormat Source = new(48000, 1, 16, IsFloat: false);

    private sealed record Harness(
        PortableRoot Paths,
        AppSettings Settings,
        RecordingEngine Engine,
        HistoryStore History,
        RecordingJournal Journal,
        string Folder);

    private Harness CreateHarness(bool readOnlyHistory = false, bool readOnlyJournal = false)
    {
        var paths = new PortableRoot(Root);
        var settings = new AppSettings();
        settings.Recording.Format = OutputFormat.Wav;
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

    private static RecoveryService NewRecovery(Harness harness, out HistoryStore history, out RecordingJournal journal)
    {
        history = new HistoryStore(harness.Paths.HistoryPath);
        history.Load();
        journal = new RecordingJournal(harness.Paths.JournalPath);
        return new RecoveryService(harness.Paths, journal, history, NullLog.Instance, () => harness.Settings);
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
}
