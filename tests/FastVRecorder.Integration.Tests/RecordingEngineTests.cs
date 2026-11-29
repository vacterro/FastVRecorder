using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Infrastructure.Audio;
using FastVRecorder.Infrastructure.Recording;
using Xunit;
using Xunit.Abstractions;

namespace FastVRecorder.Integration.Tests;

public sealed class RecordingEngineTests : TempDirectoryTest
{
    private readonly ITestOutputHelper _output;

    public RecordingEngineTests(ITestOutputHelper output) => _output = output;

    private static readonly SourceFormat Source = new(48000, 1, 16, IsFloat: false);

    private sealed record Harness(
        PortableRoot Paths,
        AppSettings Settings,
        RecordingEngine Engine,
        HistoryStore History,
        RecordingJournal Journal,
        string Folder);

    private Harness CreateHarness(FakeCaptureFactory? factory = null, string folder = "Recordings")
    {
        var paths = new PortableRoot(Root);
        var settings = new AppSettings();
        settings.Recording.Format = OutputFormat.Wav;
        settings.Recording.Preset = QualityPreset.Custom;
        settings.Recording.SampleRate = 48000;
        settings.Recording.Channels = 1;
        settings.Recording.Encoding = SampleEncoding.Pcm16;
        settings.Files.RecordingFolder = folder;
        settings.Advanced.RecoveryFlushSeconds = 0.5;
        settings.Advanced.LowDiskSpaceMb = 10;

        var history = new HistoryStore(paths.HistoryPath);
        history.Load();
        var journal = new RecordingJournal(paths.JournalPath);
        var namer = new FileNamer(new InMemoryCounterStore());
        var engine = new RecordingEngine(
            paths,
            factory ?? new FakeCaptureFactory(Source),
            namer,
            history,
            journal,
            NullLog.Instance,
            () => settings);

        return new Harness(paths, settings, engine, history, journal, paths.ResolveRecordingFolder(settings.Files.RecordingFolder));
    }

