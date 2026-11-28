using System.Security.Cryptography;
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
/// Transaction-identity and receipt-generation convergence: an MP3 authorizes WAV deletion only
/// after its exact encoded bytes are bound to the transaction, journal and sidecar generations are
/// reconciled by revision, and every unfinished cleanup stays actionable and idempotent.
/// </summary>
public sealed class TransactionReceiptConvergenceTests : TempDirectoryTest
{
    private readonly ITestOutputHelper _output;

    public TransactionReceiptConvergenceTests(ITestOutputHelper output) => _output = output;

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

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMs) throw new TimeoutException("condition was not met");
            await Task.Delay(15);
        }
    }

    private static async Task RecordAndStop(RecordingEngine engine, Action<string>? hook)
    {
        engine.CommitStageHook = hook;
        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(160));
        await engine.StopAsync();
        Assert.Equal(RecordingState.Idle, engine.State);
    }

    private static string[] WavFiles(string folder) => Directory.GetFiles(folder, "*.wav");
    private static string[] Mp3Files(string folder) => Directory.GetFiles(folder, "*.mp3");
    private static string[] Sidecars(string folder) => Directory.GetFiles(folder, "*.recovery.json");

    private static long WriteWav(string path, double seconds, int seed, TargetFormat? format = null)
    {
        if (File.Exists(path)) File.Delete(path);
        var f = format ?? TargetFormat.Standard;
        var frames = Math.Max(1, (int)Math.Round(f.SampleRate * seconds));
        var data = new byte[frames * f.BlockAlign];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 37 + seed * 101) & 0xFF);
        }

        using var writer = WavStreamWriter.CreateNew(path, f, data.Length + f.BlockAlign);
        writer.Write(data);
        writer.Complete();
        return data.Length;
    }

    private static void WriteWavExact(string path, long dataBytes, int seed)
    {
        if (File.Exists(path)) File.Delete(path);
        var data = new byte[dataBytes];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 53 + seed * 97) & 0xFF);
        }

        using var writer = WavStreamWriter.CreateNew(path, TargetFormat.Standard, dataBytes + 2);
        writer.Write(data);
        writer.Complete();
    }

    private static string PcmHash(string wavPath)
    {
        var offset = WavHeader.DataOffsetOf(wavPath);
        var length = new FileInfo(wavPath).Length - offset;
        return AudioIdentity.TryPcmSha256(wavPath, offset, length)
               ?? throw new InvalidOperationException("pcm hash unavailable for " + wavPath);
    }

    private static string? EncodeMp3(string wavPath, string mp3Path)
    {
        if (!Mp3Encoder.IsAvailable) return null;
        return Mp3Encoder.TryEncode(wavPath, mp3Path, 96, NullLog.Instance, out var sha, out _) ? sha : null;
    }

    private static string WriteSidecar(
        string folder,
        string stem,
        string partPath,
        string finalPath,
        string state,
        string format,
        string? intermediatePath,
        long revision,
        string? sourceWavSha256,
        string? encodedSha256,
        double durationSeconds,
        string? recordingId = null,
        string fileName = null!)
    {
        var path = Path.Combine(folder, fileName ?? stem + ".wav" + FileNamer.MetaSuffix);
        var metadata = new RecoveryMetadata
        {
            SchemaVersion = RecoveryMetadata.CurrentSchemaVersion,
            RecordingId = recordingId ?? Guid.NewGuid().ToString("N"),
            Revision = revision,
            BaseName = stem,
            IntendedOutputPath = finalPath,
            PartPath = partPath,
            Format = "Pcm16",
            OutputFormat = format,
            State = state,
            FinalPath = finalPath,
            IntermediatePath = intermediatePath,
            DurationSeconds = durationSeconds,
            SizeBytes = File.Exists(finalPath) ? new FileInfo(finalPath).Length : null,
            SourceWavSha256 = sourceWavSha256,
            EncodedSha256 = encodedSha256,
            SampleRate = 48000,
            Channels = 1,
            BitsPerSample = 16,
            BlockAlign = 2,
            ByteRate = 96000,
            StartedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);
        return path;
    }

    private static JournalEntry JournalClaim(
        string partPath,
        string state,
        string format,
        string finalPath,
        string? intermediatePath,
        long revision,
        string? sourceWavSha256,
        string? encodedSha256,
        double durationSeconds,
        string? transactionId = null) => new()
    {
        PartPath = partPath,
        TransactionId = transactionId ?? Guid.NewGuid().ToString("N"),
        Revision = revision,
        MetaPath = Path.ChangeExtension(partPath, null) + FileNamer.MetaSuffix,
        State = state,
        Format = format,
        FinalPath = finalPath,
        IntermediatePath = intermediatePath,
        DurationSeconds = durationSeconds,
        SourceWavSha256 = sourceWavSha256,
        EncodedSha256 = encodedSha256,
        StartedUtc = DateTime.UtcNow,
    };

    // ------------------------------------------------------------ Wave A: content identity

    [Fact]
    public void SameDurationSameLengthUnrelatedMp3IsRejectedAndTheWavIsIndexed()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var genuineWav = Path.Combine(Root, "genuine-source.wav");
        WriteWav(genuineWav, 1.0, seed: 1);
        var genuineMp3 = Path.Combine(Root, "genuine.mp3");
        var genuineSha = EncodeMp3(genuineWav, genuineMp3);
        Assert.NotNull(genuineSha);

        var unrelatedWav = Path.Combine(Root, "unrelated-source.wav");
        WriteWav(unrelatedWav, 1.0, seed: 2);
        var unrelatedMp3 = Path.Combine(Root, "unrelated.mp3");
        Assert.NotNull(EncodeMp3(unrelatedWav, unrelatedMp3));

        var stem = Path.Combine(harness.Folder, "claimed");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 3);
        var mp3Path = stem + ".mp3";
        File.Copy(unrelatedMp3, mp3Path, overwrite: false);
        Assert.Equal(new FileInfo(genuineMp3).Length, new FileInfo(mp3Path).Length);
        var unrelatedBytes = File.ReadAllBytes(mp3Path);

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "MP3", mp3Path, wavPath,
            revision: 3, sourceWavSha256: PcmHash(wavPath), encodedSha256: genuineSha, durationSeconds: 1.0));

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();

        Assert.Equal(wavPath, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Equal(unrelatedBytes, File.ReadAllBytes(mp3Path));
        Assert.True(File.Exists(wavPath));
        Assert.Empty(journal.Snapshot());
        Assert.DoesNotContain(report.Recovered, r => r.Format == "MP3");
    }

    [Fact]
    public void UnrelatedMp3WithinTheDurationToleranceIsNotAdopted()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var unrelatedWav = Path.Combine(Root, "tolerance-source.wav");
        WriteWav(unrelatedWav, 2.5, seed: 4);
        var unrelatedMp3 = Path.Combine(Root, "tolerance.mp3");
        Assert.NotNull(EncodeMp3(unrelatedWav, unrelatedMp3));

        var stem = Path.Combine(harness.Folder, "tolerated");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 5);
        var mp3Path = stem + ".mp3";
        File.Copy(unrelatedMp3, mp3Path);
        var mp3Bytes = File.ReadAllBytes(mp3Path);

        // Legacy receipt: no encoded identity at all.
        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "MP3", mp3Path, wavPath,
            revision: 2, sourceWavSha256: null, encodedSha256: null, durationSeconds: 1.0));

        NewRecovery(harness, out var history, out var journal).RecoverAll();

        Assert.Equal(wavPath, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Equal(mp3Bytes, File.ReadAllBytes(mp3Path));
        Assert.True(File.Exists(wavPath));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public void ReplacementWavWithMatchingDurationAndFormatIsRejectedAndTheReceiptKept()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "replaced");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 6);
        var genuineSha = PcmHash(wavPath);

        // A same-length, same-format replacement with different samples.
        WriteWav(wavPath, 1.0, seed: 7);
        var replacementBytes = File.ReadAllBytes(wavPath);

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 2, sourceWavSha256: genuineSha, encodedSha256: null, durationSeconds: 1.0));

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();

        Assert.Empty(history.Snapshot());
        Assert.Single(journal.Snapshot());
        Assert.Equal(replacementBytes, File.ReadAllBytes(wavPath));
        Assert.Contains(report.Failed, f => f.Path == stem + ".wav.part");
    }

    [Fact]
    public void LegacyMp3ReceiptWithoutEncodedIdentityKeepsBothFilesAndIndexesTheWav()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "legacy");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 8);
        var mp3Path = stem + ".mp3";
        Assert.NotNull(EncodeMp3(wavPath, mp3Path));
        var mp3Bytes = File.ReadAllBytes(mp3Path);

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "MP3", mp3Path, wavPath,
            revision: 1, sourceWavSha256: null, encodedSha256: null, durationSeconds: 1.0));

        NewRecovery(harness, out var history, out var journal).RecoverAll();

        Assert.Equal(wavPath, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Equal(mp3Bytes, File.ReadAllBytes(mp3Path));
        Assert.True(File.Exists(wavPath));
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public async Task CrashAfterDurableEncodedIdentityBeforeRenameKeepsTheWav()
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
            if (stage == "mp3-identity") throw new IOException("simulated crash before the MP3 rename");
        });

        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.Empty(Mp3Files(harness.Folder));
        var sidecar = RecoverySidecar.TryRead(Assert.Single(Sidecars(harness.Folder)), out _);
        Assert.NotNull(sidecar);
        Assert.Equal(JournalStates.Encoding, sidecar!.State);
        Assert.False(string.IsNullOrWhiteSpace(sidecar.EncodedSha256));
        Assert.Equal(PcmHash(wav), sidecar.SourceWavSha256);
        Assert.Equal(sidecar.EncodedSha256, Assert.Single(harness.Journal.Snapshot()).EncodedSha256);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(wav, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(Mp3Files(harness.Folder));
        Assert.True(File.Exists(wav));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task CrashAfterMp3RenameLeavesTheEncodedIdentityBoundToTheTransaction()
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
            if (stage == "mp3-encoded") throw new IOException("simulated crash immediately after the MP3 rename");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var sidecar = RecoverySidecar.TryRead(Assert.Single(Sidecars(harness.Folder)), out _);
        Assert.NotNull(sidecar);
        Assert.Equal(AudioIdentity.TryFileSha256(mp3), sidecar!.EncodedSha256);
        Assert.Equal(PcmHash(wav), sidecar.SourceWavSha256);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();

        Assert.Equal(mp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(wav));
        Assert.True(File.Exists(mp3));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task CrashAfterMp3IndexingBeforeWavDeletionFinishesOnRecovery()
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
            if (stage == "wav-cleanup-before") throw new IOException("simulated crash before WAV cleanup");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.Single(Sidecars(harness.Folder));
        Assert.Single(new RecordingJournal(harness.Paths.JournalPath).Snapshot());

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(mp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(wav));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task CrashAfterWavDeletionBeforeHistoryRemovalRetriesTheHistoryCleanup()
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
            if (stage == "wav-deleted") throw new IOException("simulated crash after WAV deletion");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        Assert.Empty(WavFiles(harness.Folder));
        var onDisk = new HistoryStore(harness.Paths.HistoryPath);
        onDisk.Load();
        Assert.Equal(2, onDisk.Snapshot().Count);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(mp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task SubstitutedIntermediateWavIsNeverDeleted()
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
            if (stage == "mp3-indexed") throw new IOException("simulated crash after MP3 indexing");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var length = new FileInfo(wav).Length;
        var dataBytes = length - WavHeader.HeaderLength(TargetFormat.Standard);
        WriteWavExact(wav, dataBytes, seed: 77);
        Assert.Equal(length, new FileInfo(wav).Length);
        var substituteBytes = File.ReadAllBytes(wav);

        var recovery = NewRecovery(harness, out var history, out var journal);
        var first = recovery.RecoverAll();
        var second = recovery.RecoverAll();

        Assert.NotEmpty(first.Failed);
        Assert.NotEmpty(second.Failed);
        Assert.Equal(substituteBytes, File.ReadAllBytes(wav));
        Assert.True(File.Exists(mp3));
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task ReplacedMp3AfterVerificationIsNotDeletedAndTheWavIsRecovered()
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
            if (stage == "mp3-indexed") throw new IOException("simulated crash after MP3 indexing");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var otherWav = Path.Combine(Root, "replacement-source.wav");
        WriteWav(otherWav, 1.0, seed: 88);
        var replacement = Path.Combine(Root, "replacement.mp3");
        Assert.NotNull(EncodeMp3(otherWav, replacement));
        File.Copy(replacement, mp3, overwrite: true);
        var replacementBytes = File.ReadAllBytes(mp3);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(replacementBytes, File.ReadAllBytes(mp3));
        Assert.True(File.Exists(wav));
        Assert.Contains(history.Snapshot(), e => string.Equals(e.Path, wav, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    // ------------------------------------------------------------ Wave B: receipt generations

    [Theory]
    [InlineData(JournalStates.Encoding)]
    [InlineData(JournalStates.Published)]
    public void NewerSidecarGenerationWinsOverAnOlderJournalWavClaim(string sidecarState)
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "generation");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 9);
        var mp3Path = stem + ".mp3";
        var encodedSha = EncodeMp3(wavPath, mp3Path);
        Assert.NotNull(encodedSha);
        var sourceSha = PcmHash(wavPath);

        var transactionId = Guid.NewGuid().ToString("N");
        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 2, sourceWavSha256: sourceSha, encodedSha256: null, durationSeconds: 1.0,
            transactionId: transactionId));
        WriteSidecar(harness.Folder, "generation", stem + ".wav.part", mp3Path, sidecarState, "MP3", wavPath,
            revision: 3, sourceWavSha256: sourceSha, encodedSha256: encodedSha, durationSeconds: 1.0,
            recordingId: transactionId);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(mp3Path, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(wavPath));
        Assert.True(File.Exists(mp3Path));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public void NewerJournalGenerationWinsOverAStaleSidecar()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "journal-newer");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 10);
        var mp3Path = stem + ".mp3";
        var encodedSha = EncodeMp3(wavPath, mp3Path);
        Assert.NotNull(encodedSha);
        var sourceSha = PcmHash(wavPath);

        var transactionId = Guid.NewGuid().ToString("N");
        WriteSidecar(harness.Folder, "journal-newer", stem + ".wav.part", wavPath, JournalStates.Published, "WAV", null,
            revision: 2, sourceWavSha256: sourceSha, encodedSha256: null, durationSeconds: 1.0,
            recordingId: transactionId);
        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "MP3", mp3Path, wavPath,
            revision: 3, sourceWavSha256: sourceSha, encodedSha256: encodedSha, durationSeconds: 1.0,
            transactionId: transactionId));

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(mp3Path, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(wavPath));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public void FallbackSidecarSuppliesTheLatestClaimWhenTheCanonicalDoesNotExist()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "fallback");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 11);
        var mp3Path = stem + ".mp3";
        var encodedSha = EncodeMp3(wavPath, mp3Path);
        Assert.NotNull(encodedSha);
        var sourceSha = PcmHash(wavPath);
        var transactionId = Guid.NewGuid().ToString("N");

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 2, sourceWavSha256: sourceSha, encodedSha256: null, durationSeconds: 1.0,
            transactionId: transactionId));
        WriteSidecar(harness.Folder, "fallback", stem + ".wav.part", mp3Path, JournalStates.Published, "MP3", wavPath,
            revision: 3, sourceWavSha256: sourceSha, encodedSha256: encodedSha, durationSeconds: 1.0,
            recordingId: transactionId, fileName: "fallback-" + transactionId[..8] + ".recovery.json");

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(mp3Path, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(wavPath));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public void DisagreeingCanonicalAndFallbackReceiptsAreBothPreserved()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "disagree");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 12);
        var sourceSha = PcmHash(wavPath);
        var transactionId = Guid.NewGuid().ToString("N");
        var alternate = stem + "_001.wav";
        WriteWav(alternate, 1.0, seed: 13);

        WriteSidecar(harness.Folder, "disagree", stem + ".wav.part", wavPath, JournalStates.Published, "WAV", null,
            revision: 3, sourceWavSha256: sourceSha, encodedSha256: null, durationSeconds: 1.0,
            recordingId: transactionId);
        WriteSidecar(harness.Folder, "disagree", stem + ".wav.part", alternate, JournalStates.Published, "WAV", null,
            revision: 3, sourceWavSha256: PcmHash(alternate), encodedSha256: null, durationSeconds: 1.0,
            recordingId: transactionId, fileName: "disagree-" + transactionId[..8] + ".recovery.json");

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Empty(history.Snapshot());
        Assert.Equal(2, Sidecars(harness.Folder).Length);
        Assert.True(File.Exists(wavPath));
        Assert.True(File.Exists(alternate));
        Assert.Contains(report.Failed, f => f.Error.Contains("different states", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnrelatedTransactionIdentitiesAreNeverReconciled()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "identities");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 14);

        WriteSidecar(harness.Folder, "identities", stem + ".wav.part", wavPath, JournalStates.Published, "WAV", null,
            revision: 5, sourceWavSha256: PcmHash(wavPath), encodedSha256: null, durationSeconds: 1.0,
            recordingId: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 5, sourceWavSha256: PcmHash(wavPath), encodedSha256: null, durationSeconds: 1.0,
            transactionId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));

        var recovery = NewRecovery(harness, out var history, out var journal);
        var report = recovery.RecoverAll();

        Assert.Empty(history.Snapshot());
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));
        Assert.True(File.Exists(wavPath));
        Assert.Contains(report.Failed, f => f.Error.Contains("transaction identities", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CommittingJournalEntryNeverAdoptsACompetingFinalFile()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;
        await RecordAndStop(engine, stage =>
        {
            if (stage == "journal-committing") throw new IOException("simulated crash before rename");
        });

        var part = Assert.Single(Directory.GetFiles(harness.Folder, "*.wav.part"));
        var entry = Assert.Single(harness.Journal.Snapshot());
        Assert.NotNull(entry.FinalPath);

        // A competing, structurally valid file appears at the reserved final name.
        using (var writer = WavStreamWriter.CreateNew(entry.FinalPath!, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond / 2]);
            writer.Complete();
        }

        var competingBytes = File.ReadAllBytes(entry.FinalPath!);

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(competingBytes, File.ReadAllBytes(entry.FinalPath!));
        Assert.True(File.Exists(part));
        var recovered = Assert.Single(Directory.GetFiles(harness.Folder, "*_RECOVERED.wav"));
        Assert.Equal(recovered, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
    }

    [Fact]
    public void TemporarilyUnreadableSidecarDoesNotBlockTheJournalReceipt()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "temporarily-unreadable");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 15);
        var sourceSha = PcmHash(wavPath);
        var transactionId = Guid.NewGuid().ToString("N");

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 2, sourceWavSha256: sourceSha, encodedSha256: null, durationSeconds: 1.0,
            transactionId: transactionId));
        var sidecarPath = WriteSidecar(harness.Folder, "temporarily-unreadable", stem + ".wav.part", wavPath,
            JournalStates.Published, "WAV", null, revision: 2, sourceWavSha256: sourceSha, encodedSha256: null,
            durationSeconds: 1.0, recordingId: transactionId);

        var recovery = NewRecovery(harness, out var history, out var journal);
        using (new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            recovery.RecoverAll();
            Assert.Single(history.Snapshot());
            Assert.Empty(journal.Snapshot());
            Assert.True(File.Exists(sidecarPath));
        }

        var second = NewRecovery(harness, out var secondHistory, out _);
        second.RecoverAll();
        Assert.Single(secondHistory.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public void MalformedSidecarIsKeptWhileTheJournalReceiptStillReconciles()
    {
        var harness = CreateHarness();
        var stem = Path.Combine(harness.Folder, "malformed-sidecar");
        var wavPath = stem + ".wav";
        WriteWav(wavPath, 1.0, seed: 16);
        var sidecarPath = stem + ".wav" + FileNamer.MetaSuffix;
        File.WriteAllText(sidecarPath, "{ not json");

        harness.Journal.Add(JournalClaim(stem + ".wav.part", JournalStates.Published, "WAV", wavPath, null,
            revision: 2, sourceWavSha256: PcmHash(wavPath), encodedSha256: null, durationSeconds: 1.0));

        NewRecovery(harness, out var history, out var journal).RecoverAll();

        Assert.Equal(wavPath, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.True(File.Exists(sidecarPath));
        Assert.Equal("{ not json", File.ReadAllText(sidecarPath));
    }

    // ------------------------------------------------------------ Wave C: durable cleanup

    [Fact]
    public async Task WavDeletionFailureDuringFinalizationAndFirstRecoveryIsRetried()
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

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(160));
        await engine.StopAsync();
        Assert.Equal(RecordingState.Idle, engine.State);

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.NotNull(hold);
        Assert.Single(harness.Journal.Snapshot());

        var recovery = NewRecovery(harness, out var history, out var journal);
        var first = recovery.RecoverAll();
        Assert.Contains(first.Failed, f => f.Error.Contains("could not be removed", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(wav));
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));

        hold!.Dispose();
        hold = null;

        recovery.RecoverAll();
        recovery.RecoverAll();
        Assert.False(File.Exists(wav));
        Assert.Equal(mp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task HistoryRemovalFailureAfterWavDeletionKeepsTheReceiptForRetry()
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
            if (stage == "wav-deleted") throw new IOException("simulated crash after WAV deletion");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        Assert.Empty(WavFiles(harness.Folder));

        var recovery = NewRecovery(harness, out var history, out var journal);
        FileStream? historyLock = null;
        recovery.StageHook = stage =>
        {
            if (stage == "indexed")
            {
                historyLock = new FileStream(harness.Paths.HistoryPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
        };

        var first = recovery.RecoverAll();
        Assert.NotNull(historyLock);
        Assert.Contains(first.Failed, f => f.Error.Contains("History entry could not be retired", StringComparison.OrdinalIgnoreCase));
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));

        historyLock!.Dispose();
        historyLock = null;

        var second = NewRecovery(harness, out var secondHistory, out var secondJournal);
        second.RecoverAll();
        second.RecoverAll();
        Assert.Equal(mp3, Assert.Single(secondHistory.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(secondJournal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task JournalRetirementFailureKeepsBothReceiptsUntilRetry()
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
            if (stage == "mp3-indexed") throw new IOException("simulated crash after MP3 indexing");
        });

        var wav = Assert.Single(WavFiles(harness.Folder));
        var recovery = NewRecovery(harness, out _, out var journal);
        using (new FileStream(harness.Paths.JournalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var first = recovery.RecoverAll();
            Assert.False(File.Exists(wav));
            Assert.NotEmpty(first.Failed);
            Assert.True(journal.HasPendingChanges);
            Assert.Single(Sidecars(harness.Folder));
        }

        Assert.Single(new RecordingJournal(harness.Paths.JournalPath).Snapshot());
        var second = NewRecovery(harness, out var secondHistory, out var secondJournal);
        second.RecoverAll();
        second.RecoverAll();
        Assert.Single(secondHistory.Snapshot());
        Assert.Empty(secondJournal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task SidecarRetirementFailureIsRetriedIdempotently()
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
            if (stage == "mp3-indexed") throw new IOException("simulated crash after MP3 indexing");
        });

        var sidecar = Assert.Single(Sidecars(harness.Folder));
        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var recovery = NewRecovery(harness, out var history, out var journal);
        using (new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            recovery.RecoverAll();
            Assert.True(File.Exists(sidecar));
            Assert.Empty(journal.Snapshot());
            Assert.Empty(WavFiles(harness.Folder));
            Assert.Single(history.Snapshot());
        }

        var second = NewRecovery(harness, out var secondHistory, out _);
        second.RecoverAll();
        second.RecoverAll();
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Equal(mp3, Assert.Single(secondHistory.Snapshot()).Path, ignoreCase: true);
    }

    [Fact]
    public async Task PublishedReceiptsAreProtectedByTheFolderLease()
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
            if (stage == "mp3-indexed") throw new IOException("simulated crash after MP3 indexing");
        });

        var wav = Assert.Single(WavFiles(harness.Folder));
        var sidecar = Assert.Single(Sidecars(harness.Folder));
        using (var lease = LockFileLease.TryAcquire(Path.Combine(harness.Folder, ".fastvrecorder-recovery.lock"), out var state, out _))
        {
            Assert.NotNull(lease);
            Assert.Equal(LockFileLeaseState.Acquired, state);

            var blocked = NewRecovery(harness, out var blockedHistory, out var blockedJournal);
            var report = blocked.RecoverAll();
            Assert.NotEmpty(report.Failed);
            Assert.True(File.Exists(wav));
            Assert.True(File.Exists(sidecar));
            Assert.Single(blockedJournal.Snapshot());
            // The engine already indexed the MP3 and the intermediate WAV; the lease only
            // prevents the destructive cleanup, it must not add a third entry.
            Assert.Equal(2, blockedHistory.Snapshot().Count);
        }

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();
        Assert.False(File.Exists(wav));
        Assert.Single(history.Snapshot());
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task RepeatedRecoveryAfterCompleteCleanupIsIdempotent()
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
            if (stage == "wav-cleanup-before") throw new IOException("simulated crash before WAV cleanup");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var recovery = NewRecovery(harness, out var history, out var journal);
        for (var run = 0; run < 4; run++)
        {
            var report = recovery.RecoverAll();
            Assert.Empty(report.Recovered);
        }

        Assert.Equal(mp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Single(Mp3Files(harness.Folder));
        Assert.Empty(WavFiles(harness.Folder));
    }

    [Theory]
    [InlineData(OutputFormat.Wav)]
    [InlineData(OutputFormat.Mp3)]
    public async Task SuccessfulFinalizationRetiresTheSidecarBackupsToo(OutputFormat format)
    {
        if (format == OutputFormat.Mp3 && !Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: format);
        using var engine = harness.Engine;
        await RecordAndStop(engine, hook: null);

        Assert.Empty(Sidecars(harness.Folder));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.recovery.json.bak"));
        Assert.Single(harness.History.Snapshot());
    }

    // ------------------------------------------------------------ final destructive-operation boundaries

    [Theory]
    [InlineData("mp3-indexed")]
    [InlineData("wav-cleanup-before")]
    public async Task NormalFinalizationNeverDeletesSubstitutedIntermediateWav(string boundary)
    {
        Assert.True(Mp3Encoder.IsAvailable, "The real Windows MP3 codec is required for this regression.");
        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        byte[]? replacementBytes = null;
        string? replacementPath = null;

        await RecordAndStop(engine, stage =>
        {
            if (stage != boundary) return;
            replacementPath = WavFiles(harness.Folder).Single();
            var dataBytes = new FileInfo(replacementPath).Length - WavHeader.HeaderLength(TargetFormat.Standard);
            WriteWavExact(replacementPath, dataBytes, seed: 91);
            replacementBytes = File.ReadAllBytes(replacementPath);
        });

        Assert.NotNull(replacementPath);
        Assert.NotNull(replacementBytes);
        Assert.True(File.Exists(replacementPath), "Normal finalization deleted a substituted user WAV.");
        Assert.Equal(replacementBytes, File.ReadAllBytes(replacementPath));
        Assert.Contains("could not be proven", engine.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Mp3Files(harness.Folder));

        var recovery = NewRecovery(harness, out _, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();
        Assert.Equal(replacementBytes, File.ReadAllBytes(replacementPath));
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("modify")]
    public async Task RecoveryNeverDeletesIntermediateWavSubstitutedAfterItsHashCheck(string mutation)
    {
        Assert.True(Mp3Encoder.IsAvailable, "The real Windows MP3 codec is required for this regression.");
        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        engine.Mp3EncodeHook = (wav, mp3, _) =>
        {
            Assert.True(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out var error), error);
            return null;
        };
        await RecordAndStop(engine, stage =>
        {
            if (stage == "mp3-indexed") throw new IOException("simulated crash before cleanup");
        });

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        var originalLength = new FileInfo(wav).Length;
        var dataBytes = originalLength - WavHeader.HeaderLength(TargetFormat.Standard);
        byte[] replacementBytes;
        var recovery = NewRecovery(harness, out _, out var journal);
        recovery.StageHook = stage =>
        {
            if (stage != "cleanup-before-delete") return;
            if (mutation == "replace")
            {
                WriteWavExact(wav, dataBytes, seed: 92);
            }
            else
            {
                using (var stream = new FileStream(wav, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    stream.Position = WavHeader.HeaderLength(TargetFormat.Standard);
                    stream.WriteByte(0xA5);
                }
            }

            replacementBytes = File.ReadAllBytes(wav);
        };

        var first = recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.True(File.Exists(wav), "Recovery deleted a WAV substituted after its identity check.");
        Assert.Equal(originalLength, new FileInfo(wav).Length);
        Assert.NotEmpty(first.Failed);
        Assert.True(File.Exists(mp3));
        Assert.Single(journal.Snapshot());
        Assert.Single(Sidecars(harness.Folder));
    }

    [Fact]
    public async Task FailedMp3VerificationNeverDeletesAnMp3ReplacedDuringVerification()
    {
        Assert.True(Mp3Encoder.IsAvailable, "The real Windows MP3 codec is required for this regression.");
        var unrelatedWav = Path.Combine(Root, "verification-replacement.wav");
        WriteWav(unrelatedWav, 1.0, seed: 93);
        var unrelatedMp3 = Path.Combine(Root, "verification-replacement.mp3");
        Assert.NotNull(EncodeMp3(unrelatedWav, unrelatedMp3));
        var replacementBytes = File.ReadAllBytes(unrelatedMp3);

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        engine.Mp3EncodeHook = (wav, mp3, _) =>
        {
            Assert.True(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out var error), error);
            return null;
        };
        engine.Mp3VerifyHook = (path, _) =>
        {
            File.Copy(unrelatedMp3, path, overwrite: true);
            return (false, "simulated decoder refusal after replacement");
        };
        await RecordAndStop(engine, hook: null);

        var mp3 = Assert.Single(Mp3Files(harness.Folder));
        Assert.True(File.Exists(mp3), "A stale identity result authorized deletion of a substituted MP3.");
        Assert.Equal(replacementBytes, File.ReadAllBytes(mp3));
        Assert.Single(WavFiles(harness.Folder));
    }

    [Fact]
    public async Task BothEncodedIdentityStoresFailBeforePublish_NoMp3IsPublishedAndTheWavSurvives()
    {
        Assert.True(Mp3Encoder.IsAvailable, "The real Windows MP3 codec is required for this regression.");
        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        engine.Mp3EncodeHook = (wav, mp3, _) =>
        {
            var sidecarPath = Assert.Single(Sidecars(harness.Folder));
            using var sidecar = new FileStream(sidecarPath, FileMode.Open, FileAccess.Read, FileShare.None);
            using var journal = new FileStream(harness.Paths.JournalPath, FileMode.Open, FileAccess.Read, FileShare.None);
            File.Copy(wav, mp3, overwrite: false);
            throw new IOException("stop after encoding with both receipts locked");
        };

        await RecordAndStop(engine, hook: null);

        Assert.Empty(Mp3Files(harness.Folder));
        var wav = Assert.Single(WavFiles(harness.Folder));
        Assert.True(File.Exists(wav));
        var indexed = Assert.Single(harness.History.Snapshot());
        Assert.Equal(wav, indexed.Path, ignoreCase: true);
        Assert.Equal("WAV", indexed.Format);
        Assert.Empty(harness.Journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Contains("identity", engine.DurabilityNotice ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("sidecar", "journal")]
    [InlineData("journal", "sidecar")]
    public async Task EncodedIdentityPersistenceCombinationsAuthorizePublicationOnlyThroughADurableReceipt(
        string failingRoute,
        string durableRoute)
    {
        Assert.True(Mp3Encoder.IsAvailable, "The real Windows MP3 codec is required for this regression.");
        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        FileStream? heldReceipt = null;
        engine.Mp3EncodeHook = (wav, mp3, _) =>
        {
            heldReceipt = failingRoute == "sidecar"
                ? new FileStream(Assert.Single(Sidecars(harness.Folder)), FileMode.Open, FileAccess.Read, FileShare.None)
                : new FileStream(harness.Paths.JournalPath, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.True(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out var error), error);
            return null;
        };

        try
        {
            // The failing receipt stays locked across its identity write, then is released so the
            // published receipt and the retirement can complete through the durable route.
            await RecordAndStop(engine, stage =>
            {
                if (stage != "mp3-identity") return;
                heldReceipt?.Dispose();
                heldReceipt = null;
            });
        }
        finally
        {
            heldReceipt?.Dispose();
        }

        Assert.Equal(failingRoute == "journal" ? "sidecar" : "journal", durableRoute);
        Assert.Single(Mp3Files(harness.Folder));
        Assert.Empty(WavFiles(harness.Folder));
        Assert.Single(harness.History.Snapshot());
        Assert.Equal("MP3", harness.History.Snapshot()[0].Format);
        Assert.Empty(harness.Journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
        Assert.Contains(failingRoute, engine.DurabilityNotice ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------ Wave D: composed collisions

    [Fact]
    public async Task SuccessiveWavAndMp3CollisionsComposeAndRecoverWithoutTouchingUserFiles()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var harness = CreateHarness(format: OutputFormat.Mp3);
        using var engine = harness.Engine;
        string? occupiedWav = null;
        string? occupiedMp3 = null;
        engine.TargetReservedHook = target =>
        {
            occupiedWav = target.FinalPath;
            File.WriteAllText(occupiedWav, "pre-existing user wav");
            occupiedMp3 = Path.ChangeExtension(FileNamer.NextFreePath(occupiedWav), ".mp3");
            File.WriteAllText(occupiedMp3, "pre-existing user mp3");
        };

        await RecordAndStop(engine, stage =>
        {
            if (stage == "mp3-encoded") throw new IOException("simulated crash after the composed MP3 rename");
        });

        Assert.NotNull(occupiedWav);
        Assert.NotNull(occupiedMp3);
        Assert.Equal("pre-existing user wav", File.ReadAllText(occupiedWav!));
        Assert.Equal("pre-existing user mp3", File.ReadAllText(occupiedMp3!));

        var committedWav = Assert.Single(WavFiles(harness.Folder),
            p => !string.Equals(p, occupiedWav, StringComparison.OrdinalIgnoreCase));
        var committedMp3 = Assert.Single(Mp3Files(harness.Folder),
            p => !string.Equals(p, occupiedMp3, StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith("_001.wav", committedWav, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("_001_001.mp3", committedMp3, StringComparison.OrdinalIgnoreCase);
        Assert.True(FileNamer.IsDerivedRecordingStem(
            Path.GetFileNameWithoutExtension(committedWav),
            Path.GetFileNameWithoutExtension(committedMp3)));

        var recovery = NewRecovery(harness, out var history, out var journal);
        recovery.RecoverAll();
        recovery.RecoverAll();

        Assert.Equal(committedMp3, Assert.Single(history.Snapshot()).Path, ignoreCase: true);
        Assert.False(File.Exists(committedWav));
        Assert.Equal("pre-existing user wav", File.ReadAllText(occupiedWav!));
        Assert.Equal("pre-existing user mp3", File.ReadAllText(occupiedMp3!));
        Assert.Empty(journal.Snapshot());
        Assert.Empty(Sidecars(harness.Folder));
    }
}
