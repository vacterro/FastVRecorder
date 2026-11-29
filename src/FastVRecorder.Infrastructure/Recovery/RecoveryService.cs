using System.Security.Cryptography;
using System.Text.Json;
using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.History;
using FastVRecorder.Core.Recovery;
using FastVRecorder.Core.Settings;
using FastVRecorder.Infrastructure.Audio;
using NAudio.Wave;

namespace FastVRecorder.Infrastructure.Recovery;

public sealed class RecoveredItem
{
    public required string Path { get; init; }
    public required string OriginalPart { get; init; }
    public required TimeSpan Duration { get; init; }
    public required long SizeBytes { get; init; }
    public required string Format { get; init; }
}

public sealed class RecoveryFailure
{
    public required string Path { get; init; }
    public required string Error { get; init; }
}

public sealed class RecoveryReport
{
    public List<RecoveredItem> Recovered { get; } = new();
    public List<RecoveryFailure> Failed { get; } = new();
    public int Scanned { get; set; }
}

/// <summary>
/// Finds .wav.part files left by a crash and rebuilds a verified, separately named WAV from the
/// physical audio bytes. The partial file and its sidecar are never deleted.
///
/// Markers and metadata are ADVISORY: they may point at a surviving output, but that output is
/// only trusted after its PCM payload is proven identical to the partial recording's payload.
/// </summary>
public sealed class RecoveryService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly PortableRoot _paths;
    private readonly RecordingJournal _journal;
    private readonly HistoryStore _history;
    private readonly ILog _log;
    private readonly Func<AppSettings> _settings;
    private readonly Func<string, bool>? _isActivePart;
    private readonly Func<string, TimeSpan?, bool>? _verifyMp3;
    private readonly object _runLock = new();

    /// <summary>Test seam: shrink the per-pass candidate window to prove scan progress.</summary>
    internal int? MaxCandidatesOverride;

    /// <summary>
    /// Test seam: invoked at each reconciliation stage (after indexing, before and after the
    /// destructive cleanup, before receipt retirement). Throwing simulates a crash; running a
    /// lock/unlock action proves retry semantics against the real ordering.
    /// </summary>
    internal Action<string>? StageHook;

    /// <summary>
    /// Test seam: invoked with the recovered output path immediately after the publication rename,
    /// so a test can prove that a competing file replacing the publication is neither indexed nor
    /// deleted.
    /// </summary>
    internal Action<string>? OutputPublishedHook;

    /// <summary>
    /// Test seam: invoked with the private scratch path once its object identity was captured and
    /// the writer closed, before verification. A test can replace the scratch name here and prove
    /// that failure cleanup keeps the replacement.
    /// </summary>
    internal Action<string>? ScratchCreatedHook;

    private void Stage(string stage) => StageHook?.Invoke(stage);

    // Recovery is a startup housekeeping task, not a filesystem crawler: bound both dimensions
    // so a malformed tree or a redirected ancestor cannot stall the launch.
    private const int MaxScannedFolders = 2000;
    private const int MaxRecoveryCandidates = 10000;
    private const int MaxCatalogEntries = MaxRecoveryCandidates * 10;

    public RecoveryService(
        PortableRoot paths,
        RecordingJournal journal,
        HistoryStore history,
        ILog log,
        Func<AppSettings> settings,
        Func<string, bool>? isActivePart = null,
        Func<string, TimeSpan?, bool>? verifyMp3 = null)
    {
        _paths = paths;
        _journal = journal;
        _history = history;
        _log = log;
        _settings = settings;
        _isActivePart = isActivePart;
        _verifyMp3 = verifyMp3;
    }

    public RecoveryReport RecoverAll(CancellationToken cancellationToken = default, bool retryUnrecoverable = false)
    {
        // One coordinator per process: the startup scan and the user Retry Recovery must never
        // recover the same partial twice (which would publish duplicate, independently named outputs).
        lock (_runLock)
        {
            var report = new RecoveryReport();
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sidecarCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = EnumerateFolders().Select(SafeFullPath).Where(p => p is not null).Select(p => p!).ToList();
            if (!_journal.CanSave || !string.IsNullOrWhiteSpace(_journal.LoadDetail))
            {
                _log.Warn("The recording journal is degraded; folder scanning and recording-folder receipts are the remaining recovery sources: " +
                          (_journal.LoadDetail ?? _journal.LastError));
            }

            foreach (var entry in _journal.Snapshot())
            {
                var part = entry.PartPath;
                if (string.IsNullOrWhiteSpace(part) ||
                    !part.EndsWith(FileNamer.PartSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    // The journal is app-owned, but never let a damaged/edited entry turn an
                    // arbitrary file into a recovery source (and a sibling output).
                    _log.Warn("Ignoring a journal entry that does not name a .wav.part file: " + part);
                    continue;
                }

                string full;
                try { full = Path.GetFullPath(part); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    _log.Warn("Ignoring a journal entry with an invalid path: " + part);
                    continue;
                }

                if (HasRedirectedAncestor(roots, full))
                {
                    // A journal path outside the configured roots is supported (moved or
                    // external storage), but only when its directory chain is real: a
                    // redirected ancestor would make recovery write somewhere unexpected.
                    _log.Warn("Ignoring a journal entry whose directory chain is redirected: " + full);
                    continue;
                }

                if (File.Exists(full))
                {
                    candidates.Add(full);
                }
                else
                {
                    // The volume may simply be disconnected; keep the journal so reconnecting retries.
                    _log.Warn("Journal part is currently unavailable: " + full);
                }
            }

            foreach (var folder in roots.Where(Directory.Exists))
            {
                if (candidates.Count + sidecarCandidates.Count >= MaxCatalogEntries) break;
                ScanFolder(folder, candidates, sidecarCandidates);
            }

            // A bounded pass must still make progress across launches. The persisted watermark
            // selects the next lexicographic window; once the end is reached the window wraps, so
            // inconclusive items and newly appeared low-sorted names are retried too.
            var cursor = RecoveryScanCursor.Load(_paths.RecoveryScanCursorPath);
            var catalog = candidates.Concat(sidecarCandidates)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var start = 0;
            if (catalog.Count > 0 && !string.IsNullOrWhiteSpace(cursor.After))
            {
                var next = catalog.FindIndex(p => string.Compare(p, cursor.After, StringComparison.OrdinalIgnoreCase) > 0);
                start = next < 0 ? 0 : next;
            }

            var maxCandidates = MaxCandidatesOverride is > 0 ? MaxCandidatesOverride.Value : MaxRecoveryCandidates;
            var batch = new List<string>();
            for (var i = 0; i < catalog.Count && batch.Count < maxCandidates; i++)
            {
                batch.Add(catalog[(start + i) % catalog.Count]);
            }

            if (catalog.Count > maxCandidates)
            {
                _log.Info($"Recovery is bounded to {maxCandidates} of {catalog.Count} candidates this pass; the scan resumes at the next window on the next launch.");
            }

            var batchSet = new HashSet<string>(batch, StringComparer.OrdinalIgnoreCase);
            candidates.RemoveWhere(p => !batchSet.Contains(p));
            sidecarCandidates.RemoveWhere(p => !batchSet.Contains(p));

            var conclusions = new List<(string Path, bool Conclusive)>();
            foreach (var active in candidates.Where(p => _isActivePart?.Invoke(p) == true))
            {
                // Owned by a recording that is still running: retry on a later pass.
                conclusions.Add((active, false));
            }

            // Group by the directory that recovery would publish into. A cross-session exclusive
            // lease on that directory serializes every coordinator sharing the folder, including
            // a second portable installation and another Windows session.
            var partWork = candidates
                .Where(p => _isActivePart?.Invoke(p) != true)
                .Select(p => (Part: p, Directory: TryGetDirectory(p)))
                .Where(x => x.Directory is not null)
                .OrderBy(x => x.Part, StringComparer.OrdinalIgnoreCase)
                .GroupBy(x => x.Directory!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Part).ToList(), StringComparer.OrdinalIgnoreCase);

            var sidecarWork = sidecarCandidates
                .Select(p => (Path: p, Directory: TryGetDirectory(p)))
                .Where(x => x.Directory is not null)
                .OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .GroupBy(x => x.Directory!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Path).ToList(), StringComparer.OrdinalIgnoreCase);

            // Published transactions are reconciled under the same directory lease as ordinary
            // part recovery, so two coordinators cannot publish from the same receipts either.
            var publishedWork = PublishedWorkByDirectory(roots, report);
            var handledSidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var directories = partWork.Keys.Concat(sidecarWork.Keys).Concat(publishedWork.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);

            foreach (var directory in directories)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (!Directory.Exists(directory))
                {
                    // Never create a disconnected recording folder just to take its lease. The
                    // receipts stay so a reconnected volume is retried on the next launch.
                    var missing = "Recovery for " + directory + " was skipped because the recording folder is unavailable.";
                    _log.Warn(missing);
                    if (partWork.TryGetValue(directory, out var missingParts))
                    {
                        foreach (var item in missingParts)
                        {
                            conclusions.Add((item, false));
                            report.Failed.Add(new RecoveryFailure { Path = item, Error = missing });
                        }
                    }

                    foreach (var key in sidecarWork.TryGetValue(directory, out var missingSidecars)
                                 ? missingSidecars
                                 : Enumerable.Empty<string>())
                    {
                        conclusions.Add((key, false));
                    }

                    foreach (var key in publishedWork.TryGetValue(directory, out var missingPublished)
                                 ? missingPublished.Select(e => e.PartPath)
                                 : Enumerable.Empty<string>())
                    {
                        conclusions.Add((key, false));
                    }

                    continue;
                }

                using var lease = TryAcquireFolderLease(directory, out var leaseError);
                if (lease is null)
                {
                    var message = "Recovery for " + directory + " was skipped: exclusive folder ownership could not be acquired. " + leaseError;
                    _log.Error(message);
                    if (partWork.TryGetValue(directory, out var skippedParts))
                    {
                        foreach (var item in skippedParts)
                        {
                            conclusions.Add((item, false));
                            report.Failed.Add(new RecoveryFailure { Path = item, Error = message });
                        }
                    }

                    if (sidecarWork.TryGetValue(directory, out var skippedSidecars))
                    {
                        foreach (var item in skippedSidecars)
                        {
                            conclusions.Add((item, false));
                        }
                    }

                    if (publishedWork.TryGetValue(directory, out var skippedPublished))
                    {
                        foreach (var item in skippedPublished)
                        {
                            conclusions.Add((item.PartPath, false));
                            report.Failed.Add(new RecoveryFailure { Path = item.PartPath, Error = message });
                        }
                    }

                    continue;
                }

                if (publishedWork.TryGetValue(directory, out var publishedEntries))
                {
                    foreach (var entry in publishedEntries)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        try
                        {
                            conclusions.Add((entry.PartPath,
                                ReconcilePublishedJournalEntry(entry, report, roots, handledSidecars)));
                        }
                        catch (Exception ex)
                        {
                            _log.Error("Reconciling a published recording receipt failed for " + entry.PartPath, ex);
                            report.Failed.Add(new RecoveryFailure { Path = entry.PartPath, Error = ex.Message });
                            conclusions.Add((entry.PartPath, false));
                        }
                    }
                }

                if (sidecarWork.TryGetValue(directory, out var sidecars))
                {
                    foreach (var sidecar in sidecars)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        if (handledSidecars.Contains(sidecar))
                        {
                            conclusions.Add((sidecar, true));
                            continue;
                        }

                        if (!File.Exists(sidecar))
                        {
                            conclusions.Add((sidecar, true));
                            continue;
                        }

                        try
                        {
                            conclusions.Add((sidecar, ReconcileSidecar(sidecar, report, roots)));
                        }
                        catch (Exception ex)
                        {
                            _log.Error("Reconciling a recording-folder receipt failed for " + sidecar, ex);
                            report.Failed.Add(new RecoveryFailure { Path = sidecar, Error = ex.Message });
                            conclusions.Add((sidecar, false));
                        }
                    }
                }

                if (!partWork.TryGetValue(directory, out var parts)) continue;

                foreach (var part in parts)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    if (_isActivePart?.Invoke(part) == true)
                    {
                        // A recording that started before the scan finished owns this part.
                        conclusions.Add((part, false));
                        continue;
                    }

                    if (IsReparsePoint(part))
                    {
                        _log.Warn("Refusing to recover a partial file that is itself a reparse point: " + part);
                        report.Failed.Add(new RecoveryFailure
                        {
                            Path = part,
                            Error = "The partial file is a link/reparse point; recovery will not follow it.",
                        });
                        conclusions.Add((part, true));
                        continue;
                    }

                    var ownership = ProbePartOwnership(part);
                    if (ownership != PartOwnership.Free)
                    {
                        // OS-enforced, so a paused or buffered writer that has not grown the file
                        // recently is still recognized. Never snapshot a held file.
                        _log.Warn(ownership == PartOwnership.Held
                            ? "Skipping a partial recording held open by a live writer: " + part
                            : "Skipping a partial recording whose ownership cannot be verified: " + part);
                        if (ownership == PartOwnership.Unknown)
                        {
                            // A live writer is expected and silent; an unverifiable owner is a
                            // real inability to protect the file and must be visible.
                            report.Failed.Add(new RecoveryFailure
                            {
                                Path = part,
                                Error = "Recovery was skipped because the partial file's ownership could not be verified; it will be retried.",
                            });
                        }

                        conclusions.Add((part, false));
                        continue;
                    }

                    report.Scanned++;
                    try
                    {
                        // Keep an OS guard handle for the whole operation: a writer that appears
                        // after the ownership probe cannot obtain write/delete access, and the
                        // source identity is checked again before anything is published.
                        using var guard = TryOpenSourceGuard(part, out var guardError);
                        if (guard is null)
                        {
                            if (guardError is not null)
                            {
                                report.Failed.Add(new RecoveryFailure
                                {
                                    Path = part,
                                    Error = "Recovery was skipped because the partial file could not be held: " + guardError,
                                });
                            }

                            conclusions.Add((part, !File.Exists(part)));
                            continue;
                        }

                        var recovered = RecoverOne(part, report, retryUnrecoverable, guard);
                        if (recovered is not null)
                        {
                            report.Recovered.Add(recovered);
                            conclusions.Add((part, true));
                        }
                        else
                        {
                            // A permanent receipt or a vanished part is conclusive; a transient
                            // I/O or ownership problem must be retried on the next pass.
                            var basePath = part.EndsWith(FileNamer.PartSuffix, StringComparison.OrdinalIgnoreCase)
                                ? part[..^FileNamer.PartSuffix.Length]
                                : part;
                            conclusions.Add((part,
                                !File.Exists(part) ||
                                File.Exists(basePath + ".unrecoverable.json") ||
                                HasDurablyIndexedRecovery(part, basePath)));
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Error("Recovery failed for " + part, ex);
                        report.Failed.Add(new RecoveryFailure { Path = part, Error = ex.Message });
                        conclusions.Add((part, false));
                    }
                }
            }

            if (!cancellationToken.IsCancellationRequested && batch.Count > 0)
            {
                var conclusive = new HashSet<string>(
                    conclusions.Where(c => c.Conclusive).Select(c => c.Path),
                    StringComparer.OrdinalIgnoreCase);
                var allConclusive = batch.All(conclusive.Contains);
                if (allConclusive)
                {
                    cursor.Save(batch.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Last());
                }
                else
                {
                    // Keep the previous watermark so the same window (and its live writers or
                    // unreadable volumes) is retried; later windows are not skipped silently.
                    _log.Info("Recovery left the scan watermark unchanged because at least one candidate must be retried.");
                }
            }

            if (report.Recovered.Count > 0)
            {
                _log.Info($"Recovered {report.Recovered.Count} partial recording(s).");
            }

            return report;
        }
    }

    private static string? SafeFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsUnderAnyRoot(IReadOnlyList<string> roots, string path) =>
        roots.Any(root => PathSafety.IsUnder(root, path));

    /// <summary>
    /// True when a journal-derived path is redirected. A configured root may itself be a real
    /// path chosen by the user; every directory BELOW it must be real. A path outside every root
    /// (moved/external storage) must have a fully real directory chain.
    /// </summary>
    private static bool HasRedirectedAncestor(IReadOnlyList<string> roots, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            string? matchedRoot = null;
            foreach (var root in roots)
            {
                if (PathSafety.IsUnder(root, full))
                {
                    matchedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                    break;
                }
            }

            var parent = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(parent))
            {
                if (matchedRoot is not null &&
                    string.Equals(Path.TrimEndingDirectorySeparator(parent), matchedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) return true;
                var next = Path.GetDirectoryName(parent);
                if (string.Equals(next, parent, StringComparison.OrdinalIgnoreCase)) break;
                parent = next;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private enum CleanupOutcome
    {
        NotRequired,
        Completed,
        Deferred,
        UnsafeIdentityMismatch,
        PersistenceFailure,
    }

    /// <summary>One receipt's claim about the same recording transaction.</summary>
    private sealed record TransactionClaim(
        string PartPath,
        string? MetaPath,
        string? FinalPath,
        string? IntermediatePath,
        string State,
        double? DurationSeconds,
        string? TransactionId,
        long Revision,
        string? SourceWavSha256,
        string? EncodedSha256,
        DateTime StartedUtc)
    {
        public static TransactionClaim FromJournal(JournalEntry entry) => new(
            entry.PartPath,
            entry.MetaPath,
            entry.FinalPath,
            entry.IntermediatePath,
            entry.State,
            entry.DurationSeconds,
            entry.TransactionId,
            entry.Revision,
            entry.SourceWavSha256,
            entry.EncodedSha256,
            entry.StartedUtc);

        public static TransactionClaim FromSidecar(string sidecarPath, RecoveryMetadata metadata) => new(
            metadata.PartPath,
            sidecarPath,
            metadata.FinalPath,
            metadata.IntermediatePath,
            metadata.State,
            metadata.DurationSeconds,
            metadata.RecordingId,
            metadata.Revision,
            metadata.SourceWavSha256,
            metadata.EncodedSha256,
            metadata.StartedAtUtc);
    }

    private sealed record SidecarClaim(string Path, RecoveryMetadata Metadata);

    private sealed record ReceiptOrder(bool Conflict, bool SidecarAuthoritative, string? Reason);

    /// <summary>
    /// Published transactions are grouped by the directory that owns the reserved output. They are
    /// reconciled under that directory's exclusive lease, exactly like ordinary part recovery.
    /// </summary>
    private Dictionary<string, List<JournalEntry>> PublishedWorkByDirectory(
        IReadOnlyList<string> roots,
        RecoveryReport report)
    {
        var work = new Dictionary<string, List<JournalEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _journal.Snapshot())
        {
            if (string.Equals(entry.State, JournalStates.Recording, StringComparison.OrdinalIgnoreCase)) continue;
            if (_isActivePart?.Invoke(entry.PartPath) == true) continue;
            if (string.IsNullOrWhiteSpace(entry.FinalPath)) continue;

            if (!IsPartPath(entry.PartPath))
            {
                // The journal is app-owned, but a damaged entry must not turn an arbitrary file
                // into a published recording.
                _log.Warn("A published journal entry does not name a .wav.part transaction: " + entry.PartPath);
                continue;
            }

            string finalPath;
            try { finalPath = Path.GetFullPath(entry.FinalPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _log.Warn("A published journal entry has an invalid final path: " + entry.FinalPath);
                continue;
            }

            if (HasRedirectedAncestor(roots, finalPath))
            {
                _log.Warn("A published journal entry whose directory chain is redirected is ignored: " + finalPath);
                continue;
            }

            if (!IsDerivedOutputOf(entry.PartPath, finalPath))
            {
                // Recovery only publishes next to its source and only under a name derived from
                // the reserved recording. A receipt that names another directory or an unrelated
                // file is not trusted to index an arbitrary recording.
                _log.Warn("A published journal entry names an unrelated output: " + finalPath);
                continue;
            }

            if (IsReparsePoint(finalPath))
            {
                _log.Warn("Refusing to reconcile a published file that is a reparse point: " + finalPath);
                continue;
            }

            var directory = TryGetDirectory(finalPath) ?? TryGetDirectory(entry.PartPath);
            if (directory is null) continue;
            if (!work.TryGetValue(directory, out var list))
            {
                work[directory] = list = new List<JournalEntry>();
            }

            list.Add(entry);
        }

        return work;
    }

    /// <summary>
    /// Reconciles one published journal receipt only after comparing it with every beside-the-audio
    /// receipt for the same transaction. The higher transaction revision wins; equal revisions must
    /// describe the same state, otherwise both receipts are preserved and nothing is deleted.
    /// </summary>
    private bool ReconcilePublishedJournalEntry(
        JournalEntry entry,
        RecoveryReport report,
        IReadOnlyList<string> roots,
        HashSet<string> handledSidecars)
    {
        if (File.Exists(entry.PartPath))
        {
            // The genuine source part still exists: the part scan owns the actual outcome, and a
            // competing final-path file must never be adopted over it.
            return true;
        }

        var sidecars = ReadTransactionSidecars(entry.PartPath, entry.MetaPath);

        var order = OrderReceipts(entry, sidecars);
        if (order.Conflict)
        {
            var reason = order.Reason ??
                         "Conflicting journal and recording-folder receipts; no authoritative transaction state could be established.";
            _log.Error("Conflicting transaction receipts for " + entry.PartPath + ": " + reason);
            report.Failed.Add(new RecoveryFailure
            {
                Path = entry.PartPath,
                Error = reason + " Both receipts were preserved and no audio was deleted.",
            });
            return true;
        }

        if (order.SidecarAuthoritative)
        {
            // The newer sidecar pass reconciles the transaction; this stale journal entry stays
            // untouched until that succeeds.
            return true;
        }

        var claim = TransactionClaim.FromJournal(entry);
        if (!TryResolvePublishedCandidate(claim, out var candidate, out var format, out var duration, out var size))
        {
            _log.Warn("A published journal entry points at no verifiable audio; the receipt is kept: " + entry.PartPath);
            report.Failed.Add(new RecoveryFailure
            {
                Path = entry.PartPath,
                Error = "A published recording receipt names no verifiable audio; it was kept so a reconnected volume can be retried.",
            });
            return true;
        }

        var created = entry.StartedUtc == default ? File.GetCreationTime(candidate) : entry.StartedUtc.ToLocalTime();
        if (!EnsureIndexed(candidate, entry.PartPath, created, duration, size, format,
                "Reconciled after an interrupted finalization.", report))
        {
            return false;
        }

        Stage("indexed");
        var cleanup = CleanupIntermediateAfterVerifiedMp3(claim, candidate, format, report);
        if (!CanRetireReceipts(cleanup))
        {
            report.Failed.Add(new RecoveryFailure { Path = entry.PartPath, Error = DescribeCleanupFailure(cleanup) });
            return cleanup != CleanupOutcome.UnsafeIdentityMismatch;
        }

        Stage("receipts-before-retire");
        foreach (var sidecar in sidecars)
        {
            handledSidecars.Add(sidecar.Path);
        }

        if (!_journal.Remove(entry.PartPath))
        {
            _log.Warn("A reconciled journal receipt could not be retired: " + _journal.LastError);
            report.Failed.Add(new RecoveryFailure
            {
                Path = entry.PartPath,
                Error = "The audio was reconciled and cleaned, but the journal receipt could not be retired; the receipt was kept for a retry. " + _journal.LastError,
            });
            return false;
        }

        foreach (var sidecar in sidecars)
        {
            if (!TryDeleteReceipt(sidecar.Path, sidecar.Metadata))
            {
                _log.Warn("A reconciled recording-folder receipt could not be retired; it will be retried: " + sidecar.Path);
                report.Failed.Add(new RecoveryFailure
                {
                    Path = entry.PartPath,
                    Error = "The audio was reconciled but a recording-folder receipt could not be retired; it was kept for a retry.",
                });
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Every app-created beside-the-audio receipt for this exact part transaction: the canonical
    /// name, the transaction's fallback name and any fallback that was written for the recording
    /// id. Bounded to the transaction's own directory and name.
    /// </summary>
    private List<SidecarClaim> ReadTransactionSidecars(string partPath, string? metaPath)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(metaPath)) paths.Add(metaPath!);

        var directory = TryGetDirectory(partPath);
        if (directory is not null)
        {
            try
            {
                var partName = Path.GetFileName(Path.GetFullPath(partPath));
                var stem = partName.EndsWith(FileNamer.PartSuffix, StringComparison.OrdinalIgnoreCase)
                    ? partName[..^FileNamer.PartSuffix.Length]
                    : partName;
                if (stem.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^4];
                }

                paths.Add(Path.Combine(directory, stem + ".wav" + FileNamer.MetaSuffix));
                foreach (var path in Directory.EnumerateFiles(directory, stem + "*.recovery.json", SearchOption.TopDirectoryOnly).Take(20))
                {
                    paths.Add(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A directory that cannot be enumerated still leaves the explicit sidecar path.
            }
        }

        var claims = new List<SidecarClaim>();
        foreach (var path in paths)
        {
            if (!File.Exists(path)) continue;
            if (!IsSidecarOfTransaction(partPath, path)) continue;
            var metadata = RecoverySidecar.TryRead(path, out var readError);
            if (metadata is null)
            {
                if (!string.IsNullOrWhiteSpace(readError))
                {
                    _log.Warn("A transaction receipt is malformed and was kept: " + path + " " + readError);
                }

                continue;
            }

            if (!RecoverySidecar.IsCompletedClaim(metadata)) continue;
            claims.Add(new SidecarClaim(path, metadata));
        }

        return claims;
    }

    private static ReceiptOrder OrderReceipts(JournalEntry entry, IReadOnlyList<SidecarClaim> sidecars)
    {
        if (sidecars.Count == 0) return new ReceiptOrder(false, false, null);

        SidecarClaim? best = null;
        foreach (var claim in sidecars)
        {
            if (!SameTransactionIdentity(entry.TransactionId, claim.Metadata.RecordingId))
            {
                return new ReceiptOrder(true, false,
                    "The journal and the recording-folder receipt name different transaction identities.");
            }

            if (best is null || claim.Metadata.Revision > best.Metadata.Revision)
            {
                best = claim;
            }
        }

        if (best is null) return new ReceiptOrder(false, false, null);
        if (best.Metadata.Revision > entry.Revision) return new ReceiptOrder(false, true, null);
        if (best.Metadata.Revision < entry.Revision) return new ReceiptOrder(false, false, null);

        // Equal revisions (including two legacy receipts without one) must describe the same
        // state to be trusted. Any disagreement is a conflict, never a silent precedence rule.
        if (ReceiptsAgree(JournalClaim(entry), TransactionClaim.FromSidecar(best.Path, best.Metadata)))
        {
            return new ReceiptOrder(false, false, null);
        }

        return new ReceiptOrder(true, false,
            "The journal and the recording-folder receipt claim different states at the same transaction revision.");
    }

    private ReceiptOrder OrderOne(JournalEntry entry, RecoveryMetadata sidecar)
    {
        if (!SameTransactionIdentity(entry.TransactionId, sidecar.RecordingId))
        {
            return new ReceiptOrder(true, false,
                "The journal and the recording-folder receipt name different transaction identities.");
        }

        if (sidecar.Revision > entry.Revision) return new ReceiptOrder(false, true, null);
        if (sidecar.Revision < entry.Revision) return new ReceiptOrder(false, false, null);
        if (ReceiptsAgree(JournalClaim(entry), TransactionClaim.FromSidecar(string.Empty, sidecar)))
        {
            return new ReceiptOrder(false, true, null);
        }

        return new ReceiptOrder(true, false,
            "The journal and the recording-folder receipt claim different states at the same transaction revision.");
    }

    private static TransactionClaim JournalClaim(JournalEntry entry) => TransactionClaim.FromJournal(entry);

    private static bool SameTransactionIdentity(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) ||
        string.IsNullOrWhiteSpace(right) ||
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool ReceiptsAgree(TransactionClaim left, TransactionClaim right) =>
        string.Equals(left.State ?? string.Empty, right.State ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(NormalizedPath(left.FinalPath), NormalizedPath(right.FinalPath), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(NormalizedPath(left.IntermediatePath), NormalizedPath(right.IntermediatePath), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.SourceWavSha256 ?? string.Empty, right.SourceWavSha256 ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.EncodedSha256 ?? string.Empty, right.EncodedSha256 ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string NormalizedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private JournalEntry? FindJournalEntry(string partPath)
    {
        var full = SafeFullPath(partPath);
        if (full is null) return null;
        foreach (var entry in _journal.Snapshot())
        {
            var other = SafeFullPath(entry.PartPath);
            if (other is not null && string.Equals(full, other, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// A published transaction resolves to exactly one verified candidate. Explicit paths bind the
    /// candidate; the receipt's content identity (PCM hash for WAV, encoded-file hash for MP3) is
    /// revalidated where it exists. An MP3 without a recorded encoded identity is never adopted
    /// while the intermediate WAV survives, and a legacy receipt never authorizes deletion.
    /// </summary>
    private bool TryResolvePublishedCandidate(
        TransactionClaim claim,
        out string candidate,
        out string format,
        out double duration,
        out long size)
    {
        candidate = string.Empty;
        format = string.Empty;
        duration = 0;
        size = 0;

        var expected = claim.DurationSeconds is > 0
            ? TimeSpan.FromSeconds(claim.DurationSeconds.Value)
            : (TimeSpan?)null;

        if (!string.IsNullOrWhiteSpace(claim.FinalPath) &&
            IsDerivedOutputOf(claim.PartPath, claim.FinalPath!) &&
            !IsReparsePoint(claim.FinalPath!))
        {
            var extension = Path.GetExtension(claim.FinalPath!);
            if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(claim.FinalPath!) &&
                !string.IsNullOrWhiteSpace(claim.EncodedSha256) &&
                AudioIdentity.MatchesFile(claim.FinalPath!, claim.EncodedSha256) &&
                Mp3IsVerified(claim.FinalPath!, expected, out var mp3Duration))
            {
                candidate = claim.FinalPath!;
                format = "MP3";
                duration = claim.DurationSeconds ?? mp3Duration.TotalSeconds;
                size = TryGetFileLength(claim.FinalPath!) ?? 0;
                return true;
            }

            if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(claim.FinalPath!) &&
                TryVerifyCommittedWav(claim.FinalPath!, out var wavDuration, out var wavSize, out var wavDataBytes) &&
                MatchesClaimedPayload(claim, claim.FinalPath!, wavDataBytes))
            {
                candidate = claim.FinalPath!;
                format = "WAV";
                duration = claim.DurationSeconds ?? wavDuration;
                size = wavSize;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(claim.IntermediatePath) &&
            IsDerivedOutputOf(claim.PartPath, claim.IntermediatePath!) &&
            Path.GetExtension(claim.IntermediatePath!).Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(claim.IntermediatePath!) &&
            TryVerifyCommittedWav(claim.IntermediatePath!, out var intermediateDuration, out var intermediateSize, out var intermediateDataBytes) &&
            MatchesClaimedPayload(claim, claim.IntermediatePath!, intermediateDataBytes))
        {
            candidate = claim.IntermediatePath!;
            format = "WAV";
            duration = claim.DurationSeconds ?? intermediateDuration;
            size = intermediateSize;
            return true;
        }

        return false;
    }

    private static bool MatchesClaimedPayload(TransactionClaim claim, string path, long dataBytes)
    {
        // A legacy receipt has no content identity. Its candidate may still be indexed because
        // that is non-destructive, but it can never authorize deletion.
        if (string.IsNullOrWhiteSpace(claim.SourceWavSha256)) return true;
        var offset = WavHeader.DataOffsetOf(path);
        return offset >= 0 && AudioIdentity.MatchesPcm(path, offset, dataBytes, claim.SourceWavSha256);
    }

    private bool Mp3IsVerified(string path, TimeSpan? expected, out TimeSpan duration)
    {
        if (_verifyMp3 is { } verifier)
        {
            var ok = verifier(path, expected);
            duration = expected ?? TimeSpan.Zero;
            if (ok && duration <= TimeSpan.Zero)
            {
                // A test/pluggable verifier that cannot report a duration still proves decodability.
                duration = TimeSpan.FromMilliseconds(1);
            }

            return ok;
        }

        return Mp3Encoder.TryVerifyMp3(path, expected, out duration, out _);
    }

    /// <summary>
    /// After a verified MP3 has been indexed, the explicit intermediate WAV recorded by the
    /// transaction may be removed. Both the MP3 identity and the WAV payload identity must be
    /// proven and the MP3 is revalidated under a read guard immediately before deletion. A failed
    /// removal or History retirement is reported as an actionable outcome so the receipts stay.
    /// </summary>
    private CleanupOutcome CleanupIntermediateAfterVerifiedMp3(
        TransactionClaim claim,
        string candidate,
        string candidateFormat,
        RecoveryReport report)
    {
        if (!string.Equals(candidateFormat, "MP3", StringComparison.OrdinalIgnoreCase)) return CleanupOutcome.NotRequired;
        if (string.IsNullOrWhiteSpace(claim.IntermediatePath)) return CleanupOutcome.NotRequired;
        if (!IsDerivedOutputOf(claim.PartPath, claim.IntermediatePath!)) return CleanupOutcome.UnsafeIdentityMismatch;
        if (string.Equals(NormalizedPath(claim.IntermediatePath), NormalizedPath(candidate), StringComparison.OrdinalIgnoreCase))
        {
            return CleanupOutcome.NotRequired;
        }

        if (!File.Exists(claim.IntermediatePath))
        {
            return RetireIntermediateHistory(claim.IntermediatePath!, report);
        }

        if (string.IsNullOrWhiteSpace(claim.SourceWavSha256))
        {
            // Without the recorded source identity the WAV cannot be proven to belong to this
            // transaction. A plausible name, format or duration is not proof.
            return CleanupOutcome.UnsafeIdentityMismatch;
        }

        if (!TryVerifyCommittedWav(claim.IntermediatePath!, out var wavDuration, out var wavSize, out var wavDataBytes))
        {
            return CleanupOutcome.UnsafeIdentityMismatch;
        }

        var wavOffset = WavHeader.DataOffsetOf(claim.IntermediatePath!);
        if (wavOffset < 0 ||
            !AudioIdentity.MatchesPcm(claim.IntermediatePath!, wavOffset, wavDataBytes, claim.SourceWavSha256))
        {
            return CleanupOutcome.UnsafeIdentityMismatch;
        }

        Stage("cleanup-before-delete");
        using (var guard = AudioIdentity.TryOpenReadGuard(candidate))
        {
            if (guard is null ||
                !string.Equals(AudioIdentity.Sha256(guard), claim.EncodedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return CleanupOutcome.UnsafeIdentityMismatch;
            }

            using var verifiedWav = VerifiedAudioFile.TryOpen(claim.IntermediatePath!, claim.SourceWavSha256, verifyContent: false);
            var wavProven = verifiedWav is not null &&
                            verifiedWav.MatchesPcm(wavOffset, wavDataBytes, claim.SourceWavSha256);
            if (!wavProven || !verifiedWav!.TryDelete())
            {
                if (!_history.Snapshot().Any(e => string.Equals(e.Path, claim.IntermediatePath, StringComparison.OrdinalIgnoreCase)))
                {
                    _history.TryAdd(new HistoryEntry
                    {
                        Path = claim.IntermediatePath!,
                        CreatedLocal = DateTime.Now,
                        DurationSeconds = claim.DurationSeconds ?? wavDuration,
                        SizeBytes = wavSize,
                        Format = "WAV",
                        Recovered = true,
                        Note = "The MP3 was created but the intermediate WAV could not be removed.",
                    });
                }

                report.Failed.Add(new RecoveryFailure
                {
                    Path = claim.IntermediatePath!,
                    Error = wavProven
                        ? "The verified MP3 was indexed, but the intermediate WAV could not be removed with handle-bound deletion; both files were kept."
                        : "The intermediate WAV could not be proven to belong to this transaction after the cleanup boundary; it was preserved.",
                });
                _log.Warn("The intermediate WAV was preserved after the MP3 was indexed: " + claim.IntermediatePath);
                return CleanupOutcome.Deferred;
            }
        }

        _log.Info("Removed the intermediate WAV after the verified MP3 was indexed: " + claim.IntermediatePath);

        Stage("cleanup-after-delete");
        if (!_history.TryRemove(claim.IntermediatePath!))
        {
            report.Failed.Add(new RecoveryFailure
            {
                Path = claim.IntermediatePath!,
                Error = "The intermediate WAV was removed, but its History entry could not be retired; the transaction receipt was kept for a retry.",
            });
            return CleanupOutcome.PersistenceFailure;
        }

        return CleanupOutcome.Completed;
    }

    private CleanupOutcome RetireIntermediateHistory(string intermediatePath, RecoveryReport report)
    {
        if (!_history.Snapshot().Any(e => string.Equals(e.Path, intermediatePath, StringComparison.OrdinalIgnoreCase)))
        {
            return CleanupOutcome.NotRequired;
        }

        if (_history.TryRemove(intermediatePath)) return CleanupOutcome.Completed;
        report.Failed.Add(new RecoveryFailure
        {
            Path = intermediatePath,
            Error = "The intermediate WAV is gone but its History entry could not be retired; the transaction receipt was kept for a retry.",
        });
        return CleanupOutcome.PersistenceFailure;
    }

    private static bool CanRetireReceipts(CleanupOutcome outcome) =>
        outcome is CleanupOutcome.NotRequired or CleanupOutcome.Completed;

    private static string DescribeCleanupFailure(CleanupOutcome outcome) => outcome switch
    {
        CleanupOutcome.Deferred =>
            "The intermediate WAV could not be removed; both audio files and the transaction receipt were kept for a retry.",
        CleanupOutcome.UnsafeIdentityMismatch =>
            "The intermediate WAV or the MP3 could not be proven to belong to this transaction; both audio files and the receipt were preserved.",
        CleanupOutcome.PersistenceFailure =>
            "The intermediate WAV was removed but its History entry could not be retired; the transaction receipt was kept for a retry.",
        _ => "Cleanup did not complete.",
    };

    /// <summary>
    /// Reconciles a beside-the-audio transaction receipt when the central journal or History index
    /// is unavailable. The receipt is only used when it is at least as new as the central journal;
    /// an older sidecar never overrides newer central state. Audio is verified by content identity
    /// before indexing, and receipts are retired only after indexing and a safe cleanup decision.
    /// </summary>
    private bool ReconcileSidecar(string sidecarPath, RecoveryReport report, IReadOnlyList<string> roots)
    {
        var metadata = RecoverySidecar.TryRead(sidecarPath, out var readError);
        if (metadata is null)
        {
            if (!string.IsNullOrWhiteSpace(readError))
            {
                // A malformed sidecar cannot become valid by retrying, but its bytes are user
                // evidence: keep it and move on instead of blocking the scan watermark forever.
                _log.Warn("A recording-folder receipt is malformed; it was kept: " + sidecarPath + " " + readError);
                return true;
            }

            return false;
        }

        if (!RecoverySidecar.IsCompletedClaim(metadata)) return true;
        if (!IsPartPath(metadata.PartPath)) return true;
        if (!IsSidecarOfTransaction(metadata.PartPath, sidecarPath))
        {
            _log.Warn("A recording-folder receipt is not named for its part transaction; it was kept: " + sidecarPath);
            return true;
        }

        if (_isActivePart?.Invoke(metadata.PartPath) == true) return false;

        string partPath;
        string finalPath;
        try
        {
            partPath = Path.GetFullPath(metadata.PartPath);
            finalPath = Path.GetFullPath(metadata.FinalPath!);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _log.Warn("A recording-folder receipt has an invalid path: " + sidecarPath);
            return true;
        }

        if (File.Exists(partPath))
        {
            // The part still exists: the rename never completed, and the ordinary part scan owns
            // finalizing or recovering it. Do not publish a second copy from the receipt. The
            // part itself decides scan conclusiveness, so this receipt does not freeze progress.
            return true;
        }

        var sidecarDirectory = TryGetDirectory(sidecarPath);
        var partDirectory = TryGetDirectory(partPath);
        if (sidecarDirectory is null || partDirectory is null ||
            !string.Equals(sidecarDirectory, partDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _log.Warn("A recording-folder receipt is not stored beside its part transaction: " + sidecarPath);
            return true;
        }

        if (HasRedirectedAncestor(roots, finalPath) || IsReparsePoint(finalPath))
        {
            _log.Warn("A recording-folder receipt names a redirected or linked output; it was kept: " + finalPath);
            return true;
        }

        if (!IsDerivedOutputOf(partPath, finalPath))
        {
            _log.Warn("A recording-folder receipt names an unrelated output; it was kept: " + finalPath);
            return true;
        }

        var journalEntry = FindJournalEntry(metadata.PartPath);
        if (journalEntry is not null)
        {
            var order = OrderOne(journalEntry, metadata);
            if (order.Conflict)
            {
                var reason = order.Reason ??
                             "Conflicting journal and recording-folder receipts; no authoritative transaction state could be established.";
                _log.Error("Conflicting transaction receipts for " + metadata.PartPath + ": " + reason);
                report.Failed.Add(new RecoveryFailure
                {
                    Path = metadata.PartPath,
                    Error = reason + " Both receipts were preserved and no audio was deleted.",
                });
                return true;
            }

            if (!order.SidecarAuthoritative)
            {
                // The journal receipt is newer or identical; the journal pass owns the outcome.
                return true;
            }
        }

        // A newer sibling receipt for the same transaction owns the outcome; never act on an
        // older generation merely because it was enumerated first.
        var siblings = ReadTransactionSidecars(metadata.PartPath, null);
        if (siblings.Any(s => s.Metadata.Revision > metadata.Revision)) return true;

        var claim = TransactionClaim.FromSidecar(sidecarPath, metadata);
        var peer = siblings.FirstOrDefault(s =>
            !string.Equals(s.Path, sidecarPath, StringComparison.OrdinalIgnoreCase) &&
            s.Metadata.Revision == metadata.Revision &&
            !ReceiptsAgree(claim, TransactionClaim.FromSidecar(s.Path, s.Metadata)));
        if (peer is not null)
        {
            var reason = "Two recording-folder receipts for the same transaction claim different states at the same revision.";
            _log.Error(reason + " " + sidecarPath + " / " + peer.Path);
            report.Failed.Add(new RecoveryFailure
            {
                Path = metadata.PartPath,
                Error = reason + " Both receipts were preserved and no audio was deleted.",
            });
            return true;
        }

        if (!TryResolvePublishedCandidate(claim, out var candidate, out var format, out var duration, out var size))
        {
            if (File.Exists(finalPath) ||
                (!string.IsNullOrWhiteSpace(metadata.IntermediatePath) && File.Exists(metadata.IntermediatePath)))
            {
                var error = "A recording-folder receipt names audio that could not be verified (wrong format, undecodable, unrelated or implausible duration); it was kept.";
                _log.Warn(error + " " + sidecarPath);
                report.Failed.Add(new RecoveryFailure { Path = metadata.PartPath, Error = error });
                return true;
            }

            // Nothing exists yet (or a disconnected volume): keep the receipt for a later run and
            // do not advance the watermark past it.
            return false;
        }

        var created = metadata.StartedAtUtc == default
            ? File.GetCreationTime(candidate)
            : metadata.StartedAtUtc.ToLocalTime();
        if (!EnsureIndexed(candidate, metadata.PartPath, created, duration, size, format,
                "Reconciled from the recording-folder transaction receipt.", report))
        {
            return false;
        }

        Stage("indexed");
        var cleanup = CleanupIntermediateAfterVerifiedMp3(claim, candidate, format, report);
        if (!CanRetireReceipts(cleanup))
        {
            report.Failed.Add(new RecoveryFailure { Path = metadata.PartPath, Error = DescribeCleanupFailure(cleanup) });
            return cleanup != CleanupOutcome.UnsafeIdentityMismatch;
        }

        if (journalEntry is not null && !_journal.Remove(metadata.PartPath))
        {
            _log.Warn("A reconciled recording-folder receipt could not retire its journal entry: " + _journal.LastError);
            report.Failed.Add(new RecoveryFailure
            {
                Path = metadata.PartPath,
                Error = "The audio was reconciled and cleaned, but the journal receipt could not be retired; it was kept for a retry. " + _journal.LastError,
            });
            return false;
        }

        if (!TryDeleteReceipt(sidecarPath, metadata))
        {
            _log.Warn("A reconciled recording-folder receipt could not be retired; it will be retried: " + sidecarPath);
            return false;
        }

        return true;
    }

    private static bool IsPartPath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.EndsWith(FileNamer.PartSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only for the app-owned sidecar names reserved for this exact transaction: the
    /// canonical `<base>.wav.recovery.json` or the unique fallback `<base>-<id>.recovery.json`.
    /// A damaged journal must not be able to retire an unrelated file.
    /// </summary>
    private static bool IsSidecarOfTransaction(string partPath, string? sidecarPath)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath)) return false;
        if (!sidecarPath.EndsWith(FileNamer.MetaSuffix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var partFull = Path.GetFullPath(partPath);
            var sidecarFull = Path.GetFullPath(sidecarPath);
            if (!string.Equals(Path.GetDirectoryName(partFull), Path.GetDirectoryName(sidecarFull), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var partName = Path.GetFileName(partFull);
            var baseStem = partName[..^FileNamer.PartSuffix.Length];
            if (baseStem.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                baseStem = baseStem[..^4];
            }

            var sidecarName = Path.GetFileName(sidecarFull);
            if (string.Equals(sidecarName, baseStem + ".wav" + FileNamer.MetaSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var fallbackPrefix = baseStem + "-";
            return sidecarName.StartsWith(fallbackPrefix, StringComparison.OrdinalIgnoreCase) &&
                   sidecarName.Length == fallbackPrefix.Length + 8 + FileNamer.MetaSuffix.Length;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="output"/> is in the same directory as the part transaction and
    /// its base name is derived from the reserved recording name (collision suffixes included).
    /// </summary>
    private static bool IsDerivedOutputOf(string partPath, string output)
    {
        try
        {
            if (!IsPartPath(partPath)) return false;
            var partFull = Path.GetFullPath(partPath);
            var outputFull = Path.GetFullPath(output);
            var extension = Path.GetExtension(outputFull);
            if (!extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(Path.GetDirectoryName(partFull), Path.GetDirectoryName(outputFull), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var partName = Path.GetFileName(partFull);
            var baseStem = partName[..^FileNamer.PartSuffix.Length];
            if (baseStem.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                baseStem = baseStem[..^4];
            }

            if (string.IsNullOrWhiteSpace(baseStem)) return false;
            var outputStem = Path.GetFileNameWithoutExtension(outputFull);
            // Collision resolution and validation share one exact grammar; successive WAV and MP3
            // collisions compose (`stem_001` -> `stem_001_001`) and are still this transaction's.
            return FileNamer.IsDerivedRecordingStem(baseStem, outputStem);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryVerifyCommittedWav(string path, out double duration, out long size, out long dataBytes)
    {
        duration = 0;
        size = 0;
        dataBytes = 0;
        try
        {
            if (!WavHeader.TryParse(path, out var info, out _) || info is null) return false;
            var format = info.ToTargetFormat();
            if (format is null) return false;
            var storedBytes = info.PhysicalDataBytes;
            if (storedBytes < format.BlockAlign) return false;
            if (!WavVerifier.Verify(path, format, storedBytes, out _)) return false;
            if (!CanReadAudio(path, out _)) return false;
            duration = (double)storedBytes / format.AverageBytesPerSecond;
            size = new FileInfo(path).Length;
            dataBytes = storedBytes;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? TryGetDirectory(string path)
    {
        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// An OS-enforced lease on the folder that will receive recovered output. A named mutex was
    /// not sufficient: creating a Global\ object can be denied by session privileges, and silently
    /// scanning without it is exactly the duplicate-publication race this must prevent.
    /// </summary>
    private static LockFileLease? TryAcquireFolderLease(string directory, out string error)
    {
        var path = Path.Combine(directory, ".fastvrecorder-recovery.lock");
        var lease = LockFileLease.TryAcquire(path, out var state, out var leaseError);
        error = leaseError ?? string.Empty;
        if (lease is null)
        {
            error = state == LockFileLeaseState.Held
                ? "Another recovery coordinator holds the folder lease. " + error
                : error.Length > 0 ? error : "The folder lease could not be acquired.";
        }

        return lease;
    }

    private enum PartOwnership
    {
        Free,
        Held,
        Unknown,
    }

    /// <summary>
    /// Tests for a live writer with Windows sharing rules instead of a length/time heuristic.
    /// The recorder keeps every part open with FileShare.Read while it writes, so a FileShare.None
    /// open fails for a live writer even when it is paused, buffered or stalled on slow storage.
    /// </summary>
    private static PartOwnership ProbePartOwnership(string partPath)
    {
        try
        {
            using var probe = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.None);
            return PartOwnership.Free;
        }
        catch (FileNotFoundException)
        {
            return PartOwnership.Free;
        }
        catch (DirectoryNotFoundException)
        {
            return PartOwnership.Free;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return PartOwnership.Held;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PartOwnership.Unknown;
        }
    }

    private IEnumerable<string> EnumerateFolders()
    {
        var folders = new List<string>();
        string configured;
        try
        {
            configured = _paths.ResolveRecordingFolder(_settings().Files.RecordingFolder);
        }
        catch
        {
            configured = _paths.DefaultRecordingsDir;
        }

        folders.Add(configured);
        if (!string.Equals(configured, _paths.DefaultRecordingsDir, StringComparison.OrdinalIgnoreCase))
        {
            folders.Add(_paths.DefaultRecordingsDir);
        }

        return folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private void ScanFolder(string root, HashSet<string> candidates, HashSet<string> sidecarCandidates)
    {
        // The configured root itself is a redirect boundary: a junction used as the recording
        // folder must be an explicit configuration choice, but recovery still must not write
        // through it based on a journal-derived path. It is scanned only when it is a real
        // directory.
        if (IsReparsePoint(root))
        {
            _log.Warn("Refusing to scan a recording root that is a reparse point: " + root);
            return;
        }

        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited < MaxScannedFolders &&
               candidates.Count + sidecarCandidates.Count < MaxCatalogEntries)
        {
            var (folder, depth) = queue.Dequeue();
            visited++;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.wav.part", SearchOption.TopDirectoryOnly))
                {
                    if (candidates.Count + sidecarCandidates.Count >= MaxCatalogEntries)
                    {
                        _log.Warn("Recovery catalog stopped after " + MaxCatalogEntries + " entries; the remainder is picked up on a later launch.");
                        break;
                    }

                    candidates.Add(file);
                }

                foreach (var sidecar in Directory.EnumerateFiles(folder, "*.recovery.json", SearchOption.TopDirectoryOnly))
                {
                    if (candidates.Count + sidecarCandidates.Count >= MaxCatalogEntries)
                    {
                        _log.Warn("Recovery catalog stopped after " + MaxCatalogEntries + " entries; the remainder is picked up on a later launch.");
                        break;
                    }

                    sidecarCandidates.Add(sidecar);
                }

                if (depth < 4)
                {
                    foreach (var sub in Directory.EnumerateDirectories(folder))
                    {
                        if (queue.Count + visited >= MaxScannedFolders) break;
                        // Skip the portable config/themes/media trees and hidden/system folders.
                        var name = Path.GetFileName(sub);
                        if (name is "config" or "themes" or "media" or "logs") continue;
                        // Never follow a junction/symlink out of the recording tree: a linked
                        // folder must not make recovery adopt or scan unrelated storage.
                        FileAttributes attributes;
                        try { attributes = File.GetAttributes(sub); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Cannot scan {folder} for partial recordings: {ex.Message}");
            }
        }
    }

    private static FileStream? TryOpenSourceGuard(string partPath, out string? error)
    {
        error = null;
        try
        {
            // Read access with FileShare.Read denies writers and deleters while the recovery
            // reads, hashes and copies the same bytes.
            return new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            error = "A writer still owns the partial file.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    private RecoveredItem? RecoverOne(string partPath, RecoveryReport report, bool retryUnrecoverable, FileStream? sourceGuard = null)
    {
        if (!File.Exists(partPath))
        {
            // The owner finalized and renamed it between the scan and this attempt.
            _log.Debug("Partial file disappeared before recovery: " + partPath);
            return null;
        }

        var basePath = partPath.EndsWith(FileNamer.PartSuffix, StringComparison.OrdinalIgnoreCase)
            ? partPath[..^FileNamer.PartSuffix.Length]
            : partPath;
        var metaPath = basePath + FileNamer.MetaSuffix;
        var markerPath = basePath + ".recovered";
        var unrecoverableMarker = basePath + ".unrecoverable.json";

        var metadata = TryReadMetadata(metaPath);
        var directory = Path.GetDirectoryName(partPath)!;
        var stem = Path.GetFileNameWithoutExtension(basePath);

        // Receipts are consulted before any parsing: a structurally damaged file must not be
        // re-read and re-classified on every launch, and an explicit Retry must bypass the receipt.
        // A verified recovery claim (canonical existing marker/metadata output) keeps the file in
        // the normal flow so a stale receipt can never hide the need to index a recovered output.
        if (!retryUnrecoverable && File.Exists(unrecoverableMarker) &&
            !HasVerifiedRecoveryClaim(markerPath, metadata, directory, stem) &&
            UnrecoverableMarkerStillApplies(unrecoverableMarker, partPath))
        {
            _journal.Remove(partPath);
            return null;
        }

        if (retryUnrecoverable && File.Exists(unrecoverableMarker))
        {
            _log.Info("Explicit retry re-evaluates the unrecoverable receipt: " + partPath);
        }

        WavInfo? info;
        try
        {
            if (!WavHeader.TryParse(partPath, out info, out var headerError) || info is null)
            {
                Fail(partPath, "Cannot read the stored WAV header: " + headerError, unrecoverableMarker, report, permanent: true);
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A partially readable volume is transient; never classify the source as corrupt.
            Fail(partPath, "The partial file is currently unreadable: " + ex.Message, unrecoverableMarker, report, permanent: false);
            return null;
        }

        var format = info.ToTargetFormat();
        if (format is null)
        {
            Fail(partPath, $"Unsupported stored format (tag {info.FormatTag}, {info.BitsPerSample}-bit).", unrecoverableMarker, report, permanent: true);
            return null;
        }

        var dataBytes = info.PhysicalDataBytes;
        if (dataBytes < format.BlockAlign)
        {
            Fail(partPath, "No complete audio frames are stored.", unrecoverableMarker, report, permanent: true);
            return null;
        }

        var outputPath = Path.Combine(directory, stem + "_RECOVERED.wav");
        var partLength = sourceGuard is not null ? sourceGuard.Length : TryGetFileLength(partPath);
        var sourceWriteUtc = TryGetLastWriteUtc(partPath);
        var created = metadata?.StartedAtUtc.ToLocalTime() ?? File.GetCreationTime(partPath);

        if (File.Exists(markerPath))
        {
            var marker = TryReadMarker(markerPath);
            if (marker is not null &&
                IsTrustedOutput(marker.RecoveredPath, partPath, directory, stem, format, dataBytes,
                    partLength, marker.SourcePart, marker.SourceLength, marker.DataSha256))
            {
                _log.Debug("Partial already recovered: " + partPath);
                if (EnsureIndexed(marker.RecoveredPath!, partPath, created, dataBytes, format, report))
                {
                    if (_journal.Remove(partPath)) TryRetireSidecar(metaPath, partPath);
                }

                // The source produced a verified recovered output; any earlier failure receipt
                // is stale even when indexing still has to be retried.
                TryDeleteAppMarker(unrecoverableMarker);
                return null;
            }

            _log.Warn("Recovery marker is missing, unrelated or unverified; rebuilding the recovered WAV: " + partPath);
        }

        if (metadata?.RecoveredAtUtc is not null && metadata.RecoveredPath is not null &&
            IsTrustedOutput(metadata.RecoveredPath, partPath, directory, stem, format, dataBytes,
                partLength, metadata.PartPath, metadata.SourceLength, metadata.SourceDataSha256))
        {
            if (EnsureIndexed(metadata.RecoveredPath, partPath, created, dataBytes, format, report))
            {
                if (_journal.Remove(partPath)) TryRetireSidecar(metaPath, partPath);
            }

            TryDeleteAppMarker(unrecoverableMarker);
            return null;
        }

        // The expected payload identity is read from the part once and then used to gate BOTH
        // adoption of a surviving output and the final publication of a rebuilt one.
        var expectedPcmSha256 = TryComputePcmSha256(partPath, info.DataOffset, dataBytes);
        if (expectedPcmSha256 is null)
        {
            Fail(partPath, "The partial file could not be read for identity verification.", unrecoverableMarker, report, permanent: false);
            return null;
        }

        // Adopt any canonical sibling left by an interrupted publication, including a
        // collision-numbered `_RECOVERED_001.wav`; comparing PCM identity, never the name alone.
        var adoptedPath = TryAdoptExistingOutput(directory, stem, format, dataBytes, expectedPcmSha256);
        string? outputPcmSha256 = null;
        long written;
        // The output this call created, held by object identity. Failure branches delete through
        // this handle, so a replacement at the published name keeps its own bytes.
        VerifiedAudioFile? publishedOutput = null;
        var movedOutput = false;
        if (adoptedPath is not null)
        {
            outputPath = adoptedPath;
            outputPcmSha256 = expectedPcmSha256;
            written = dataBytes;
            _log.Info("Adopting existing verified recovery output: " + outputPath);
        }
        else
        {
            if (File.Exists(outputPath) || IsReparsePoint(outputPath))
            {
                outputPath = FileNamer.NextFreePath(outputPath);
            }

            var temporary = outputPath + ".tmp-" + Guid.NewGuid().ToString("N");
            FileIdentity? scratchIdentity = null;
            try
            {
                // The scratch object is identified from the moment its name is created, so every
                // failure path can delete exactly these bytes and never whatever later carries the
                // temporary name.
                using (var scratchStream = new FileStream(
                           temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16))
                {
                    scratchIdentity = OwnedFile.TryGetIdentity(scratchStream.SafeFileHandle);
                    using var writer = WavStreamWriter.Adopt(scratchStream, temporary, format, dataBytes + format.BlockAlign);
                    using var source = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                    source.Position = info.DataOffset;
                    written = CopyWholeFrames(source, writer, dataBytes);
                    writer.Complete();
                }

                ScratchCreatedHook?.Invoke(temporary);

                if (written == 0)
                {
                    // The source header was readable but produced no frames; treat it as
                    // structural, because retrying the same bytes cannot succeed.
                    Fail(partPath, "Copying the stored audio produced no frames.", unrecoverableMarker, report, permanent: true);
                    return null;
                }

                if (!WavVerifier.Verify(temporary, format, written, out var verifyError))
                {
                    // The source parsed and hashed; a bad temporary is a destination-side problem.
                    Fail(partPath, "Recovered WAV failed verification: " + verifyError, unrecoverableMarker, report, permanent: false);
                    return null;
                }

                if (!CanReadAudio(temporary, out var playError))
                {
                    Fail(partPath, "Recovered WAV cannot be read back: " + playError, unrecoverableMarker, report, permanent: false);
                    return null;
                }

                var temporaryPcmSha256 = TryComputePcmSha256(temporary, WavHeader.DataOffsetOf(temporary), written);
                if (!string.Equals(temporaryPcmSha256, expectedPcmSha256, StringComparison.Ordinal))
                {
                    Fail(partPath, "Recovered WAV does not carry the original audio payload.", unrecoverableMarker, report, permanent: false);
                    return null;
                }

                // The verified bytes are published by an atomic rename in the same directory;
                // reuse the verified identity instead of reading the payload a third time.
                outputPcmSha256 = temporaryPcmSha256;

                // Bind the temporary's exact object before the rename. The same handle then covers
                // the published object: the identity check survives the move, and every later
                // delete or content check addresses these bytes, not the name they now carry.
                var temporaryFileSha256 = AudioIdentity.TryFileSha256(temporary);
                if (temporaryFileSha256 is null)
                {
                    Fail(partPath, "The recovered WAV could not be bound to a file identity.", unrecoverableMarker, report, permanent: false);
                    return null;
                }

                var verified = VerifiedAudioFile.TryOpen(temporary, temporaryFileSha256);
                if (verified is null)
                {
                    Fail(partPath, "The recovered WAV could not be held for publication: " +
                                   (VerifiedAudioFile.LastAttemptError ?? "unknown identity failure"),
                        unrecoverableMarker, report, permanent: false);
                    return null;
                }

                publishedOutput = verified;

                var finalPath = outputPath;
                if (File.Exists(finalPath))
                {
                    finalPath = FileNamer.NextFreePath(finalPath);
                }

                File.Move(temporary, finalPath, overwrite: false);
                outputPath = finalPath;
                movedOutput = true;
                OutputPublishedHook?.Invoke(finalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked/removed/malformed volume is transient: keep the journal and retry later.
                _log.Warn($"Recovery I/O failed for {partPath}; the partial file and journal were kept: {ex.Message}");
                report.Failed.Add(new RecoveryFailure { Path = partPath, Error = "Transient recovery failure: " + ex.Message });
                // The finally below disposes or deletes exactly the objects this call created.
                return null;
            }
            finally
            {
                if (!movedOutput)
                {
                    // Never leaves a half-published output behind; a replacement keeps its bytes.
                    if (publishedOutput is not null) TryDiscard(publishedOutput);
                    else DiscardScratch(temporary, scratchIdentity);
                }
            }
        }

        if (!VerifyPublished(publishedOutput, outputPath, format, written, out var resultVerifyError))
        {
            Fail(partPath, "Recovered WAV failed final verification: " + resultVerifyError, unrecoverableMarker, report, permanent: false);
            TryDiscard(publishedOutput);
            return null;
        }

        // Read-back through a codec needs its own share mode; the published object is already held
        // read+delete by this call, so that check was performed on the same bytes before the move.
        // An adopted output is not held and is still verified through the path here.
        if (publishedOutput is null && !CanReadAudio(outputPath, out var resultReadError))
        {
            Fail(partPath, "Recovered WAV cannot be read back: " + resultReadError, unrecoverableMarker, report, permanent: false);
            return null;
        }

        if (outputPcmSha256 is null ||
            !string.Equals(outputPcmSha256, expectedPcmSha256, StringComparison.Ordinal) ||
            (publishedOutput is not null &&
             !publishedOutput.MatchesPcm(WavHeader.HeaderLength(format), written, expectedPcmSha256)))
        {
            Fail(partPath, "Recovered WAV identity changed before publication.", unrecoverableMarker, report, permanent: false);
            TryDiscard(publishedOutput);
            return null;
        }

        if (sourceGuard is not null &&
            ((partLength is not null && sourceGuard.Length != partLength.Value) ||
             TryGetLastWriteUtc(partPath) != sourceWriteUtc))
        {
            // A writer that already held the part when the guard was acquired changed the source
            // while it was read. Never publish a mixed snapshot and never write a permanent
            // receipt that would hide the live bytes.
            Fail(partPath, "The partial file changed during recovery; the recovered output was discarded.", unrecoverableMarker, report, permanent: false);
            TryDiscard(publishedOutput);
            return null;
        }

        if (publishedOutput is not null)
        {
            var publishedState = publishedOutput.CheckAt(outputPath);
            if (publishedState == VerifiedAudioFile.PathState.Unavailable)
            {
                // A busy path proves nothing about the bytes. Keep the verified output and the
                // journal entry so the next pass adopts it instead of discarding real audio.
                publishedOutput.Dispose();
                report.Failed.Add(new RecoveryFailure
                {
                    Path = partPath,
                    Error = "The published output could not be rechecked right now; the audio and the receipt were kept for the next pass.",
                });
                return null;
            }

            if (publishedState == VerifiedAudioFile.PathState.Replaced)
            {
                // The name no longer resolves to the bytes this call published and verified:
                // indexing it would attribute a competing file to this recording. The competing
                // file keeps its bytes and the part stays recoverable.
                Fail(partPath, "The published output was replaced before it could be indexed; the part was kept.",
                    unrecoverableMarker, report, permanent: false);
                publishedOutput.Dispose();
                return null;
            }
        }

        var duration = TimeSpan.FromSeconds((double)written / format.AverageBytesPerSecond);
        var size = new FileInfo(outputPath).Length;

        // Audio publication is complete at this point. Indexing and receipts decide only whether
        // the transaction can be closed, never whether the recovered file is kept.
        var indexed = EnsureIndexed(outputPath, partPath, created, written, format, report);
        // Publication is verified; the failure receipt (if any) no longer describes this part.
        TryDeleteAppMarker(unrecoverableMarker);

        var metaWritten = false;
        if (metadata is not null)
        {
            metadata.RecoveredAtUtc = DateTime.UtcNow;
            metadata.RecoveredPath = outputPath;
            metadata.RecoveryError = null;
            metadata.SourceLength = partLength;
            metadata.SourceDataSha256 = outputPcmSha256;
            // Same ownership contract as the recorder: only this transaction's valid receipt may
            // be updated, and an unrelated document at the receipt name is preserved.
            metaWritten = RecoverySidecar.TryWrite(metaPath, metadata, out var metaError, out var metaBackupWarning);
            if (!metaWritten)
            {
                _log.Warn("The recovery receipt could not be updated; it was preserved: " + metaPath + " " + metaError);
            }
            else if (metaBackupWarning is not null)
            {
                _log.Warn("The recovery receipt was updated without keeping its previous generation: " + metaBackupWarning);
            }
        }

        var markerWritten = TryWriteJson(markerPath, new
        {
            recoveredPath = outputPath,
            recoveredAtUtc = DateTime.UtcNow,
            sourcePart = partPath,
            format = format.Describe(),
            dataBytes = written,
            sourceLength = partLength,
            dataSha256 = outputPcmSha256,
        }, out var markerError, overwrite: true);
        if (!markerWritten)
        {
            _log.Warn("The recovery marker could not be written: " + markerPath + " " + markerError);
        }

        if (indexed && (markerWritten || metaWritten))
        {
            if (_journal.Remove(partPath)) TryRetireSidecar(metaPath, partPath);
        }
        else
        {
            var reason = !indexed
                ? "the History index could not be saved"
                : "neither recovery receipt could be written";
            _log.Error($"Recovered audio is verified at {outputPath}, but {reason}; the journal was kept for retry.");
            report.Failed.Add(new RecoveryFailure
            {
                Path = partPath,
                Error = $"Recovered audio is saved, but {reason}. It will be retried on the next launch.",
            });
        }

        _log.Info($"Recovered partial recording {partPath} -> {outputPath} ({duration}).");

        // Never delete a file merely because recovery metadata references it. The part itself is
        // preserved for diagnosis; only the newly created/adopted recovered output is published.
        publishedOutput?.Dispose();

        return new RecoveredItem
        {
            Path = outputPath,
            OriginalPart = partPath,
            Duration = duration,
            SizeBytes = size,
            Format = "WAV",
        };
    }

    /// <summary>
    /// True when a part already has a verified recovered output that this process durably
    /// indexed. Used only for bounded-scan progress: a merely present marker is not enough, and
    /// a History store that could not save keeps the candidate retryable.
    /// </summary>
    private bool HasDurablyIndexedRecovery(string partPath, string basePath)
    {
        if (!_history.CanSave || _history.LastSaveError is not null) return false;
        var directory = Path.GetDirectoryName(partPath);
        if (directory is null) return false;
        var stem = Path.GetFileName(basePath);
        var claimed = TryReadMarker(basePath + ".recovered")?.RecoveredPath
                      ?? TryReadMetadata(basePath + FileNamer.MetaSuffix)?.RecoveredPath;
        if (!IsExistingCanonicalOutput(claimed, directory, stem)) return false;
        return _history.Snapshot().Any(e => string.Equals(e.Path, claimed, StringComparison.OrdinalIgnoreCase));
    }

    private bool EnsureIndexed(
        string outputPath,
        string partPath,
        DateTime created,
        long dataBytes,
        TargetFormat format,
        RecoveryReport report)
    {
        var duration = format.AverageBytesPerSecond > 0
            ? (double)dataBytes / format.AverageBytesPerSecond
            : 0;
        return EnsureIndexed(outputPath, partPath, created, duration, TryGetFileLength(outputPath) ?? 0, "WAV",
            "Recovered from " + Path.GetFileName(partPath) + ".", report);
    }

    /// <summary>
    /// Adds the verified recovered/published file to History when it is missing. Returns true when
    /// the index already contains it or the save succeeded; false means a durable retry is still
    /// required.
    /// </summary>
    private bool EnsureIndexed(
        string outputPath,
        string partPath,
        DateTime created,
        double durationSeconds,
        long sizeBytes,
        string format,
        string note,
        RecoveryReport report)
    {
        if (_history.Snapshot().Any(e => string.Equals(e.Path, outputPath, StringComparison.OrdinalIgnoreCase)))
        {
            // The entry may exist only in memory (a failed save, a read-only store, or a backup
            // load). Always force a durable write before the receipt is retired.
            return _history.TrySave();
        }

        var entry = new HistoryEntry
        {
            Path = outputPath,
            CreatedLocal = created,
            DurationSeconds = durationSeconds,
            SizeBytes = sizeBytes,
            Format = format,
            Recovered = true,
            Note = note,
        };

        if (_history.TryAdd(entry))
        {
            return true;
        }

        var error = _history.LastSaveError ?? "the index write failed";
        _log.Error("Recovered audio was published but History could not be saved: " + outputPath + " - " + error);
        report.Failed.Add(new RecoveryFailure
        {
            Path = partPath,
            Error = "Recovered audio is saved, but History could not be updated (" + error + "). Indexing will be retried on the next launch.",
        });
        return false;
    }

    /// <summary>
    /// Finds a canonical `_RECOVERED*.wav` sibling whose PCM payload is exactly this part's
    /// payload. This is what makes a crash between publishing and committing the marker harmless.
    /// </summary>
    private string? TryAdoptExistingOutput(
        string directory,
        string stem,
        TargetFormat format,
        long dataBytes,
        string expectedPcmSha256)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, stem + "_RECOVERED*.wav", SearchOption.TopDirectoryOnly).Take(100).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var candidate in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsCanonicalRecoveredOutput(candidate, directory, stem)) continue;
            if (IsReparsePoint(candidate)) continue;
            if (!WavVerifier.Verify(candidate, format, dataBytes, out _)) continue;
            if (!CanReadAudio(candidate, out _)) continue;

            var actual = TryComputePcmSha256(candidate, WavHeader.DataOffsetOf(candidate), dataBytes);
            if (string.Equals(actual, expectedPcmSha256, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// True when the part carries a verified claim of a recovered output: the marker parses and
    /// names a canonical existing sibling, or metadata names one. A merely present/stale marker or
    /// metadata field is not a claim and must not defeat a matching unrecoverable receipt.
    /// </summary>
    private static bool HasVerifiedRecoveryClaim(
        string markerPath,
        RecoveryMetadata? metadata,
        string directory,
        string stem)
    {
        if (File.Exists(markerPath))
        {
            var marker = TryReadMarker(markerPath);
            if (IsExistingCanonicalOutput(marker?.RecoveredPath, directory, stem)) return true;
        }

        return IsExistingCanonicalOutput(metadata?.RecoveredPath, directory, stem);
    }

    private static bool IsExistingCanonicalOutput(string? claimedPath, string directory, string stem)
    {
        if (string.IsNullOrWhiteSpace(claimedPath)) return false;
        if (!IsCanonicalRecoveredOutput(claimedPath, directory, stem)) return false;
        if (IsReparsePoint(claimedPath)) return false;
        return File.Exists(claimedPath);
    }

    /// <summary>
    /// True only when a surviving output is canonical for this part AND its PCM payload is the
    /// part's payload. A marker naming an arbitrary path, another recording, or a same-length
    /// WAV with different samples is never trusted.
    /// </summary>
    private bool IsTrustedOutput(
        string? claimedPath,
        string partPath,
        string directory,
        string stem,
        TargetFormat format,
        long dataBytes,
        long? partLength,
        string? claimedSourcePart,
        long? claimedSourceLength,
        string? claimedDataSha256)
    {
        if (string.IsNullOrWhiteSpace(claimedPath)) return false;
        if (!IsCanonicalRecoveredOutput(claimedPath, directory, stem)) return false;
        if (!File.Exists(claimedPath)) return false;
        if (IsReparsePoint(claimedPath)) return false;
        if (!string.IsNullOrWhiteSpace(claimedSourcePart))
        {
            try
            {
                if (!string.Equals(Path.GetFullPath(claimedSourcePart), Path.GetFullPath(partPath), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        if (claimedSourceLength is not null && partLength is not null && claimedSourceLength.Value != partLength.Value)
        {
            return false;
        }

        if (!WavVerifier.Verify(claimedPath, format, dataBytes, out _)) return false;
        if (!CanReadAudio(claimedPath, out _)) return false;

        var expected = TryComputePcmSha256(partPath, WavHeader.DataOffsetOf(partPath), dataBytes);
        var actual = TryComputePcmSha256(claimedPath, WavHeader.DataOffsetOf(claimedPath), dataBytes);
        if (expected is null || actual is null) return false;
        if (!string.Equals(expected, actual, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(claimedDataSha256))
        {
            return string.Equals(claimedDataSha256, actual, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static bool IsCanonicalRecoveredOutput(string claimedPath, string directory, string stem)
    {
        try
        {
            var full = Path.GetFullPath(claimedPath);
            var expectedDirectory = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(full), expectedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(Path.GetExtension(full), ".wav", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return Path.GetFileNameWithoutExtension(full)
                .StartsWith(stem + "_RECOVERED", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// The receipt suppresses repeated work only while it still describes the same bytes. A
    /// malformed or identity-less marker is re-evaluated once, then rewritten with identity.
    /// </summary>
    private bool UnrecoverableMarkerStillApplies(string markerPath, string partPath)
    {
        var prior = TryReadUnrecoverable(markerPath);
        if (prior is null)
        {
            _log.Warn("A malformed unrecoverable receipt is advisory; re-evaluating the partial file: " + markerPath);
            return false;
        }

        if (prior.SourceLength is null || string.IsNullOrWhiteSpace(prior.SourceSampleSha256))
        {
            _log.Warn("An unrecoverable receipt without source identity is stale; re-evaluating: " + markerPath);
            return false;
        }

        var current = TryComputeSourceFingerprint(partPath);
        if (current is null)
        {
            // The source is momentarily unreadable (disconnected/busy storage); let the normal
            // recovery path report a transient failure instead of hiding it behind the receipt.
            return false;
        }

        if (prior.SourceLength.Value != current.Length ||
            !string.Equals(prior.SourceSampleSha256, current.SampleSha256, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(prior.SourceHeaderSha256) &&
             !string.Equals(prior.SourceHeaderSha256, current.HeaderSha256, StringComparison.OrdinalIgnoreCase)) ||
            (prior.SourceLastWriteUtcTicks is not null && prior.SourceLastWriteUtcTicks.Value != current.LastWriteUtcTicks))
        {
            _log.Warn("The unrecoverable receipt no longer matches the partial file; retrying recovery: " + markerPath);
            return false;
        }

        return true;
    }

    private static long? TryGetFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static DateTime? TryGetLastWriteUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record SourceFingerprint(long Length, long LastWriteUtcTicks, string SampleSha256, string HeaderSha256);

    /// <summary>
    /// A bounded identity for a partial file: length, a hash of the first and last 1 MiB, and a
    /// hash of the header bytes. Enough to notice a repaired header or rewritten audio without
    /// hashing multi-gigabyte files on every launch.
    /// </summary>
    private static SourceFingerprint? TryComputeSourceFingerprint(string path)
    {
        const int chunk = 1 << 20;
        const int headerBytes = 64;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var length = stream.Length;
            if (length <= 0) return null;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var lengthBytes = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, length);
            hash.AppendData(lengthBytes);

            var firstCount = (int)Math.Min(chunk, length);
            var buffer = new byte[Math.Max(chunk, firstCount)];
            stream.Position = 0;
            ReadExactly(stream, buffer, firstCount);
            hash.AppendData(buffer, 0, firstCount);

            var headerCount = (int)Math.Min(headerBytes, length);
            using var headerHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            headerHash.AppendData(buffer, 0, headerCount);

            var lastStart = Math.Max(firstCount, length - chunk);
            var lastCount = (int)(length - lastStart);
            if (lastCount > 0)
            {
                stream.Position = lastStart;
                ReadExactly(stream, buffer, lastCount);
                hash.AppendData(buffer, 0, lastCount);
            }

            return new SourceFingerprint(
                length,
                File.GetLastWriteTimeUtc(path).Ticks,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
                Convert.ToHexString(headerHash.GetHashAndReset()).ToLowerInvariant());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        var done = 0;
        while (done < count)
        {
            var read = stream.Read(buffer, done, count - done);
            if (read <= 0) throw new EndOfStreamException();
            done += read;
        }
    }

    private static string? TryComputePcmSha256(string path, long dataOffset, long dataBytes)
    {
        if (dataOffset < 0 || dataBytes <= 0) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (stream.Length - dataOffset < dataBytes) return null;
            stream.Position = dataOffset;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            var remaining = dataBytes;
            while (remaining > 0)
            {
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0) return null;
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Copies whole frames while tolerating short, non-frame-aligned stream reads.</summary>
    internal static long CopyWholeFrames(Stream source, WavStreamWriter writer, long dataBytes)
    {
        var block = writer.Format.BlockAlign;
        var buffer = new byte[block * 65536];
        var carry = 0;
        var remaining = dataBytes;
        long written = 0;
        while (remaining > 0)
        {
            var want = (int)Math.Min(buffer.Length - carry, remaining);
            if (want <= 0) break;
            var read = source.Read(buffer, carry, want);
            if (read <= 0) break;
            var total = carry + read;
            var whole = total - total % block;
            if (whole > 0)
            {
                writer.Write(buffer.AsSpan(0, whole));
                written += whole;
            }

            carry = total - whole;
            if (carry > 0 && whole > 0)
            {
                Buffer.BlockCopy(buffer, whole, buffer, 0, carry);
            }

            remaining -= read;
        }

        return written;
    }

    private void Fail(string partPath, string error, string markerPath, RecoveryReport report, bool permanent)
    {
        _log.Warn($"Cannot recover {partPath}: {error}");
        report.Failed.Add(new RecoveryFailure { Path = partPath, Error = error });
        if (!permanent)
        {
            return;
        }

        var fingerprint = TryComputeSourceFingerprint(partPath);
        if (fingerprint is null)
        {
            // Without a bounded identity the receipt would hide audio forever; keep the part
            // retryable instead of writing an unidentified permanent marker.
            _log.Warn("The partial file's identity could not be read; no permanent receipt was written for " + partPath);
            return;
        }

        TryWriteJson(markerPath, new
        {
            error,
            failedAtUtc = DateTime.UtcNow,
            note = "The damaged .wav.part was kept for diagnosis.",
            sourceLength = fingerprint.Length,
            sourceLastWriteUtcTicks = fingerprint.LastWriteUtcTicks,
            sourceSampleSha256 = fingerprint.SampleSha256,
            sourceHeaderSha256 = fingerprint.HeaderSha256,
            fingerprintVersion = 1,
        }, overwrite: true, appReserved: true);
    }

    /// <summary>
    /// Structural verification of the object that will be indexed. When the caller holds the
    /// published object, the bytes are checked through that handle, so a replacement at the
    /// pathname cannot make an unrelated file look like the published recording.
    /// </summary>
    private static bool VerifyPublished(
        VerifiedAudioFile? published,
        string outputPath,
        TargetFormat format,
        long written,
        out string? error)
    {
        error = null;
        if (published is null) return WavVerifier.Verify(outputPath, format, written, out error);
        try
        {
            var stream = published.Stream;
            stream.Position = 0;
            return WavVerifier.Verify(stream, format, written, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Removes a recovered output this call created, by object identity, and always closes the
    /// handle. A replacement at the published name keeps its own bytes.
    /// </summary>
    private static void TryDiscard(VerifiedAudioFile? published)
    {
        if (published is null) return;
        try { published.TryDelete(); } catch { /* best effort */ }
        published.Dispose();
    }

    private static bool CanReadAudio(string path, out string? error)
    {
        try
        {
            using var reader = new WaveFileReader(path);
            var buffer = new byte[Math.Min(16384, Math.Max(4, reader.WaveFormat.AverageBytesPerSecond / 4))];
            var read = reader.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                error = "The WAV contains no readable frames.";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException)
        {
            error = ex.Message;
            return false;
        }
    }

    private sealed record RecoveredMarker(
        string? RecoveredPath,
        string? SourcePart,
        long? SourceLength,
        long? DataBytes,
        string? DataSha256);

    private static RecoveredMarker? TryReadMarker(string path)
    {
        var text = AtomicFile.TryReadAllText(path);
        if (text is null) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            string? ReadString(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            long? ReadLong(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var number)
                    ? number
                    : null;
            return new RecoveredMarker(
                ReadString("recoveredPath"),
                ReadString("sourcePart"),
                ReadLong("sourceLength"),
                ReadLong("dataBytes"),
                ReadString("dataSha256"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record LegacyUnrecoverable(
        long? SourceLength,
        string? SourceSampleSha256,
        string? SourceHeaderSha256,
        long? SourceLastWriteUtcTicks);

    private static LegacyUnrecoverable? TryReadUnrecoverable(string path)
    {
        var text = AtomicFile.TryReadAllText(path);
        if (text is null) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            string? ReadString(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            long? ReadLong(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var number)
                    ? number
                    : null;
            return new LegacyUnrecoverable(
                ReadLong("sourceLength"),
                ReadString("sourceSampleSha256"),
                ReadString("sourceHeaderSha256"),
                ReadLong("sourceLastWriteUtcTicks"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RecoveryMetadata? TryReadMetadata(string path)
    {
        var metadata = RecoverySidecar.TryReadLatest(path, out var error, out var fromBackup);
        if (fromBackup && metadata is not null)
        {
            // A damaged primary never hides the previous generation; callers only need the claims.
            metadata.Revision = Math.Max(metadata.Revision, 0);
        }

        _ = error;
        return metadata;
    }

    /// <param name="appReserved">
    /// True for a marker name this application alone owns beside its own partial file
    /// (<c>.unrecoverable.json</c>). Those markers are advisory state, not documents, and the
    /// established contract reuses them; any other marker name is only rewritten when it already
    /// holds a marker this application wrote.
    /// </param>
    private static bool TryWriteJson(string path, object value, bool overwrite = false, bool appReserved = false) =>
        TryWriteJson(path, value, out _, overwrite, appReserved);

    private static bool TryWriteJson(string path, object value, out string? error, bool overwrite = false, bool appReserved = false)
    {
        error = null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json));

        using var created = GuardedFile.TryCreateNew(path, out var createError);
        if (created is not null)
        {
            if (WriteMarker(created, bytes)) return true;
            error = "the marker could not be written through the created handle";
            return false;
        }

        if (!overwrite)
        {
            if (File.Exists(path)) return true;
            error = createError;
            return false;
        }

        using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.ReadWrite, out var openError);
        if (file is null)
        {
            error = "the marker path could not be opened: " + openError;
            return false;
        }

        if (!appReserved && !IsAppMarker(file.Stream))
        {
            error = "the marker name holds an unrelated document; it was preserved";
            return false;
        }

        if (WriteMarker(file, bytes)) return true;
        error = "the marker could not be written through its handle";
        return false;
    }

    private static bool WriteMarker(GuardedFile file, byte[] bytes)
    {
        try
        {
            var stream = file.Stream;
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Markers are advisory, but recovery still needs to know whether the receipt landed.
            return false;
        }
    }

    /// <summary>
    /// True only for the JSON object shape this application writes to a recovery marker. Used as
    /// the ownership test before a marker may be rewritten or removed.
    /// </summary>
    private static bool IsAppMarker(Stream stream)
    {
        try
        {
            stream.Position = 0;
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 4096, leaveOpen: true);
            var text = reader.ReadToEnd();
            stream.Position = 0;
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name is "recoveredPath" or "sourcePart" or "fingerprintVersion"
                    or "sourceSampleSha256" or "failedAtUtc")
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            stream.Position = 0;
            return false;
        }
    }

    /// <summary>
    /// Removes a failure marker beside this application's own partial file. The name is reserved
    /// for that advisory state, so a damaged or legacy marker is replaced/removed as before.
    /// </summary>
    private void TryDeleteAppMarker(string path)
    {
        try
        {
            using var file = GuardedFile.TryOpenExisting(path, GuardedAccess.ReadDelete, out _);
            if (file is null) return;
            if (!file.TryDelete())
            {
                _log.Warn("A recovery marker could not be removed; it was kept: " + path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Best effort: a surviving marker is advisory.
        }
    }

    /// <summary>
    /// Removes a private recovery scratch file only while it is the exact object this call
    /// created. A replacement keeps its bytes; scratch whose identity was never captured is left
    /// in place, because an unproven delete is worse than an identifiable residue.
    /// </summary>
    private void DiscardScratch(string path, FileIdentity? identity)
    {
        if (identity is null)
        {
            if (File.Exists(path))
            {
                _log.Warn("A recovery scratch file has no recorded identity; it was preserved: " + path);
            }

            return;
        }

        using var owned = OwnedFile.TryOpen(path, identity);
        if (owned is null)
        {
            if (File.Exists(path))
            {
                _log.Warn("A recovery scratch file was replaced; it was preserved: " + path);
            }

            return;
        }

        if (!owned.TryDelete())
        {
            _log.Warn("A recovery scratch file could not be removed; it was preserved: " + path);
        }
    }

    /// <summary>
    /// Retires an app-owned receipt (and the previous-generation backup the sidecar contract keeps)
    /// and reports whether both are really gone. Only a receipt that proves the named transaction
    /// is deleted; a replacement, a foreign document, damaged bytes or a link is preserved.
    /// </summary>
    private static bool TryDeleteReceipt(string path, RecoveryMetadata expected)
    {
        return RecoverySidecar.TryDelete(path, expected, out _);
    }

    /// <summary>
    /// Retires a recording-folder transaction receipt only after the transaction is durably
    /// reconciled. Headerless/stray files and receipts for another transaction are never touched.
    /// </summary>
    private void TryRetireSidecar(string? sidecarPath, string partPath)
    {
        if (string.IsNullOrWhiteSpace(sidecarPath)) return;
        if (!sidecarPath.EndsWith(FileNamer.MetaSuffix, StringComparison.OrdinalIgnoreCase)) return;

        var probe = RecoverySidecar.Probe(sidecarPath, expected: null);
        if (probe.Ownership == ReceiptOwnership.Missing) return;
        if (probe.Ownership != ReceiptOwnership.Owned || probe.Metadata is null ||
            !SameFullPath(probe.Metadata.PartPath, partPath))
        {
            _log.Warn("A recording-folder receipt is not owned by the reconciled transaction; it was preserved: " +
                      sidecarPath + " " + (probe.Error ?? string.Empty));
            return;
        }

        if (!RecoverySidecar.TryDelete(sidecarPath, probe.Metadata, out var error))
        {
            _log.Warn("A reconciled recording-folder receipt could not be retired; it will be retried: " + sidecarPath + " " + error);
        }
    }

    private static bool SameFullPath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