    [Fact]
    public async Task StartStop_SavesVerifiedWaveAndHistory()
    {
        var harness = CreateHarness();
        var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Engine.Completed += (_, e) => completed.TrySetResult(e);

        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        Assert.Equal(RecordingState.Recording, engine.State);

        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));
        await engine.StopAsync();
        await engine.StopAsync();

        Assert.Equal(RecordingState.Idle, engine.State);
        var eventArgs = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var files = Directory.GetFiles(harness.Folder, "*.wav");
        Assert.Single(files);
        Assert.Equal(files[0], eventArgs.FilePath);
        Assert.Equal(RecordingOutcome.Success, eventArgs.Outcome);
        Assert.False(string.IsNullOrEmpty(eventArgs.SessionId));
        var dataBytes = new FileInfo(files[0]).Length - WavHeader.HeaderLength(TargetFormat.Standard);
        Assert.True(dataBytes > 0);
        Assert.True(WavVerifier.Verify(files[0], TargetFormat.Standard, dataBytes, out var error), error);

        Assert.Empty(Directory.GetFiles(harness.Folder, "*.part"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.recovery.json"));

        var history = harness.History.Snapshot();
        Assert.Single(history);
        Assert.Equal("WAV", history[0].Format);
        Assert.True(history[0].DurationSeconds > 0.1);
        Assert.Equal(files[0], history[0].Path);
        Assert.Empty(harness.Journal.Snapshot());
    }

    [Fact]
    public async Task EnginePreservesTheInputSignalInsteadOfWritingSilence()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(300));
        await engine.StopAsync();

        var file = Directory.GetFiles(harness.Folder, "*.wav").Single();
        var bytes = File.ReadAllBytes(file);
        var peak = 0;
        for (var i = 44; i + 1 < bytes.Length; i += 2)
        {
            var sample = (short)(bytes[i] | (bytes[i + 1] << 8));
            var magnitude = Math.Abs((int)sample);
            if (magnitude > peak) peak = magnitude;
        }

        Assert.True(peak > 1000, $"recorded peak was {peak}; the engine lost the signal");
    }

    [Fact]
    public async Task QueueOverflow_IsPartialSavedWithHistoryNote()
    {
        var harness = CreateHarness();
        harness.Engine.QueueCapacityBytesOverride = 4096;
        var slept = 0;
        harness.Engine.WriterLoopHook = () =>
        {
            if (Interlocked.Exchange(ref slept, 1) == 0) Thread.Sleep(300);
        };
        var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Engine.Completed += (_, e) => completed.TrySetResult(e);

        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await Task.Delay(700);
        await engine.StopAsync();

        var eventArgs = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RecordingOutcome.PartialSaved, eventArgs.Outcome);
        Assert.Contains("dropped", eventArgs.Note ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(harness.History.Snapshot(), entry =>
            entry.Note is not null && entry.Note.Contains("dropped", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConcurrentStarts_ProduceOnlyOneRecording()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;

        var results = await Task.WhenAll(engine.StartAsync(), engine.StartAsync());

        Assert.Single(results, r => r);
        Assert.Equal(RecordingState.Recording, engine.State);
        await engine.StopAsync();
        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
    }

    [Fact]
    public async Task ConcurrentStops_AreSafeAndFinalizeOnce()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(80));

        await Task.WhenAll(engine.StopAsync(), engine.StopAsync());

        Assert.Equal(RecordingState.Idle, engine.State);
        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.part"));
    }

    [Fact]
    public async Task PauseFreezesElapsedAndResumeContinues()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));

        Assert.True(await engine.TogglePauseAsync());
        Assert.Equal(RecordingState.Paused, engine.State);
        await Task.Delay(120); // let queued audio drain
        var pausedAt = engine.Elapsed;
        await Task.Delay(220);
        Assert.True(engine.Elapsed - pausedAt < TimeSpan.FromMilliseconds(60),
            $"elapsed grew while paused: {engine.Elapsed - pausedAt}");

        Assert.True(await engine.TogglePauseAsync());
        Assert.Equal(RecordingState.Recording, engine.State);
        await WaitUntil(() => engine.Elapsed > pausedAt + TimeSpan.FromMilliseconds(60));
        await engine.StopAsync();

        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
    }

    [Fact]
    public async Task MissingMicrophone_FailsCleanlyWithoutLeavingParts()
    {
        var harness = CreateHarness(new FakeCaptureFactory(Source, fail: true));
        using var engine = harness.Engine;
        var errorRaised = false;
        engine.Error += (_, _) => errorRaised = true;

        Assert.False(await engine.StartAsync());

        Assert.True(errorRaised);
        Assert.Equal(RecordingState.Idle, engine.State);
        Assert.False(string.IsNullOrWhiteSpace(engine.LastError));
        Assert.Empty(Directory.GetFiles(Root, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UnavailableFolder_FailsWithClearError()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "Recordings"), "not a folder");
        var harness = CreateHarness(folder: "Recordings");
        using var engine = harness.Engine;

        Assert.False(await engine.StartAsync());
        Assert.Contains("folder", engine.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    [Fact]
    public async Task ActivePart_IsRecognizedWhileRecordingAndReleasedAfterStop()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => Directory.GetFiles(harness.Folder, "*.wav.part").Length == 1);

        var part = Directory.GetFiles(harness.Folder, "*.wav.part").Single();
        Assert.True(engine.IsPartActive(part));

        await engine.StopAsync();
        Assert.False(engine.IsPartActive(part));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav.part"));
    }

    [Fact]
    public async Task RecoveryScan_DoesNotBlockRecording()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;

        engine.BeginRecoveryScan();
        Assert.Equal(RecordingState.Recovering, engine.State);
        Assert.True(await engine.StartAsync());
        Assert.Equal(RecordingState.Recording, engine.State);

        // A scan that finishes while a session is active must not clobber that session.
        engine.EndRecoveryScan();
        Assert.Equal(RecordingState.Recording, engine.State);

        await engine.StopAsync();
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    [Fact]
    public async Task Mp3_WhenMediaFoundationIsAvailable_ProducesMp3AndKeepsHistory()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        harness.Settings.Recording.Format = OutputFormat.Mp3;
        harness.Settings.Recording.Mp3BitrateKbps = 96;
        using var engine = harness.Engine;

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(250));
        await engine.StopAsync();

        var mp3 = Directory.GetFiles(harness.Folder, "*.mp3");
        Assert.Single(mp3);
        Assert.True(new FileInfo(mp3[0]).Length > 256);
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Equal("MP3", harness.History.Snapshot().Single().Format);
    }

    [Fact]
    public async Task StorageFailure_ReportsPartialSavedAndKeepsTheWav()
    {
        var factory = new FakeCaptureFactory(Source);
        var harness = CreateHarness(factory);
        using var engine = harness.Engine;
        var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Completed += (_, e) => completed.TrySetResult(e);

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));
        factory.Last!.Fail(new IOException("device disconnected during recording"));

        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RecordingOutcome.PartialSaved, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Note));
        Assert.True(File.Exists(result.FilePath));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav.part"));
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    [Fact]
    public async Task StopWithoutAudio_ReportsCancelledNoAudioAndNoFile()
    {
        var factory = new FakeCaptureFactory(Source, emitData: false);
        var harness = CreateHarness(factory);
        using var engine = harness.Engine;
        var failed = new TaskCompletionSource<RecordingErrorEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Error += (_, e) => failed.TrySetResult(e);

        Assert.True(await engine.StartAsync());
        await engine.StopAsync();

        var result = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RecordingOutcome.CancelledNoAudio, result.Outcome);
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    [Fact]
    public async Task WriterTimeout_DoesNotFinalizeOrAllowANewSessionUntilItExits()
    {
        var factory = new FakeCaptureFactory(Source);
        var harness = CreateHarness(factory);
        using var engine = harness.Engine;
        engine.WriterJoinTimeout = TimeSpan.FromMilliseconds(200);
        using var release = new ManualResetEventSlim(false);
        engine.WriterLoopHook = () => release.Wait();
        var completed = false;
        var failed = new TaskCompletionSource<RecordingErrorEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        engine.Completed += (_, _) => completed = true;
        engine.Error += (_, e) =>
        {
            // The blocked StartAsync below deliberately reports a non-fatal refusal; only the
            // session's terminal error may be counted once.
            if (e.IsFatal)
            {
                Interlocked.Increment(ref failures);
            }
            failed.TrySetResult(e);
        };

        Assert.True(await engine.StartAsync());
        await Task.Delay(100);
        await engine.StopAsync();

        Assert.Equal(RecordingState.Error, engine.State);
        Assert.False(completed);
        var failure = await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RecordingOutcome.FailedRecoverable, failure.Outcome);
        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav.part"));
        Assert.False(await engine.StartAsync());

        release.Set();
        await WaitUntil(() => engine.State == RecordingState.Idle);
        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav.part"));
        Assert.False(completed);
        Assert.Equal(1, Volatile.Read(ref failures));
        var entry = Assert.Single(harness.History.Snapshot());
        Assert.Equal("WAV", entry.Format);
        Assert.False(string.IsNullOrWhiteSpace(entry.Note));
    }

    [Fact]
    public async Task RapidSessions_HaveUniqueIdsAndSuccessOutcome()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        var ids = new List<string>();

        for (var i = 0; i < 3; i++)
        {
            var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<RecordingCompletedEventArgs> handler = (_, e) => completed.TrySetResult(e);
            engine.Completed += handler;
            Assert.True(await engine.StartAsync());
            await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(80));
            await engine.StopAsync();
            var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            engine.Completed -= handler;
            Assert.Equal(RecordingOutcome.Success, result.Outcome);
            ids.Add(result.SessionId);
        }

        Assert.Equal(3, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, Directory.GetFiles(harness.Folder, "*.wav").Length);
    }

    // -------------------------------------------- WAVE E: writability probe ownership

    [Fact]
    public async Task WritabilityProbeReplacement_SurvivesStartAndRecording()
    {
        var harness = CreateHarness();
        var replacement = new byte[] { 0x71, 0x72 };
        string? probePath = null;
        RecordingEngine.WritabilityProbeHook.Value = path =>
        {
            probePath = path;
            File.Delete(path);
            File.WriteAllBytes(path, replacement);
        };

        var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Engine.Completed += (_, e) => completed.TrySetResult(e);
        try
        {
            using var engine = harness.Engine;
            Assert.True(await engine.StartAsync());
            await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(80));
            await engine.StopAsync();
            var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RecordingOutcome.Success, result.Outcome);
        }
        finally
        {
            RecordingEngine.WritabilityProbeHook.Value = null;
        }

        Assert.NotNull(probePath);
        Assert.True(File.Exists(probePath));
        Assert.Equal(replacement, File.ReadAllBytes(probePath!));
    }

    [Fact]
    public async Task SuccessfulRecording_LeavesNoProbeOrEncoderResidue()
    {
        var harness = CreateHarness();
        var completed = new TaskCompletionSource<RecordingCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Engine.Completed += (_, e) => completed.TrySetResult(e);

        using var engine = harness.Engine;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(80));
        await engine.StopAsync();
        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RecordingOutcome.Success, result.Outcome);
        Assert.Empty(Directory.GetFiles(harness.Folder, ".fvr-write-*"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.tmp-*"));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMilliseconds = 5000)
    {
        var started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMilliseconds)
            {
                throw new TimeoutException("Condition was not reached in time.");
            }

            await Task.Delay(20);
        }
    }
}
