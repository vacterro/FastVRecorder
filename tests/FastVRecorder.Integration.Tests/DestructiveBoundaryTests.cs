using System.Runtime.InteropServices;
using System.Text;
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
/// Destructive boundaries: every cleanup path that might address a pathname is bound to the file
/// object it created. Replacements, links and foreign documents survive; the transaction keeps
/// retrying instead of claiming success it did not reach.
/// </summary>
public sealed class DestructiveBoundaryTests : TempDirectoryTest
{
    private readonly ITestOutputHelper _output;
    public DestructiveBoundaryTests(ITestOutputHelper output) => _output = output;

    private static readonly SourceFormat Source = new(48000, 1, 16, IsFloat: false);

    private sealed record Harness(
        PortableRoot Paths,
        AppSettings Settings,
        RecordingEngine Engine,
        HistoryStore History,
        RecordingJournal Journal,
        string Folder);

    private Harness CreateHarness(bool readOnlyJournal = false, OutputFormat format = OutputFormat.Wav)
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

        var history = new HistoryStore(paths.HistoryPath);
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
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    private static string CreatePartial(string folder, string stem, TargetFormat format, int dataBytes, out string metaPath)
    {
        var part = Path.Combine(folder, stem + ".wav.part");
        using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            stream.Write(WavHeader.Build(format, 0));
            var data = new byte[dataBytes];
            new Random(4321).NextBytes(data);
            stream.Write(data);
        }

