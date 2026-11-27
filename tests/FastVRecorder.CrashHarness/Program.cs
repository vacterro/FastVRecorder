using System.Diagnostics;
using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Infrastructure.Audio;
using FastVRecorder.Infrastructure.Recording;

namespace FastVRecorder.CrashHarness;

/// <summary>
/// Records real audio through the production engine and terminates the process at a named
/// durable-finalization stage. Used by integration tests to prove restart semantics against an
/// actual process kill instead of an in-process exception.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: FastVRecorder.CrashHarness <portable-root> <stage>");
            return 2;
        }

        var root = args[0];
        var stageName = args[1];

        var paths = new PortableRoot(root);
        var settings = new AppSettings();
        settings.Recording.Format = OutputFormat.Wav;
        settings.Recording.Preset = QualityPreset.Custom;
        settings.Recording.SampleRate = 48000;
        settings.Recording.Channels = 1;
        settings.Recording.Encoding = SampleEncoding.Pcm16;
        settings.Files.RecordingFolder = "Recordings";
        settings.Advanced.RecoveryFlushSeconds = 0.25;
        settings.Advanced.LowDiskSpaceMb = 10;

        var history = new HistoryStore(paths.HistoryPath);
        history.Load();
        var journal = new RecordingJournal(paths.JournalPath);
        var engine = new RecordingEngine(
            paths,
            new ToneCaptureFactory(),
            new FileNamer(new InMemoryCounterStore()),
            history,
            journal,
            NullLog.Instance,
            () => settings);

        engine.CommitStageHook = stage =>
        {
            if (!string.Equals(stage, stageName, StringComparison.Ordinal)) return;
            Console.Out.WriteLine("STAGE:" + stage);
            Console.Out.Flush();
            // A hard process termination: no finally blocks, no graceful flush, exactly what a
            // crash after this boundary leaves on disk.
            Process.GetCurrentProcess().Kill();
        };

        if (!engine.StartAsync().GetAwaiter().GetResult())
        {
            Console.Error.WriteLine("recording did not start");
            return 3;
        }

        Thread.Sleep(350);
        engine.StopAsync().GetAwaiter().GetResult();
        Thread.Sleep(250);
        Console.Error.WriteLine("stage was not reached: " + stageName);
        return 4;
    }

    private sealed class ToneCaptureSource : IAudioCaptureSource
    {
        private readonly SourceFormat _format = new(48000, 1, 16, IsFloat: false);
        private Thread? _thread;
        private volatile bool _running;

        public event CaptureAudioHandler? DataAvailable;
        public event Action<Exception?>? Stopped;

        public SourceFormat SourceFormat => _format;

        public string? DeviceName => "Crash harness tone source";

        public void Start()
        {
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "crash harness tone" };
            _thread.Start();
        }

        private void Loop()
        {
            var buffer = new byte[960 * 2];
            double phase = 0;
            for (var frame = 0; frame < 960; frame++)
            {
                var value = (short)(Math.Sin(phase) * 8000);
                buffer[frame * 2] = (byte)value;
                buffer[frame * 2 + 1] = (byte)(value >> 8);
                phase += 2 * Math.PI * 1000 / _format.SampleRate;
            }

            while (_running)
            {
                DataAvailable?.Invoke(buffer);
                Thread.Sleep(20);
            }
        }

        public void Stop()
        {
            _running = false;
            if (_thread is not null && _thread != Thread.CurrentThread)
            {
                _thread.Join(500);
            }

            Stopped?.Invoke(null);
        }

        public void Dispose() => Stop();
    }

    private sealed class ToneCaptureFactory : IAudioCaptureFactory
    {
        public IAudioCaptureSource? TryCreate(string? deviceId, out string? error)
        {
            error = null;
            return new ToneCaptureSource();
        }
    }
}
