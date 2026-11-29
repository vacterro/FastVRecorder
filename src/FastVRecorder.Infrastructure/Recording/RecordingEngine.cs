using System.Diagnostics;
using System.Text.Json;
using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Infrastructure.Audio;

namespace FastVRecorder.Infrastructure.Recording;

/// <summary>
/// Owns the complete recording lifecycle behind one serialized gate: device resolution, name
/// reservation, recoverable part file, bounded queue, writer thread, structural verification,
/// atomic rename, segment rollover, MP3 finalization and history registration.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private const long SegmentDataLimitBytes = 2L * 1024 * 1024 * 1024; // 2 GiB, keeps RIFF very safe
    private const int QueueSeconds = 8;

    private static readonly JsonSerializerOptions MetadataJson = new() { WriteIndented = true };

    private readonly PortableRoot _paths;
    private readonly IAudioCaptureFactory _captureFactory;
    private readonly FileNamer _namer;
    private readonly HistoryStore _history;
    private readonly RecordingJournal _journal;
    private readonly ILog _log;
    private readonly Func<AppSettings> _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();

    private RecordingState _state = RecordingState.Idle;
    private BoundedAudioQueue? _queue;
    private IAudioCaptureSource? _source;
    private SampleConverter? _converter;
    private Thread? _writerThread;
    private WavStreamWriter? _writer;
    private ReservedTarget? _target;
    private TargetFormat _targetFormat = TargetFormat.Standard;
    private string _captureDeviceId = string.Empty;
    private SourceFormat _sourceFormat;
    private OutputFormat _outputFormat;
    private int _mp3Kbps;
    private string _directory = string.Empty;
    private string _recordingId = string.Empty;
    private string _sessionId = string.Empty;
    private string? _activePartPath;
    private DateTime _startedLocal;
    private long _finalizedBytes;
    private long _liveBytes;
    private volatile bool _stopWriter;
    private volatile bool _incomplete;
    private string? _incompleteReason;
    private ManualResetEventSlim? _writerDone;
    private bool _pendingWriterFinalization;
    private string? _pendingStopReason;
    private bool _pendingStopFailure;
    private ManualResetEventSlim? _deferredDone;
    private volatile bool _deferredCanceled;
    private TimeSpan _writerJoinTimeout = TimeSpan.FromSeconds(25);
    internal Action? WriterLoopHook;

    /// <summary>
    /// Test seam: invoked at each durable-finalization stage. Throwing here simulates a crash at
    /// that exact point so recovery can be proven against the real ordering.
    /// </summary>
    internal Action<string>? CommitStageHook;

    /// <summary>Test seam: lets a test occupy the reserved final name before the commit.</summary>
    internal Action<ReservedTarget>? TargetReservedHook;

    /// <summary>Test seam: deterministic MP3 encoder outcome without a real codec.</summary>
    internal Func<string, string, int, string?>? Mp3EncodeHook;

    /// <summary>Test seam: deterministic published-MP3 verification outcome.</summary>
    internal Func<string, TimeSpan?, (bool Success, string? Error)>? Mp3VerifyHook;

    /// <summary>Test seam: shrink the rollover limit so segment rotation is deterministic.</summary>
    internal long? SegmentLimitBytesOverride;

    private void CommitStage(string stage) => CommitStageHook?.Invoke(stage);

    /// <summary>Test seam: shrink the queue so an overflow is deterministic.</summary>
    internal int? QueueCapacityBytesOverride;
    private int _levelScaled;
    private readonly List<SegmentInfo> _segments = new();
    private readonly List<string> _completedFiles = new();
    private bool _disposed;

    public RecordingEngine(
        PortableRoot paths,
        IAudioCaptureFactory captureFactory,
        FileNamer namer,
        HistoryStore history,
        RecordingJournal journal,
        ILog log,
        Func<AppSettings> settings)
    {
        _paths = paths;
        _captureFactory = captureFactory;
        _namer = namer;
        _history = history;
        _journal = journal;
        _log = log;
        _settings = settings;
    }

    public event EventHandler<StateChangedEventArgs>? StateChanged;
    public event EventHandler<LevelUpdatedEventArgs>? LevelUpdated;
    public event EventHandler<RecordingErrorEventArgs>? Error;
    public event EventHandler<RecordingCompletedEventArgs>? Completed;
    public event EventHandler<RecordingStartedEventArgs>? Started;

    public RecordingState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// Non-null when a persistence layer degraded during this session (for example the central
    /// journal became read-only) even though the audio itself may be durable. Surfaced through
    /// the completion event and the UI instead of only the log.
    /// </summary>
    public string? DurabilityNotice => _durabilityNotice;

    private string? _durabilityNotice;

    public string SessionId => _sessionId;

    /// <summary>Test seam: bounded wait for the writer thread; production default is 25 seconds.</summary>
    internal TimeSpan WriterJoinTimeout
    {
        get => _writerJoinTimeout;
        set => _writerJoinTimeout = value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    public string LastOutputPath { get; private set; } = string.Empty;

    public string FormatText { get; private set; } = string.Empty;

    public string FolderPath => _directory;

    /// <summary>True while the given part belongs to this engine's current writing session.</summary>
    public bool IsPartActive(string partPath) =>
        string.Equals(Volatile.Read(ref _activePartPath), partPath, StringComparison.OrdinalIgnoreCase);

    public string CurrentFileName
    {
        get
        {
            var target = _target;
            if (target is null)
            {
                return string.Empty;
            }

            return target.BaseName + (_outputFormat == OutputFormat.Mp3 ? ".mp3" : ".wav");
        }
    }

    /// <summary>Duration confirmed by bytes written, independent of UI ticks and pause time.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            var rate = _targetFormat.AverageBytesPerSecond;
            if (rate <= 0) return TimeSpan.Zero;
            var bytes = Interlocked.Read(ref _finalizedBytes) + Interlocked.Read(ref _liveBytes);
            return TimeSpan.FromSeconds((double)bytes / rate);
        }
    }

    /// <summary>Polls the last peak (0..1+) and resets it so the meter decays between chunks.</summary>
    public float ReadLevel()
    {
        var value = Interlocked.Exchange(ref _levelScaled, 0);
        return value / 10000f;
    }

    public Task<bool> StartAsync() => Task.Run(StartCore);

    public Task StopAsync() => Task.Run(() => { StopCore("Stopped by user", failure: false); });

    public Task<bool> ToggleAsync() => Task.Run(ToggleCore);

    public Task<bool> TogglePauseAsync() => Task.Run(TogglePauseCore);

    /// <summary>Shows the RECOVERING state while the startup crash scan runs.</summary>
    public void BeginRecoveryScan()
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (State == RecordingState.Idle) Transition(RecordingState.Recovering);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void EndRecoveryScan()
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (State == RecordingState.Recovering) Transition(RecordingState.Idle);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- start

    private bool StartCore()
    {
        if (_disposed)
        {
            return false;
        }

        if (!_gate.Wait(TimeSpan.FromSeconds(20)))
        {
            return false;
        }

        try
        {
            return StartCoreLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Caller already holds the serialized gate.</summary>
    private bool StartCoreLocked()
    {
            if (_pendingWriterFinalization)
            {
                LastError = "The previous recording writer is still owned by an unfinished session. Wait for it to finish or restart the application.";
                Error?.Invoke(this, new RecordingErrorEventArgs
                {
                    Message = LastError,
                    IsFatal = false,
                    SessionId = _sessionId,
                    Outcome = RecordingOutcome.FailedRecoverable,
                });
                return false;
            }

            // A crash-recovery scan runs in the background; it must never block recording.
            // Recovery skips this engine's active part via IsPartActive, so both can overlap.
            if (State is not (RecordingState.Idle or RecordingState.Error or RecordingState.Recovering))
            {
                return false;
            }

            var settings = _settings();
            LastError = string.Empty;
            _durabilityNotice = null;
            _segments.Clear();
            _completedFiles.Clear();
            Interlocked.Exchange(ref _finalizedBytes, 0);
            Interlocked.Exchange(ref _liveBytes, 0);
            _incomplete = false;
            _incompleteReason = null;
            _stopWriter = false;
            _outputFormat = settings.Recording.Format;
            _mp3Kbps = settings.Recording.Mp3BitrateKbps;
            _targetFormat = settings.Recording.EffectiveFormat();
            // A settings reload while recording must not swap the microphone on resume.
            _captureDeviceId = settings.Recording.DeviceId;
            FormatText = settings.Recording.DescribeOutput();
            _startedLocal = DateTime.Now;
            _recordingId = Guid.NewGuid().ToString("N");
            _sessionId = _recordingId;
            _writerDone?.Dispose();
            _writerDone = new ManualResetEventSlim(false);

            Transition(RecordingState.Starting);

            try
            {
                if (_outputFormat == OutputFormat.Flac)
                {
                    throw new InvalidOperationException("FLAC is not available in this build. Choose WAV or MP3.");
                }

                if (_outputFormat == OutputFormat.Mp3 && !Mp3Encoder.IsAvailable)
                {
                    throw new InvalidOperationException("MP3 encoding is not available on this system. Choose WAV.");
                }

                if (!_targetFormat.IsValid(out var formatError))
                {
                    throw new InvalidOperationException(formatError ?? "Invalid target format.");
                }

                var folder = _paths.ResolveRecordingFolder(settings.Files.RecordingFolder);
                EnsureWritableFolder(folder);
                EnsureFreeSpace(folder, settings.Advanced.LowDiskSpaceMb);
                _directory = folder;

                _target = _namer.Reserve(
                    folder,
                    settings.Files.ToNamingOptions(),
                    AvoidedExtensions(_outputFormat));
                Volatile.Write(ref _activePartPath, _target.PartPath);
                TargetReservedHook?.Invoke(_target);

                _writer = OpenWriter(_target);
                WriteMetadata(_target);

                _journal.Add(new JournalEntry
                {
                    PartPath = _target.PartPath,
                    TransactionId = _recordingId,
                    Revision = 1,
                    MetaPath = _target.MetaPath,
                    FinalPath = DesiredOutputPath(_target),
                    StartedUtc = DateTime.UtcNow,
                    Format = _outputFormat == OutputFormat.Mp3 ? "MP3" : "WAV",
                    State = JournalStates.Recording,
                });
                if (_journal.LastSaveState is JournalSaveState.RefusedReadOnly or JournalSaveState.RefusedUnreadable
                    or JournalSaveState.RefusedConflict or JournalSaveState.IoError)
                {
                    NoteDurability("The central recovery journal could not be updated (" + (_journal.LastError ?? _journal.LastSaveState.ToString()) + "). The recording folder sidecar is the recovery source for this recording.");
                }

                _source = _captureFactory.TryCreate(settings.Recording.DeviceId, out var captureError)
                    ?? throw new InvalidOperationException(captureError ?? "The selected microphone is not available. Choose another device in Settings.");
                _sourceFormat = _source.SourceFormat;
                if (!_sourceFormat.IsSupported(out var sourceError))
                {
                    throw new NotSupportedException($"The microphone reports an unsupported format: {sourceError}");
                }

                _log.Info($"Capture device: {_source.DeviceName ?? "(unknown)"} / {_sourceFormat}");

                _converter = new SampleConverter(_sourceFormat, _targetFormat);
                _queue = new BoundedAudioQueue(QueueCapacityBytesOverride ?? Math.Max(
                    _sourceFormat.BlockAlign * _sourceFormat.SampleRate * QueueSeconds,
                    1 << 20));
                _source.DataAvailable += OnDataAvailable;
                _source.Stopped += OnCaptureStopped;

                _writerThread = new Thread(WriterLoop)
                {
                    IsBackground = true,
                    Name = "FastVRecorder writer",
                };
                _writerThread.Start();
                _source.Start();

                Transition(RecordingState.Recording);
                _log.Info($"Recording started: {_target.PartPath} ({_sourceFormat} -> {_targetFormat.Describe()})");
                Started?.Invoke(this, new RecordingStartedEventArgs
                {
                    FormatText = FormatText,
                    OutputPath = DesiredOutputPath(_target),
                    SessionId = _sessionId,
                });
                return true;
            }
            catch (Exception ex)
            {
                _log.Error("Recording start failed", ex);
                LastError = ex.Message;
                Error?.Invoke(this, new RecordingErrorEventArgs
                {
                    Message = ex.Message,
                    Exception = ex,
                    IsFatal = true,
                    SessionId = _sessionId,
                    Outcome = RecordingOutcome.FailedNoOutput,
                });
                var cleaned = CleanupFailedStart(ex);
                Transition(cleaned ? RecordingState.Idle : RecordingState.Error);
                return false;
            }
    }

    private bool CleanupFailedStart(Exception error)
    {
        try
        {
            DetachCapture();
        }
        catch (Exception ex)
        {
            _log.Warn("Capture cleanup after failed start reported an error", ex);
        }

        _stopWriter = true;
        _queue?.Complete();
        var thread = _writerThread;
        var writerDone = _writerDone;
        var stopped = thread is null || thread == Thread.CurrentThread ||
                      (writerDone is not null
                          ? writerDone.Wait(_writerJoinTimeout)
                          : thread.Join(_writerJoinTimeout));
        if (stopped && thread is not null && thread != Thread.CurrentThread)
        {
            stopped = thread.Join(TimeSpan.FromSeconds(2));
        }

        if (!stopped)
        {
            _pendingWriterFinalization = true;
            _pendingStopReason = "A failed start left a writer thread alive";
            _pendingStopFailure = true;
            _incomplete = true;
            _incompleteReason = "A failed start left a writer thread alive; its partial file is preserved and no new recording may start until it exits.";
            LastError = _incompleteReason;
            _log.Error(_incompleteReason);
            StartDeferredFinalization();
            return false;
        }

        var target = _target;
        var writer = _writer;
        var committed = false;
        if (writer is not null)
        {
            try
            {
                writer.Complete();
                if (writer.DataBytes > 0 && target is not null)
                {
                    CommitSegment(writer);
                    committed = true;
                }
            }
            catch (Exception ex)
            {
                _log.Error("Could not salvage audio after a failed start", ex);
            }

            writer.Dispose();
        }

        if (target is not null)
        {
            if (writer is null || writer.DataBytes == 0)
            {
                // The reserved pair belongs to this failed start; both are removed by identity so
                // a replacement at either name is never deleted.
                TryDeleteReservedPart(target);
                if (!target.ReceiptWritten && target.ReceiptIdentity is { } receiptIdentity)
                {
                    // The receipt never held a generation: delete the empty reservation itself.
                    using var reservedReceipt = OwnedFile.TryOpen(target.MetaPath, receiptIdentity);
                    reservedReceipt?.TryDelete();
                }
                else
                {
                    RetireReceipts(new[] { target.MetaPath, target.MetaPath + ".bak" }, target.PartPath);
                }

                _journal.Remove(target.PartPath);
            }
            else if (!committed)
            {
                // A committed segment already decided whether to retire its receipt inside
                // CommitSegment (only after the History write succeeded). A failed commit must
                // keep the journal entry for the next launch.
                _journal.Remove(target.PartPath);
            }
        }

        ResetSession();
        return true;
    }

    // ---------------------------------------------------------------- stop

    private bool ToggleCore()
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(20))) return false;
        try
        {
            var state = State;
            if (state is RecordingState.Recording or RecordingState.Paused)
            {
                StopCoreLocked("Stopped by user", failure: false);
                return true;
            }

            if (state is RecordingState.Idle or RecordingState.Error)
            {
                return StartCoreLocked();
            }

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TogglePauseCore()
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(10))) return false;
        try
        {
            if (State == RecordingState.Recording)
            {
                Transition(RecordingState.Paused);
                DetachCapture();
                _log.Info("Recording paused.");
                return true;
            }

            if (State == RecordingState.Paused)
            {
                try
                {
                    ResumeCapture();
                    Transition(RecordingState.Recording);
                    _log.Info("Recording resumed.");
                    return true;
                }
                catch (Exception ex)
                {
                    _log.Error("Cannot resume recording", ex);
                    LastError = "Cannot resume the microphone: " + ex.Message;
                    StopCoreLocked(LastError, failure: true);
                    return false;
                }
            }

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StopCore(string? reason, bool failure)
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(20))) return;
        try
        {
            StopCoreLocked(reason, failure);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StopCoreLocked(string? reason, bool failure)
    {
        if (State is RecordingState.Idle or RecordingState.Error or RecordingState.Recovering)
        {
            return;
        }

        Transition(RecordingState.Stopping);
        DetachCapture();
        _stopWriter = true;
        _queue?.Complete();

        var writerThread = _writerThread;
        var writerDone = _writerDone;
        var stopped = writerDone is not null
            ? writerDone.Wait(_writerJoinTimeout)
            : writerThread is null || writerThread.Join(_writerJoinTimeout);

        if (stopped && writerThread is not null && writerThread != Thread.CurrentThread)
        {
            // The event is set in the writer's finally block; ensure the thread actually left.
            stopped = writerThread.Join(TimeSpan.FromSeconds(2));
        }

        if (!stopped)
        {
            _pendingWriterFinalization = true;
            _pendingStopReason = reason;
            _pendingStopFailure = failure;
            _incomplete = true;
            _incompleteReason = $"The recording writer did not stop within {_writerJoinTimeout.TotalSeconds:0.#} s. Partial audio is preserved for recovery; no new recording will start until the writer finishes.";
            LastError = _incompleteReason;
            _log.Error(_incompleteReason);
            Error?.Invoke(this, new RecordingErrorEventArgs
            {
                Message = LastError,
                IsFatal = true,
                SessionId = _sessionId,
                Outcome = RecordingOutcome.FailedRecoverable,
            });
            Transition(RecordingState.Error);
            StartDeferredFinalization();
            return;
        }

        FinishStoppedSession(reason, failure);
    }

    private void FinishStoppedSession(string? reason, bool failure) =>
        CompleteSession(reason, failure, raiseTerminalEvent: true);

    /// <summary>
    /// One authoritative completion path for both the immediate stop route and the deferred
    /// writer route. The deferred route suppresses the terminal event because the timeout
    /// already published one; it still finalizes, encodes, updates History and returns to Idle.
    /// </summary>
    private void CompleteSession(string? reason, bool failure, bool raiseTerminalEvent)
    {
        string? finalizeError = null;
        try
        {
            FinalizeCurrentSegment();
        }
        catch (Exception ex)
        {
            finalizeError = ex.Message;
            _incomplete = true;
            _incompleteReason ??= "The WAV could not be finalized: " + ex.Message;
            _log.Error("Finalizing the recording failed", ex);
        }

        string? encodeError = null;
        if (_outputFormat == OutputFormat.Mp3 && _segments.Count > 0)
        {
            Transition(RecordingState.Finalizing);
            try
            {
                encodeError = EncodeSegments();
            }
            catch (Exception ex)
            {
                encodeError = "MP3 finalization failed: " + ex.Message;
                _incomplete = true;
                _incompleteReason ??= encodeError;
                _log.Error("MP3 finalization failed after the recording stopped", ex);

                // The WAV segments already exist and were indexed before encoding started. A
                // failure inside the conversion must not be reported as "no audio was saved".
                foreach (var segment in _segments)
                {
                    if (File.Exists(segment.WavPath)) _completedFiles.Add(segment.WavPath);
                }
            }
        }

        var dropped = _queue?.DroppedBytes ?? 0;
        if (dropped > 0)
        {
            _incomplete = true;
            _incompleteReason ??= $"The audio queue overflowed; {dropped:N0} bytes were dropped.";
            _log.Warn(_incompleteReason);
        }

        var note = _incomplete ? _incompleteReason ?? "The recording may be incomplete." : null;
        if (!string.IsNullOrEmpty(reason) && failure)
        {
            note = string.IsNullOrEmpty(note) ? reason : note + " " + reason;
        }

        var files = _completedFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var outcome = DetermineOutcome(failure, finalizeError, encodeError, _incomplete, files.Count > 0);
        if (files.Count > 0)
        {
            long size = 0;
            foreach (var file in files)
            {
                try { size += new FileInfo(file).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            LastOutputPath = files[^1];
            if (raiseTerminalEvent)
            {
                if (outcome != RecordingOutcome.Success)
                {
                    foreach (var file in files)
                    {
                        _history.Update(file, entry => entry.Note = note);
                    }
                }
            }
            else
            {
                var deferredNote = note ?? "Saved after a delayed writer shutdown.";
                foreach (var file in files)
                {
                    _history.Update(file, entry => entry.Note ??= deferredNote);
                }
            }

            if (raiseTerminalEvent)
            {
                Completed?.Invoke(this, new RecordingCompletedEventArgs
                {
                    FilePath = files[^1],
                    Duration = TotalDuration(),
                    SizeBytes = size,
                    Files = files,
                    Note = note,
                    DurabilityNotice = _durabilityNotice,
                    SessionId = _sessionId,
                    Outcome = outcome,
                });
            }
            else
            {
                _log.Info($"Deferred completion reconciled without a duplicate terminal event ({outcome}): {files[^1]}");
            }
        }
        else
        {
            var message = failure
                ? reason ?? "Recording failed before any audio could be saved."
                : "No audio was recorded; nothing was saved.";
            LastError = message;
            if (raiseTerminalEvent)
            {
                Error?.Invoke(this, new RecordingErrorEventArgs
                {
                    Message = message,
                    IsFatal = true,
                    SessionId = _sessionId,
                    Outcome = outcome,
                });
            }
            else
            {
                _log.Warn("Deferred completion found no saved audio: " + message);
            }
        }

        if (outcome != RecordingOutcome.Success)
        {
            if (encodeError is not null)
            {
                LastError = $"MP3 encoding failed: {encodeError}. The WAV was kept.";
            }
            else if (finalizeError is not null)
            {
                LastError = $"Finalizing the recording failed: {finalizeError}";
            }
            else if (_incomplete)
            {
                LastError = _incompleteReason ?? "The recording is incomplete.";
            }
            else
            {
                LastError = reason ?? "Recording stopped after an error.";
            }

            Transition(RecordingState.Error);
            Transition(RecordingState.Idle);
        }
        else
        {
            Transition(RecordingState.Idle);
        }

        _log.Info($"Recording stopped ({outcome}). Files: {string.Join(", ", files)}");
        ResetSession();
    }

    private static RecordingOutcome DetermineOutcome(
        bool failure,
        string? finalizeError,
        string? encodeError,
        bool incomplete,
        bool hasFiles)
    {
        if (hasFiles)
        {
            return failure || finalizeError is not null || encodeError is not null || incomplete
                ? RecordingOutcome.PartialSaved
                : RecordingOutcome.Success;
        }

        return failure || finalizeError is not null
            ? RecordingOutcome.FailedRecoverable
            : RecordingOutcome.CancelledNoAudio;
    }

    /// <summary>
    /// A timed-out writer still owns the active writer/queue/target. Wait for it to exit, then
    /// run the SAME completion path under the gate. Gate acquisition retries until it succeeds
    /// (or the application shuts down); a crash inside the deferred work always reconciles the
    /// engine back to Idle with a recoverable partial file instead of stranding the session.
    /// </summary>
    private void StartDeferredFinalization()
    {
        var writerDone = _writerDone;
        if (writerDone is null) return;

        var deferredDone = new ManualResetEventSlim(false);
        _deferredDone = deferredDone;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var gateHeld = false;
            try
            {
                writerDone.Wait();
                while (!gateHeld)
                {
                    if (_deferredCanceled)
                    {
                        _log.Error("Deferred writer finalization abandoned at shutdown; the .part and recovery journal were preserved for the next launch.");
                        return;
                    }

                    gateHeld = _gate.Wait(TimeSpan.FromSeconds(10));
                    if (!gateHeld)
                    {
                        _log.Warn("Deferred writer finalization is still waiting for the engine gate.");
                    }
                }

                try
                {
                    if (!_pendingWriterFinalization) return;
                    try
                    {
                        CompleteSession(_pendingStopReason, _pendingStopFailure, raiseTerminalEvent: false);
                    }
                    catch (Exception ex)
                    {
                        _log.Error("Deferred finalization failed; forcing a recoverable Idle state", ex);
                        LastError = "Deferred finalization failed. The partial audio is preserved for recovery.";
                        _pendingWriterFinalization = false;
                        _incomplete = false;
                        _incompleteReason = null;
                        Transition(RecordingState.Idle);
                        ResetSession();
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex)
            {
                _log.Error("Deferred writer finalization crashed", ex);
            }
            finally
            {
                deferredDone.Set();
            }
        });
    }

    private string? EncodeSegments()
    {
        string? firstError = null;
        foreach (var segment in _segments.ToList())
        {
            var wavPath = segment.WavPath;
            if (!File.Exists(wavPath))
            {
                firstError ??= "A recorded segment is missing: " + Path.GetFileName(wavPath);
                _log.Error(firstError);
                continue;
            }

            if (!Mp3Encoder.IsAvailable)
            {
                firstError ??= "MP3 encoding is not available on this system.";
                KeepWavAfterFailedConversion(segment, "MP3 encoding is not available; the WAV was kept.");
                continue;
            }

            // Bind the conversion to the exact WAV payload. Without this identity the MP3 could
            // not be proven to belong to this transaction, so no destructive cleanup is allowed.
            var sourceWavSha256 = segment.SourceWavSha256 ??
                AudioIdentity.TryPcmSha256(wavPath, WavHeader.HeaderLength(_targetFormat), segment.DataBytes);
            if (sourceWavSha256 is null)
            {
                firstError ??= "The recorded WAV identity could not be established; the MP3 conversion was skipped.";
                KeepWavAfterFailedConversion(segment,
                    "MP3 conversion was skipped because the WAV content identity could not be established; the WAV was kept.");
                continue;
            }

            var mp3Path = Path.ChangeExtension(wavPath, ".mp3");
            if (File.Exists(mp3Path))
            {
                mp3Path = FileNamer.NextFreePath(mp3Path);
            }

            // The exact, collision-resolved destination must be durable BEFORE encoding starts;
            // otherwise recovery could only guess which MP3 belongs to this transaction.
            var sidecarReserved = WriteSegmentReceipt(segment, JournalStates.Encoding, mp3Path, "MP3", wavPath,
                sourceWavSha256, encodedSha256: null, out var reservedRevision);
            var journalReserved = _journal.Update(segment.PartPath, e =>
            {
                e.TransactionId = _recordingId;
                e.Revision = reservedRevision;
                e.State = JournalStates.Encoding;
                e.Format = "MP3";
                e.FinalPath = mp3Path;
                e.IntermediatePath = wavPath;
                e.DurationSeconds = segment.Duration;
                e.SourceWavSha256 = sourceWavSha256;
                e.EncodedSha256 = null;
            });
            if (!journalReserved)
            {
                NoteDurability("The central journal could not record the MP3 destination; the recording-folder sidecar keeps it. " + _journal.LastError);
            }

            CommitStage("mp3-reserved");

            if (!sidecarReserved && !journalReserved)
            {
                // Encoding into an unreceipted collision-resolved name would make the result
                // undiscoverable after a crash. Skip the conversion and keep the WAV.
                firstError ??= "The MP3 destination could not be reserved durably (" +
                               (_journal.LastError ?? "the recording-folder sidecar is unavailable") + ").";
                KeepWavAfterFailedConversion(segment,
                    "MP3 conversion was skipped because its destination could not be reserved durably; the WAV was kept.");
                continue;
            }

            string? temporaryPath = null;
            FileIdentity? temporaryIdentity = null;
            string? encodedSha256;
            string? error;
            bool encoded;
            if (Mp3EncodeHook is { } hook)
            {
                // Deterministic test seam: the hook owns the final path, so its bytes are hashed
                // as soon as they exist. A hook that throws is still an encoder failure: any
                // private output it managed to write is removed by identity, never by pathname.
                try
                {
                    error = hook(wavPath, mp3Path, _mp3Kbps);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    error = "The MP3 encoder was interrupted: " + ex.Message;
                    NoteDurability("The encoded MP3 identity could not be established because the encoder was interrupted; the private output was removed and the WAV was kept.");
                }

                encoded = error is null;
                encodedSha256 = File.Exists(mp3Path) ? AudioIdentity.TryFileSha256(mp3Path) : null;
                if (encoded && encodedSha256 is null)
                {
                    encoded = false;
                    error = "The encoded MP3 identity could not be established.";
                }

                if (!encoded) TryRemoveFailedEncoderOutput(mp3Path, encodedSha256);
            }
            else
            {
                encoded = Mp3Encoder.TryEncodeToTemporary(wavPath, mp3Path, _mp3Kbps, _log,
                    out temporaryPath, out encodedSha256, out temporaryIdentity, out error);
            }

            try
            {
                if (!encoded)
                {
                    firstError ??= error ?? "unknown encoder error";
                    KeepWavAfterFailedConversion(segment, "MP3 encoding failed; the WAV was kept.");
                    continue;
                }

                // Persist the exact encoded-output identity BEFORE the rename. A crash after the
                // rename then still leaves a durable expected identity for the final file.
                var sidecarIdentity = WriteSegmentReceipt(segment, JournalStates.Encoding, mp3Path, "MP3", wavPath,
                    sourceWavSha256, encodedSha256, out var encodedRevision);
                var journalIdentity = _journal.Update(segment.PartPath, e =>
                {
                    e.TransactionId = _recordingId;
                    e.Revision = encodedRevision;
                    e.State = JournalStates.Encoding;
                    e.Format = "MP3";
                    e.FinalPath = mp3Path;
                    e.IntermediatePath = wavPath;
                    e.DurationSeconds = segment.Duration;
                    e.SourceWavSha256 = sourceWavSha256;
                    e.EncodedSha256 = encodedSha256;
                });
                if (!sidecarIdentity && !journalIdentity)
                {
                    firstError ??= "The encoded MP3 identity and destination could not be persisted; publication was refused.";
                    NoteDurability("Neither recovery receipt could persist the encoded MP3 identity and destination; publication was refused and the WAV was kept.");
                    TryRemoveFailedEncoderOutput(mp3Path, encodedSha256);
                    continue;
                }

                if (!journalIdentity && sidecarIdentity)
                {
                    NoteDurability("The central journal could not record the encoded MP3 identity; the recording-folder sidecar covers the transaction. " + _journal.LastError);
                }

                CommitStage("mp3-identity");

                if (temporaryPath is not null)
                {
                    if (!Mp3Encoder.TryPublishTemporary(temporaryPath, mp3Path, encodedSha256, out error))
                    {
                        // A destination appeared after reservation, or the bytes changed. Keep the
                        // WAV and never delete a file this transaction cannot prove it owns.
                        firstError ??= error ?? "the encoded MP3 could not be published";
                        KeepWavAfterFailedConversion(segment,
                            "The MP3 could not be published under its reserved name; the WAV was kept.");
                        continue;
                    }

                    temporaryPath = null;
                }

                CommitStage("mp3-encoded");

                var expectedDuration = TimeSpan.FromSeconds(segment.Duration);
                var identityHolds = AudioIdentity.MatchesFile(mp3Path, encodedSha256);
                if (!TryVerifyMp3(mp3Path, expectedDuration, out var verifyError) || !identityHolds)
                {
                    // The encoder reported success but the published file is not verifiably this
                    // recording. Never index it and never delete the WAV on its strength.
                    firstError ??= "The published MP3 could not be verified: " +
                                   (verifyError ?? "its bytes do not match the recorded encoded identity");
                    // Decoder verification can invoke arbitrary code. Rebind the exact output and
                    // dispose of it by handle; an earlier identity result never authorizes deletion.
                    var failedOutput = identityHolds
                        ? VerifiedAudioDisposition.TryDeleteFailedOutput(mp3Path, encodedSha256)
                        : (AudioDisposition.IdentityMismatch, "The failed MP3 output no longer matches its encoded identity.");
                    if (failedOutput.Item1 is not (AudioDisposition.Deleted or AudioDisposition.AlreadyMissing))
                    {
                        firstError += " The failed output was preserved: " + failedOutput.Item2;
                        MarkIncomplete("The MP3 failed verification and could not be safely removed: " + mp3Path);
                    }

                    KeepWavAfterFailedConversion(segment, "The MP3 output failed verification; the WAV was kept.");
                    continue;
                }

                var mp3Size = SafeFileLength(mp3Path);
                if (!AddHistory(mp3Path, segment.Duration, mp3Size, "MP3", note: null))
                {
                    // MP3 publication is durable but indexing is not. Keep the WAV AND the exact
                    // MP3 claim: the next launch can index the verified MP3 and only then remove
                    // the WAV.
                    firstError ??= "The MP3 was encoded but its History entry could not be persisted.";
                    MarkIncomplete("The MP3 was encoded and verified at " + mp3Path + " but could not be indexed; both the WAV and the MP3 were kept for the next launch.");
                    WriteSegmentReceipt(segment, JournalStates.Published, mp3Path, "MP3", wavPath,
                        sourceWavSha256, encodedSha256, out var pendingRevision);
                    _journal.Update(segment.PartPath, e =>
                    {
                        e.TransactionId = _recordingId;
                        e.Revision = pendingRevision;
                        e.State = JournalStates.Published;
                        e.Format = "MP3";
                        e.FinalPath = mp3Path;
                        e.IntermediatePath = wavPath;
                        e.DurationSeconds = segment.Duration;
                        e.SizeBytes = mp3Size;
                        e.SourceWavSha256 = sourceWavSha256;
                        e.EncodedSha256 = encodedSha256;
                    });
                    _completedFiles.Add(mp3Path);
                    _completedFiles.Add(wavPath);
                    continue;
                }

                // The MP3 is verified AND indexed. Record that publication before touching the WAV.
                CommitStage("mp3-history");
                WriteSegmentReceipt(segment, JournalStates.Published, mp3Path, "MP3", wavPath,
                    sourceWavSha256, encodedSha256, out var publishedRevision);
                var journalPublished = _journal.Update(segment.PartPath, e =>
                {
                    e.TransactionId = _recordingId;
                    e.Revision = publishedRevision;
                    e.State = JournalStates.Published;
                    e.Format = "MP3";
                    e.FinalPath = mp3Path;
                    e.IntermediatePath = wavPath;
                    e.DurationSeconds = segment.Duration;
                    e.SizeBytes = mp3Size;
                    e.SourceWavSha256 = sourceWavSha256;
                    e.EncodedSha256 = encodedSha256;
                });
                if (!journalPublished)
                {
                    NoteDurability("The central journal could not record the published MP3; the sidecar and History index cover it. " + _journal.LastError);
                }

                CommitStage("mp3-indexed");

                CommitStage("wav-cleanup-before");
                bool wavDeleted;
                bool revalidated;
                using (var mp3Guard = AudioIdentity.TryOpenReadGuard(mp3Path))
                {
                    // Both claims are rebound to exclusively held file objects. The WAV is never
                    // deleted by a pathname that was checked before a test hook or another writer.
                    revalidated = mp3Guard is not null &&
                                  string.Equals(AudioIdentity.Sha256(mp3Guard), encodedSha256, StringComparison.OrdinalIgnoreCase);
                    wavDeleted = false;
                    if (!revalidated)
                    {
                        firstError ??= "The verified MP3 could not be revalidated before WAV cleanup; both files were kept.";
                    }
                    else
                    {
                        using var verifiedWav = VerifiedAudioFile.TryOpen(wavPath, sourceWavSha256, verifyContent: false);
                        if (verifiedWav is null ||
                            !verifiedWav.MatchesPcm(WavHeader.HeaderLength(_targetFormat), segment.DataBytes, sourceWavSha256!))
                        {
                            firstError ??= "The intermediate WAV could not be proven to belong to this transaction; it was preserved.";
                            MarkIncomplete("The intermediate WAV could not be proven to belong to this transaction: " + wavPath);
                        }
                        else
                        {
                            wavDeleted = verifiedWav.TryDelete();
                            if (!wavDeleted)
                            {
                                firstError ??= "The intermediate WAV could not be removed with handle-bound deletion; it was preserved.";
                            }
                        }
                    }
                }

                CommitStage("wav-cleanup-after");
                if (wavDeleted)
                {
                    CommitStage("wav-deleted");
                    var historyRemoved = RemoveHistory(wavPath);
                    _completedFiles.Add(mp3Path);
                    if (!historyRemoved)
                    {
                        // The intermediate entry still points at a deleted file. Keep the receipts
                        // so the next launch can finish the History reconciliation.
                        firstError ??= "The intermediate WAV was removed but its History entry could not be retired.";
                        NoteDurability("The intermediate WAV was removed but its History entry could not be retired; the transaction receipts were kept for the next launch.");
                        continue;
                    }
                }
                else
                {
                    // The intermediate WAV survived: it stays indexed and discoverable.
                    if (revalidated)
                    {
                        AddHistory(wavPath, segment.Duration, SafeFileLength(wavPath), "WAV",
                            "The MP3 was created but the intermediate WAV could not be removed.");
                    }

                    _completedFiles.Add(mp3Path);
                    _completedFiles.Add(wavPath);
                    _log.Warn("The intermediate WAV was not removed after a successful MP3 conversion: " + wavPath);
                }

                if (journalPublished && wavDeleted)
                {
                    RetireJournalEntry(segment.PartPath);
                    RetireSegmentSidecar(segment);
                }
            }
            finally
            {
                if (temporaryPath is not null &&
                    !TryDeleteEncoderTemporary(temporaryPath, encodedSha256, temporaryIdentity))
                {
                    _log.Warn("A private encoder temporary could not be proven to be this transaction's output; it was preserved: " + temporaryPath);
                }
            }
        }

        return firstError;
    }

    /// <summary>
    /// The conversion could not commit. The WAV is the recording: publish its receipt, index it and
    /// retire the transaction only when the index write succeeded.
    /// </summary>
    private void KeepWavAfterFailedConversion(SegmentInfo segment, string note)
    {
        SetWavPublishedReceipt(segment);
        if (AddHistory(segment.WavPath, segment.Duration, SafeFileLength(segment.WavPath), "WAV", note))
        {
            RetireJournalEntry(segment.PartPath);
            RetireSegmentSidecar(segment);
        }

        _completedFiles.Add(segment.WavPath);
    }

    private bool WriteSegmentReceipt(
        SegmentInfo segment,
        string state,
        string finalPath,
        string format,
        string? intermediatePath,
        string? sourceWavSha256,
        string? encodedSha256,
        out long revision)
    {
        var metadata = RecoverySidecar.TryReadLatest(segment.MetaPath, out var readError, out var fromBackup)
                       ?? NewSegmentMetadata(segment);
        if (readError is not null)
        {
            NoteDurability("The recording sidecar could not be read cleanly; the central journal remains authoritative. " + readError);
        }

        revision = AudioIdentity.NextRevision(Math.Max(metadata.Revision, FindJournalRevision(segment.PartPath)));
        metadata.RecordingId = _recordingId;
        metadata.Revision = revision;
        metadata.State = state;
        metadata.FinalPath = finalPath;
        metadata.OutputFormat = format;
        metadata.IntermediatePath = intermediatePath;
        metadata.SourceWavSha256 = sourceWavSha256;
        metadata.EncodedSha256 = encodedSha256;
        metadata.DurationSeconds = segment.Duration;
        metadata.SizeBytes = state == JournalStates.Published ? SafeFileLength(finalPath) : metadata.SizeBytes;
        metadata.CommittedAtUtc ??= DateTime.UtcNow;
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        if (!RecoverySidecar.TryWrite(segment.MetaPath, metadata, out var writeError, out var backupWarning))
        {
            NoteDurability("The recording sidecar could not be updated (" + writeError + "). The central journal was used for the transaction state.");
            return false;
        }

        if (backupWarning is not null)
        {
            NoteDurability("The recording sidecar was updated, but its previous generation was not kept: " + backupWarning);
        }

        return true;
    }

    private void SetWavPublishedReceipt(SegmentInfo segment)
    {
        WriteSegmentReceipt(segment, JournalStates.Published, segment.WavPath, "WAV", null,
            segment.SourceWavSha256, encodedSha256: null, out var revision);
        if (!_journal.Update(segment.PartPath, e =>
            {
                e.TransactionId = _recordingId;
                e.Revision = revision;
                e.State = JournalStates.Published;
                e.Format = "WAV";
                e.FinalPath = segment.WavPath;
                e.IntermediatePath = null;
                e.DurationSeconds = segment.Duration;
                e.SizeBytes = SafeFileLength(segment.WavPath);
                e.SourceWavSha256 = segment.SourceWavSha256;
                e.EncodedSha256 = null;
            }))
        {
            NoteDurability("The central journal could not record the kept WAV; the sidecar and History index cover it. " + _journal.LastError);
        }
    }

    private long FindJournalRevision(string partPath)
    {
        var full = TryFullPath(partPath);
        if (full is null) return 0;
        foreach (var entry in _journal.Snapshot())
        {
            var other = TryFullPath(entry.PartPath);
            if (other is not null && string.Equals(full, other, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Revision;
            }
        }

        return 0;
    }

    private static string? TryFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private RecoveryMetadata NewSegmentMetadata(SegmentInfo segment) => new()
    {
        SchemaVersion = RecoveryMetadata.CurrentSchemaVersion,
        RecordingId = _recordingId,
        BaseName = segment.BaseName,
        IntendedOutputPath = segment.WavPath,
        PartPath = segment.PartPath,
        Format = _targetFormat.Encoding.ToString(),
        OutputFormat = "WAV",
        State = JournalStates.Published,
        FinalPath = segment.WavPath,
        DurationSeconds = segment.Duration,
        SizeBytes = SafeFileLength(segment.WavPath),
        SampleRate = _targetFormat.SampleRate,
        Channels = _targetFormat.Channels,
        BitsPerSample = _targetFormat.BitsPerSample,
        BlockAlign = _targetFormat.BlockAlign,
        ByteRate = _targetFormat.AverageBytesPerSecond,
        StartedAtUtc = _startedLocal.ToUniversalTime(),
        UpdatedAtUtc = DateTime.UtcNow,
        AppVersion = typeof(RecordingEngine).Assembly.GetName().Version?.ToString() ?? "1.0.0",
    };

    private bool RetireSegmentSidecar(SegmentInfo segment)
    {
        var directory = Path.GetDirectoryName(segment.WavPath)!;
        var paths = new[]
        {
            segment.MetaPath,
            segment.MetaPath + ".bak",
            Path.Combine(directory, segment.BaseName + "-" + _recordingId[..8] + ".recovery.json"),
            Path.Combine(directory, segment.BaseName + "-" + _recordingId[..8] + ".recovery.json.bak"),
        };
        return RetireReceipts(paths, segment.PartPath);
    }

    /// <summary>
    /// Removes only receipts that prove they belong to this transaction. A replaced, foreign,
    /// damaged or linked document at any of these names is preserved and reported, so retirement
    /// can never delete somebody else's bytes.
    /// </summary>
    private bool RetireReceipts(IReadOnlyList<string> paths, string partPath)
    {
        var retired = true;
        foreach (var path in paths)
        {
            if (path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(path[..^".bak".Length]))
            {
                // The backup travels with its primary: retiring the primary removes it, and a
                // backup whose primary is already gone is checked on its own.
                continue;
            }

            if (!RecoverySidecar.TryDeleteByTransaction(path, _recordingId, partPath, out var error))
            {
                retired = false;
                _log.Warn("A recovery sidecar could not be retired; the next launch will reconcile it: " + path + " " + error);
            }
        }

        return retired;
    }

    private bool RemoveHistory(string path)
    {
        try
        {
            var removed = _history.TryRemove(path);
            if (!removed)
            {
                _log.Warn("The intermediate History entry could not be retired yet: " + path);
            }

            return removed;
        }
        catch (Exception ex)
        {
            _log.Warn("Cannot remove the intermediate history entry: " + ex.Message);
            return false;
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>
    /// Removes a private encoder temporary by handle only. The encoded hash is the strongest
    /// proof; when the encoder failed before one existed the object identity captured at creation
    /// is used. Without either proof the file is preserved: an unproven delete is never attempted.
    /// </summary>
    internal static bool TryDeleteEncoderTemporary(string path, string? encodedSha256, FileIdentity? identity)
    {
        if (!File.Exists(path)) return true;
        if (!string.IsNullOrWhiteSpace(encodedSha256))
        {
            using var verified = VerifiedAudioFile.TryOpen(path, encodedSha256);
            return verified is not null && verified.TryDelete();
        }

        if (identity is { } captured)
        {
            using var owned = OwnedFile.TryOpen(path, captured);
            return owned is not null && owned.TryDelete();
        }

        return false;
    }

    /// <summary>
    /// Removes a private encoder output that will not be published. The file object is reopened by
    /// identity and deleted by handle; a replacement at the pathname is never touched.
    /// </summary>
    private static bool TryRemoveFailedEncoderOutput(string path, string? encodedSha256)
    {
        if (!File.Exists(path)) return true;
        var identity = encodedSha256 ?? AudioIdentity.TryFileSha256(path);
        if (identity is null) return false;
        using var verified = VerifiedAudioFile.TryOpen(path, identity);
        return verified is not null && verified.TryDelete();
    }

    /// <summary>
    /// Deletes the partial file this session reserved, by object identity: a replacement at the
    /// pathname is preserved and reported. A missing file needs no deletion.
    /// </summary>
    private bool TryDeleteReservedPart(ReservedTarget target)
    {
        if (!File.Exists(target.PartPath)) return true;
        if (target.PartIdentity is not { } identity)
        {
            _log.Warn("The reserved partial file has no recorded identity; it was preserved: " + target.PartPath);
            return false;
        }

        using var owned = OwnedFile.TryOpen(target.PartPath, identity);
        if (owned is null)
        {
            _log.Warn("The reserved partial file was replaced; it was preserved: " + target.PartPath);
            return false;
        }

        return owned.TryDelete();
    }

    private void FinalizeCurrentSegment()
    {
        var writer = _writer;
        if (writer is null)
        {
            return;
        }

        try
        {
            writer.Complete();
            CommitStage("writer-completed");
            CommitSegment(writer);
        }
        finally
        {
            writer.Dispose();
            _writer = null;
            _target = null;
        }
    }

    private void CommitSegment(WavStreamWriter writer)
    {
        var target = _target ?? throw new InvalidOperationException("No reserved target.");
        var dataBytes = writer.DataBytes;
        if (dataBytes <= 0)
        {
            // Nothing was recorded. Both files are the empty reservations this session created,
            // and both are deleted by object identity so a replacement at either name survives.
            TryDeleteReservedPart(target);
            if (target.ReceiptIdentity is { } receiptIdentity)
            {
                using var reservedReceipt = OwnedFile.TryOpen(target.MetaPath, receiptIdentity);
                if (reservedReceipt is not null) reservedReceipt.TryDelete();
                else _log.Warn("The reserved receipt was replaced while the segment was empty; it was preserved: " + target.MetaPath);
            }

            _journal.Remove(target.PartPath);
            return;
        }

        if (!WavVerifier.Verify(target.PartPath, _targetFormat, dataBytes, out var verifyError))
        {
            throw new IOException($"Saved audio failed structural verification: {verifyError}");
        }

        CommitStage("wav-completed");
        CommitStage("verified");

        // The completed payload identity is established before publication. It binds the receipt
        // to this exact recording, so a same-length replacement can never inherit the transaction.
        var sourceWavSha256 = AudioIdentity.TryPcmSha256(
            target.PartPath, WavHeader.HeaderLength(_targetFormat), dataBytes);
        if (sourceWavSha256 is null)
        {
            NoteDurability("The completed audio payload could not be hashed; the transaction keeps structural verification only and the WAV is never deleted on inference alone.");
        }

        CommitStage("wav-hashed");

        var final = target.FinalPath;
        if (File.Exists(final))
        {
            final = FileNamer.NextFreePath(final);
        }

        Directory.CreateDirectory(target.Directory);
        CommitStage("receipts-before");

        var probe = RecoverySidecar.Probe(target.MetaPath, expected: null);
        string? receiptConflict = null;
        RecoveryMetadata metadata;
        if (probe.Ownership == ReceiptOwnership.Owned && probe.Metadata is not null)
        {
            metadata = probe.Metadata;
        }
        else
        {
            if (probe.Ownership != ReceiptOwnership.Missing)
            {
                // The canonical receipt name now holds something this transaction does not own.
                // Preserve it and fall back to the journal / fallback receipt.
                receiptConflict = probe.Error ?? "the canonical receipt is not owned by this transaction";
                NoteDurability("The canonical recording receipt was replaced or is unreadable and was preserved (" +
                               probe.Ownership + "); it was not overwritten. " + receiptConflict);
            }

            metadata = BuildMetadata(target);
        }

        metadata.RecordingId = _recordingId;
        metadata.BaseName = target.BaseName;
        metadata.PartPath = target.PartPath;
        metadata.State = JournalStates.Committing;
        metadata.FinalPath = final;
        metadata.OutputFormat = "WAV";
        metadata.SourceWavSha256 = sourceWavSha256;
        metadata.EncodedSha256 = null;
        metadata.Revision = AudioIdentity.NextRevision(
            Math.Max(metadata.Revision, FindJournalRevision(target.PartPath)));
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        // Reserve the exact final path in BOTH durable receipts BEFORE the rename. A crash
        // between the rename and the next receipt update then still tells the next launch which
        // file is the committed audio, without guessing a collision suffix.
        string? sidecarError = null;
        string? reserveWarning = null;
        var sidecarReserved = receiptConflict is null &&
                              RecoverySidecar.TryWrite(target.MetaPath, metadata, out sidecarError, out reserveWarning);
        if (reserveWarning is not null)
        {
            NoteDurability("The recording sidecar reserved the final path, but its previous generation was not kept: " + reserveWarning);
        }
        if (!sidecarReserved)
        {
            sidecarError = receiptConflict ?? sidecarError;
            sidecarReserved = WriteFallbackSidecar(target, metadata, out var fallbackPath, out sidecarError);
            if (sidecarReserved && fallbackPath is not null)
            {
                // Remember the receipt that actually landed; retirement must remove that one.
                metadata.RecoveredPath = fallbackPath;
            }
        }

        var journalReserved = _journal.Update(target.PartPath, e =>
        {
            e.TransactionId = _recordingId;
            e.Revision = metadata.Revision;
            e.State = JournalStates.Committing;
            e.FinalPath = final;
            e.SourceWavSha256 = sourceWavSha256;
        });
        CommitStage("journal-committing");

        if (!sidecarReserved && !journalReserved)
        {
            // Verified audio exists but no durable receipt names its final path. Keep it as the
            // discoverable .wav.part rather than renaming it to an unreceipted name.
            throw new IOException(
                "The audio was verified but no durable transaction receipt could be written (" +
                (sidecarError ?? _journal.LastError ?? "unknown persistence failure") +
                "). The partial file was kept for recovery.");
        }

        if (!sidecarReserved)
        {
            NoteDurability("The recording sidecar could not reserve the final path; the central journal was used for recovery identity. " + sidecarError);
        }

        if (!journalReserved)
        {
            NoteDurability("The central recovery journal could not record the committed path; the recording-folder sidecar was used. " + _journal.LastError);
        }

        File.Move(target.PartPath, final, overwrite: false);
        CommitStage("renamed");

        var duration = (double)dataBytes / _targetFormat.AverageBytesPerSecond;
        var size = SafeFileLength(final);

        metadata.State = JournalStates.Published;
        metadata.Revision = AudioIdentity.NextRevision(metadata.Revision);
        metadata.FinalPath = final;
        metadata.OutputFormat = "WAV";
        metadata.SourceWavSha256 = sourceWavSha256;
        metadata.DurationSeconds = duration;
        metadata.SizeBytes = size;
        metadata.CommittedAtUtc = DateTime.UtcNow;
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        if (receiptConflict is null)
        {
            if (!RecoverySidecar.TryWrite(target.MetaPath, metadata, out sidecarError, out var publishWarning))
            {
                NoteDurability("The recording sidecar could not be updated after the rename; the central journal keeps the exact committed path. " + sidecarError);
            }
            else if (publishWarning is not null)
            {
                NoteDurability("The recording sidecar was updated after the rename, but its previous generation was not kept: " + publishWarning);
            }
        }

        var journalPublished = _journal.Update(target.PartPath, e =>
        {
            e.State = JournalStates.Published;
            e.Revision = metadata.Revision;
            e.FinalPath = final;
            e.SourceWavSha256 = sourceWavSha256;
            e.DurationSeconds = duration;
            e.SizeBytes = size;
        });
        if (!journalPublished)
        {
            NoteDurability("The central journal could not record the published segment; the recording-folder sidecar keeps the exact committed path. " + _journal.LastError);
        }

        CommitStage("journal-published");

        _segments.Add(new SegmentInfo(
            target.PartPath, final, target.MetaPath, target.BaseName, duration, dataBytes, sourceWavSha256));
        Interlocked.Add(ref _finalizedBytes, dataBytes);
        Interlocked.Exchange(ref _liveBytes, 0);

        if (_outputFormat == OutputFormat.Wav)
        {
            var indexed = AddHistory(final, duration, size, "WAV", note: null);
            CommitStage("history");
            if (indexed)
            {
                RetireJournalEntry(target.PartPath);
                RetireSidecar(target);
            }
            else
            {
                MarkIncomplete("The recording is saved at " + final + " but could not be indexed; the recovery receipts were kept so the next launch can index it.");
            }

            _completedFiles.Add(final);
        }
        else
        {
            // The intermediate WAV is the only surviving recording until the MP3 conversion
            // commits; index it now so a crash between finalize and encode loses nothing. Both
            // receipts stay until the MP3 is verified, indexed and the WAV cleanup is decided.
            var indexed = AddHistory(final, duration, size, "WAV",
                "Intermediate WAV kept until the MP3 conversion completes.");
            CommitStage("history");
            if (!indexed)
            {
                MarkIncomplete("The intermediate WAV is saved at " + final + " but could not be indexed; the recovery receipts were kept for the next launch.");
            }
        }

        _log.Info($"Segment finalized: {final} ({duration:0.0} s)");
    }

    private bool WriteFallbackSidecar(
        ReservedTarget target,
        RecoveryMetadata metadata,
        out string? fallbackPath,
        out string? error)
    {
        // The canonical sidecar is unavailable, but the recording folder itself may still be
        // writable. A uniquely named claim beside the audio keeps the committed path recoverable
        // without overwriting the locked canonical receipt.
        fallbackPath = Path.Combine(target.Directory, target.BaseName + "-" + _recordingId[..8] + ".recovery.json");
        if (RecoverySidecar.TryWrite(fallbackPath, metadata, out error, out var backupWarning))
        {
            if (backupWarning is not null)
            {
                _log.Warn("The fallback recovery claim was updated without keeping its previous generation: " + backupWarning);
            }

            _log.Warn("The canonical recovery sidecar was unavailable; wrote a fallback claim: " + fallbackPath);
            return true;
        }

        fallbackPath = null;
        return false;
    }

    private void MarkIncomplete(string reason)
    {
        _incomplete = true;
        _incompleteReason ??= reason;
        _log.Error(reason);
    }

    private void RetireSidecar(ReservedTarget target)
    {
        var paths = new[]
        {
            target.MetaPath,
            target.MetaPath + ".bak",
            Path.Combine(target.Directory, target.BaseName + "-" + _recordingId[..8] + ".recovery.json"),
            Path.Combine(target.Directory, target.BaseName + "-" + _recordingId[..8] + ".recovery.json.bak"),
        };
        RetireReceipts(paths, target.PartPath);
    }

    private void RetireJournalEntry(string partPath)
    {
        if (!_journal.Remove(partPath))
        {
            _log.Error("The recovery journal entry could not be retired; the next launch will reconcile it: " + _journal.LastError);
        }
    }

    private bool AddHistory(string path, double durationSeconds, long sizeBytes, string format, string? note)
    {
        try
        {
            var entry = new HistoryEntry
            {
                Path = path,
                CreatedLocal = _startedLocal,
                DurationSeconds = durationSeconds,
                SizeBytes = sizeBytes,
                Format = format,
                Recovered = false,
                Note = note,
            };
            if (!_history.TryAdd(entry))
            {
                _log.Error("The recording is saved but its History entry could not be persisted: " + path + " - " + _history.LastSaveError);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _log.Error("Cannot add the recording to history", ex);
            return false;
        }
    }

    private TimeSpan TotalDuration()
    {
        var seconds = _segments.Sum(s => s.Duration);
        return TimeSpan.FromSeconds(seconds);
    }

    // ---------------------------------------------------------------- writer

    private WavStreamWriter OpenWriter(ReservedTarget target) =>
        WavStreamWriter.Adopt(target.TakeStream(), target.PartPath, _targetFormat, SegmentLimitBytesOverride ?? SegmentDataLimitBytes);

    private bool TryVerifyMp3(string mp3Path, TimeSpan? expectedDuration, out string? error)
    {
        if (Mp3VerifyHook is { } hook)
        {
            var result = hook(mp3Path, expectedDuration);
            error = result.Error;
            return result.Success;
        }

        return Mp3Encoder.TryVerifyMp3(mp3Path, expectedDuration, out _, out error);
    }


    private void WriterLoop()
    {
        var input = new byte[64 * 1024];
        var output = new byte[128 * 1024];
        var checkpoint = TimeSpan.FromSeconds(Math.Clamp(_settings().Advanced.RecoveryFlushSeconds, 0.5, 10));
        var sinceCheckpoint = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                WriterLoopHook?.Invoke();
                var queue = _queue;
                if (queue is null)
                {
                    break;
                }

                var read = queue.Read(input, 50);
                if (read == 0)
                {
                    if (_stopWriter && queue.BufferedBytes == 0)
                    {
                        break;
                    }

                    continue;
                }

                var converter = _converter ?? throw new InvalidOperationException("Converter missing.");
                var writer = _writer ?? throw new InvalidOperationException("Writer missing.");
                var produced = converter.Convert(new ReadOnlySpan<byte>(input, 0, read), ref output, out var peak);
                if (produced > 0)
                {
                    if (writer.DataBytes + produced > writer.MaxDataBytes)
                    {
                        RolloverSegment();
                        writer = _writer ?? throw new InvalidOperationException("Writer missing after rollover.");
                    }

                    writer.Write(new ReadOnlySpan<byte>(output, 0, produced));
                    Interlocked.Exchange(ref _liveBytes, writer.DataBytes);
                    PublishPeak(peak);
                }

                if (sinceCheckpoint.Elapsed >= checkpoint)
                {
                    writer.Checkpoint();
                    sinceCheckpoint.Restart();
                }
            }
        }
        catch (Exception ex)
        {
            _incomplete = true;
            _incompleteReason = "A disk write failed: " + ex.Message;
            _log.Error("Recording writer failed", ex);
            try
            {
                _writer?.Complete();
            }
            catch (Exception finalizeException)
            {
                _log.Error("The writer could not finalize after a failure", finalizeException);
            }

            var queue = _queue;
            queue?.Complete();
            ThreadPool.QueueUserWorkItem(_ => FatalStop("Recording stopped after a disk write error: " + ex.Message, ex));
        }
        finally
        {
            try { _writerDone?.Set(); } catch (ObjectDisposedException) { }
        }
    }

    private void RolloverSegment()
    {
        var writer = _writer ?? throw new InvalidOperationException("No writer to roll over.");
        writer.Complete();
        CommitSegment(writer);
        writer.Dispose();
        _writer = null;
        _target = null;

        var settings = _settings();
        _target = _namer.Reserve(
            _directory,
            settings.Files.ToNamingOptions(),
            AvoidedExtensions(_outputFormat));
        Volatile.Write(ref _activePartPath, _target.PartPath);
        TargetReservedHook?.Invoke(_target);
        _writer = OpenWriter(_target);
        WriteMetadata(_target);
        _journal.Add(new JournalEntry
        {
            PartPath = _target.PartPath,
            MetaPath = _target.MetaPath,
            FinalPath = DesiredOutputPath(_target),
            StartedUtc = DateTime.UtcNow,
            Format = _outputFormat == OutputFormat.Mp3 ? "MP3" : "WAV",
            State = JournalStates.Recording,
        });
        if (_journal.LastSaveState != JournalSaveState.Clean && _journal.LastSaveState != JournalSaveState.MergedExternalChanges)
        {
            NoteDurability("The central journal could not record the new segment; the recording-folder sidecar is the recovery source. " + (_journal.LastError ?? _journal.LastSaveState.ToString()));
        }
        _log.Info("Segment limit reached; continuing in " + _target.PartPath);
    }

    private void PublishPeak(float peak)
    {
        var scaled = (int)Math.Clamp(peak * 10000f, 0f, 10000f);
        if (Interlocked.Exchange(ref _levelScaled, scaled) != scaled)
        {
            LevelUpdated?.Invoke(this, new LevelUpdatedEventArgs { Peak = peak });
        }
    }

    // ---------------------------------------------------------------- capture

    private void OnDataAvailable(ReadOnlySpan<byte> buffer)
    {
        if (_stopWriter || buffer.IsEmpty) return;
        var queue = _queue;
        if (queue is null) return;
        queue.TryWrite(buffer);
    }

    private void OnCaptureStopped(Exception? exception)
    {
        if (exception is null) return;
        _incomplete = true;
        _incompleteReason = "The microphone stopped unexpectedly: " + exception.Message;
        ThreadPool.QueueUserWorkItem(_ => FatalStop("The microphone stopped unexpectedly: " + exception.Message, exception));
    }

    private void FatalStop(string message, Exception? exception)
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(20))) return;
        try
        {
            if (State is RecordingState.Recording or RecordingState.Paused or RecordingState.Starting)
            {
                LastError = message;
                // The stop path owns the single completion/error event for this session.
                StopCoreLocked(message, failure: true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DetachCapture()
    {
        var source = _source;
        _source = null;
        if (source is not null)
        {
            try
            {
                source.DataAvailable -= OnDataAvailable;
                source.Stopped -= OnCaptureStopped;
                source.Stop();
            }
            finally
            {
                source.Dispose();
            }
        }
    }

    private void ResumeCapture()
    {
        var source = _captureFactory.TryCreate(_captureDeviceId, out var captureError)
            ?? throw new InvalidOperationException(captureError ?? "The microphone is no longer available.");
        var format = source.SourceFormat;
        if (format != _sourceFormat)
        {
            _log.Info($"Capture format changed on resume: {_sourceFormat} -> {format}");
            _sourceFormat = format;
            _converter = new SampleConverter(format, _targetFormat);
        }

        _source = source;
        source.DataAvailable += OnDataAvailable;
        source.Stopped += OnCaptureStopped;
        source.Start();
    }

    // ---------------------------------------------------------------- metadata

    private string DesiredOutputPath(ReservedTarget target) =>
        _outputFormat == OutputFormat.Mp3
            ? Path.Combine(target.Directory, target.BaseName + ".mp3")
            : target.FinalPath;

    private static string[] AvoidedExtensions(OutputFormat format) =>
        format == OutputFormat.Mp3
            ? new[] { FileNamer.MetaSuffix, ".mp3" }
            : new[] { FileNamer.MetaSuffix };

    private void WriteMetadata(ReservedTarget target)
    {
        var metadata = BuildMetadata(target);
        // The receipt name was reserved with the audio name, so the first generation is written
        // through this process's own handle. It cannot land on an unrelated document.
        FileStream? reserved = null;
        try
        {
            reserved = target.TakeReceiptStream();
        }
        catch (InvalidOperationException)
        {
            reserved = null;
        }

        bool written;
        string? error;
        if (reserved is not null)
        {
            try
            {
                written = RecoverySidecar.TryWriteReserved(reserved, metadata, out error);
            }
            finally
            {
                reserved.Dispose();
            }
        }
        else
        {
            written = RecoverySidecar.TryWrite(target.MetaPath, metadata, out error);
        }

        if (!written)
        {
            // Without the beside-the-audio receipt the audio would be discoverable only through
            // the central journal. A recording whose durable local receipt cannot be created
            // must not start as if it were fully recoverable, and an unrelated document at the
            // receipt name is never replaced to make room.
            throw new IOException($"The recovery sidecar could not be written ({error}). The recording was not started.");
        }

        target.ReceiptWritten = true;
    }

    private RecoveryMetadata BuildMetadata(ReservedTarget target) => new()
    {
        SchemaVersion = RecoveryMetadata.CurrentSchemaVersion,
        RecordingId = _recordingId,
        BaseName = target.BaseName,
        IntendedOutputPath = DesiredOutputPath(target),
        PartPath = target.PartPath,
        Format = _targetFormat.Encoding.ToString(),
        OutputFormat = _outputFormat == OutputFormat.Mp3 ? "MP3" : "WAV",
        State = JournalStates.Recording,
        SampleRate = _targetFormat.SampleRate,
        Channels = _targetFormat.Channels,
        BitsPerSample = _targetFormat.BitsPerSample,
        BlockAlign = _targetFormat.BlockAlign,
        ByteRate = _targetFormat.AverageBytesPerSecond,
        StartedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow,
        AppVersion = typeof(RecordingEngine).Assembly.GetName().Version?.ToString() ?? "1.0.0",
    };

    private void NoteDurability(string message)
    {
        _durabilityNotice ??= message;
        _log.Warn(message);
    }

    // ---------------------------------------------------------------- helpers

    private void Transition(RecordingState next)
    {
        RecordingState old;
        lock (_stateLock)
        {
            if (_state == next) return;
            old = _state;
            _state = next;
        }

        StateChanged?.Invoke(this, new StateChangedEventArgs { OldState = old, NewState = next });
    }

    private void ResetSession()
    {
        _queue = null;
        _source = null;
        _converter = null;
        _writer = null;
        _target = null;
        Volatile.Write(ref _activePartPath, null);
        _writerThread = null;
        _stopWriter = false;
        _incomplete = false;
        _incompleteReason = null;
        _pendingWriterFinalization = false;
        try { _writerDone?.Dispose(); } catch { }
        _writerDone = null;
        Interlocked.Exchange(ref _liveBytes, 0);
        Interlocked.Exchange(ref _levelScaled, 0);
    }

    /// <summary>
    /// Test seam: invoked with the writability probe path after the probe stream closed. AsyncLocal
    /// so a test's hook flows into StartAsync's worker and cannot leak into a parallel test.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> WritabilityProbeHook = new();

    private static void EnsureWritableFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".fvr-write-{Environment.ProcessId}-{Guid.NewGuid():N}");
            FileIdentity? identity;
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None))
            {
                stream.WriteByte(0);
                identity = OwnedFile.TryGetIdentity(stream.SafeFileHandle);
            }

            WritabilityProbeHook.Value?.Invoke(probe);

            // The probe is deleted only through the identity captured while it was open. A
            // replacement at the probe name is somebody else's file and is never removed.
            if (identity is { } captured)
            {
                using var owned = OwnedFile.TryOpen(probe, captured);
                owned?.TryDelete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The recording folder is unavailable: {folder}. {ex.Message}", ex);
        }
    }

    private static void EnsureFreeSpace(string folder, int thresholdMb)
    {
        long freeMb;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return;
            freeMb = new DriveInfo(root).AvailableFreeSpace / (1024 * 1024);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return; // UNC or unusual mount: do not block on an unknown value
        }

        if (freeMb < thresholdMb)
        {
            throw new IOException($"Not enough free disk space in {folder}: {freeMb:N0} MB available, {thresholdMb:N0} MB required.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; recovery never depends on deleting a file.
        }
    }

    private readonly record struct SegmentInfo(
        string PartPath,
        string WavPath,
        string MetaPath,
        string BaseName,
        double Duration,
        long DataBytes,
        string? SourceWavSha256);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            // A recovery scan holds no session; stopping it would emit a spurious
            // "nothing was saved" error at shutdown.
            if (State is not (RecordingState.Idle or RecordingState.Error or RecordingState.Recovering))
            {
                StopCore("Application is closing", failure: false);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Stop during shutdown failed", ex);
        }

        var deferredDone = _deferredDone;
        if (_pendingWriterFinalization && deferredDone is not null)
        {
            try
            {
                if (deferredDone.Wait(_writerJoinTimeout))
                {
                    _log.Info("Deferred finalization completed before application exit.");
                }
                else
                {
                    _deferredCanceled = true;
                    _log.Error("Application exit while deferred finalization is pending; the .part and recovery journal were preserved for the next launch.");
                }
            }
            catch (Exception ex)
            {
                _log.Error("Waiting for deferred finalization during shutdown failed", ex);
            }
        }
    }
}