        metaPath = Path.Combine(folder, stem + ".wav" + FileNamer.MetaSuffix);
        return part;
    }

    [Fact]
    public void ReplacementImmediatelyAfterRename_IsPreservedAndNeverIndexed()
    {
        var paths = new PortableRoot(Root);
        var settings = new AppSettings();
        settings.Files.RecordingFolder = "Recordings";
        var history = new HistoryStore(paths.HistoryPath);
        history.Load();
        var journal = new RecordingJournal(paths.JournalPath);
        var folder = paths.ResolveRecordingFolder(settings.Files.RecordingFolder);
        Directory.CreateDirectory(folder);

        var part = CreatePartial(folder, "after-rename", TargetFormat.Standard, 4800, out var metaPath);
        journal.Add(new JournalEntry { PartPath = part, MetaPath = metaPath, FinalPath = Path.Combine(folder, "after-rename.wav") });

        var foreignBytes = Encoding.UTF8.GetBytes("a replacement that must survive");
        var service = new RecoveryService(paths, journal, history, NullLog.Instance, () => settings);
        service.OutputPublishedHook = publishedPath =>
        {
            File.Delete(publishedPath);
            File.WriteAllBytes(publishedPath, foreignBytes);
        };

        var report = service.RecoverAll();
        foreach (var failure in report.Failed) _output.WriteLine("failed: " + failure.Error);

        Assert.Empty(report.Recovered);
        Assert.Single(report.Failed);
        Assert.Contains("replaced before it could be indexed", report.Failed[0].Error);
        Assert.Equal(foreignBytes, File.ReadAllBytes(Path.Combine(folder, "after-rename_RECOVERED.wav")));
        Assert.Empty(history.Snapshot());
        Assert.True(File.Exists(part));
    }

    [Fact]
    public void ForeignReceiptAtTheRetirementName_IsPreservedByAReconciledRecovery()
    {
        var paths = new PortableRoot(Root);
        var settings = new AppSettings();
        settings.Files.RecordingFolder = "Recordings";
        var history = new HistoryStore(paths.HistoryPath);
        history.Load();
        var journal = new RecordingJournal(paths.JournalPath);
        var folder = paths.ResolveRecordingFolder(settings.Files.RecordingFolder);
        Directory.CreateDirectory(folder);

        var part = CreatePartial(folder, "foreign-receipt", TargetFormat.Standard, 4800, out var metaPath);
        var foreign = Encoding.UTF8.GetBytes("{\"note\":\"hand written, not a receipt\"}");
        File.WriteAllBytes(metaPath, foreign);

        var service = new RecoveryService(paths, journal, history, NullLog.Instance, () => settings);
        var report = service.RecoverAll();

        Assert.Single(report.Recovered);
        Assert.Equal(foreign, File.ReadAllBytes(metaPath));
        Assert.Single(history.Snapshot());
    }

    [Fact]
    public async Task JournalOnlyDurability_StillPublishesAndIndexesTheRecording()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;

        Assert.True(await engine.StartAsync());
        var sessionId = engine.SessionId;
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));

        // The canonical receipt cannot be updated while it is held exclusively; the journal must
        // carry the commit instead of the recording being abandoned.
        var partPath = Directory.GetFiles(harness.Folder, "*.wav.part").Single();
        var canonical = Path.Combine(harness.Folder, Path.GetFileNameWithoutExtension(partPath) + FileNamer.MetaSuffix);
        Assert.True(File.Exists(canonical));
        using var hold = new FileStream(canonical, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await engine.StopAsync();

        var waves = Directory.GetFiles(harness.Folder, "*.wav");
        Assert.Single(waves);
        var entry = Assert.Single(harness.History.Snapshot());
        Assert.Equal(waves[0], entry.Path);
        Assert.Empty(harness.Journal.Snapshot());
        Assert.False(string.IsNullOrEmpty(sessionId));
    }

    [Fact]
    public async Task BothReceiptRoutesUnavailable_KeepsTheVerifiedPartForRecovery()
    {
        var harness = CreateHarness(readOnlyJournal: true);
        using var engine = harness.Engine;

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));

        var partPath = Directory.GetFiles(harness.Folder, "*.wav.part").Single();
        var baseName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(partPath));
        var canonical = Path.Combine(harness.Folder, baseName + ".wav" + FileNamer.MetaSuffix);
        var fallback = Path.Combine(harness.Folder, baseName + "-" + engine.SessionId![..8] + FileNamer.MetaSuffix);

        // The canonical receipt is held exclusively and the fallback name is occupied by a
        // directory: no receipt route can land, so the verified .part must be preserved.
        Directory.CreateDirectory(fallback);
        using var hold = new FileStream(canonical, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await engine.StopAsync();

        Assert.Empty(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.True(File.Exists(partPath));
        Assert.Empty(harness.History.Snapshot());
        Assert.True(Directory.Exists(fallback));
    }

    [Fact]
    public async Task CompletedRecording_RetiresItsOwnReceiptsAndLeavesNoResidue()
    {
        var harness = CreateHarness();
        using var engine = harness.Engine;

        Assert.True(await engine.StartAsync());
        await WaitUntil(() => engine.Elapsed >= TimeSpan.FromMilliseconds(150));
        await engine.StopAsync();

        Assert.Single(Directory.GetFiles(harness.Folder, "*.wav"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.part"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.recovery.json"));
        Assert.Empty(Directory.GetFiles(harness.Folder, "*.recovery.json.bak"));
        Assert.Empty(harness.Journal.Snapshot());
    }

    [Fact]
    public void HardLinkedReceipt_IsRefusedForWriteAndRetirement()
    {
        var path = Path.Combine(Root, "linked.wav" + FileNamer.MetaSuffix);
        var other = Path.Combine(Root, "elsewhere.dat");
        File.WriteAllText(path, "receipt body");

        var api = new HardLinkApi();
        if (!api.TryCreate(other, path)) return; // the volume does not support hard links

        var metadata = new RecoveryMetadata
        {
            RecordingId = "linked",
            BaseName = "linked",
            PartPath = Path.Combine(Root, "linked.wav.part"),
        };

        var probe = RecoverySidecar.Probe(path, metadata);
        Assert.Equal(ReceiptOwnership.Blocked, probe.Ownership);
        Assert.False(RecoverySidecar.TryWrite(path, metadata, out _));
        Assert.False(RecoverySidecar.TryDelete(path, probe.Metadata, out _));
        Assert.Equal("receipt body", File.ReadAllText(path));
        Assert.Equal("receipt body", File.ReadAllText(other));
    }

    /// <summary>Minimal CreateHardLink binding so the collision witness can run on NTFS.</summary>
    private sealed class HardLinkApi
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

        public bool TryCreate(string newName, string existingName)
        {
            try
            {
                return CreateHardLink(newName, existingName, IntPtr.Zero);
            }
            catch
            {
                return false;
            }
        }
    }
}
