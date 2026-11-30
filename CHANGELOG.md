# Changelog

All notable changes to FastVRecorder are recorded here.

## 0.0.7 — single-file portable executable

- The Windows portable build is now one self-contained `FastVRecorder.exe` that bundles the .NET
  runtime, native libraries, cue sounds, tray/window icons, themes and language packs. Only the
  documentation and screenshots remain as loose files; settings, History and recordings stay next
  to the executable and remain user-editable.
- A missing loose `media/`, `themes/` or `languages/` folder no longer disables cues, themes or
  language overrides: the application falls back to the defaults embedded in the executable.
  Existing user overrides still take priority.

## 0.0.6 — transaction identity and receipt convergence (T-21)

### Final bounded correctness closure (SAIHANDOFF-10)
- **Legacy rename intents are no longer judged by timestamps.** A legacy intent without content
  identity is kept with a diagnostic, and automatic recovery never attaches History metadata to a
  destination that merely predates the request. The operator can explicitly accept the legacy
  destination or abandon the record (`--resolve-rename=accept|abandon`); neither route moves or
  deletes audio, and a failed record retirement is reported instead of claiming success.
- **A rename moves the captured object only.** The move is issued through a handle whose
  file-object identity matches the identity captured before the intent; a replacement that takes
  the source name in between is refused, and reparse points and multiply-linked sources are refused
  as ambiguous. The destination must still hold the recorded bytes and resolve to that same object
  before the index is rewritten; a destination that cannot be reopened is an unproven outcome, so
  the intent is kept for the next start.
- **Receipt backups cannot be downgraded in the mutation window.** The backup revision is
  revalidated on the bytes behind the acquired handle: a newer generation, or same-revision
  divergent bytes, is preserved and reported. A stale primary submission is refused instead of
  rolling back a newer durable generation.
- **Counter persistence requires the lease.** Without the lease a value is allocated in memory
  only, the lease diagnostic is retained, and the pending increment is merged by the next leased
  operation. Loading and peeking never create corruption witnesses; the damaged generation is
  copied aside by the first leased persist.
- Verification: 382 xUnit tests (208 Core + 174 Integration), 0 failed, 0 skipped with
  `FVR_REQUIRE_MP3=1`; publish safety 161 passed / 0 failed / 0 skipped on Windows PowerShell 5.1
  and PowerShell 7.

### Final correctness closure (SAIHANDOFF-9)
- **A backup receipt is another transaction's evidence.** The previous receipt generation is now
  written only into a `.bak` that is classified with the same `RecordingId` + `PartPath`, re-read
  through the acquired write handle, and never replaced when it holds a newer revision. Foreign,
  malformed, unreadable, linked and reparse-point backups keep every byte; a backup that cannot
  be written is reported as a durability warning instead of silently costing the last generation.
- **History rename is fail-closed.** `HistoryRenameCoordinator` creates the intent exclusively and
  flushes it to disk before `File.Move`; when the intent cannot be created (locked, denied,
  unwritable folder, read-only portable mode) the recording is not moved and the user sees the
  refusal. A failed move retires only this transaction's intent, and the History entry keeps all
  of its fields.
- **One rename transaction slot.** A pending intent is reconciled before a new rename; an
  unresolved, malformed or foreign intent is never overwritten. Completion re-reads the record
  through the same handle used for deletion and refuses a replacement.
- **Recovery proves object identity.** The intent records the recording's size and SHA-256 before
  the move; recovery updates the index only when the destination still carries those bytes.
  Legacy intents without identity evidence were accepted only when the destination predated the
  request; SAIHANDOFF-10 replaced that inference with a kept record and explicit operator routes.
  Ambiguous or inaccessible states keep the intent and never rename, delete or index unrelated
  audio.
- **Scratch files are deleted by identity only.** The recovery temporary WAV, encoder temporaries
  and the writability probe capture their file-object identity when created; a replacement at the
  old name survives, and cleanup with no captured identity leaves an identifiable residue instead
  of guessing. `AtomicFile` follows the same rule.
- **Counter allocation is serialized across instances.** `JsonCounterStore.Next` holds a bounded
  OS lock-file lease across the load-refresh-allocate-persist section; a deterministic overlap
  test and a 40-way concurrent test prove no value is handed out twice. A damaged document is
  copied to the first free `.corrupt` witness name and is never overwritten, for both counters
  and History; when the bytes cannot be copied aside, writes are refused.
- Verification: 354 xUnit tests (184 Core + 170 Integration), 0 failed, 0 skipped with
  `FVR_REQUIRE_MP3=1`; publish safety 161 passed / 0 failed / 0 skipped on Windows PowerShell 5.1
  and PowerShell 7.

### Ownership, counters and rename safety (SAIHANDOFF-8)
- **A recording name now reserves its receipt too.** `FileNamer.Reserve` creates the `.wav.part`
  and the canonical `<name>.wav.recovery.json` with `CreateNew` in the same attempt, and never
  picks a name whose receipt or receipt backup already exists. An unrelated document at either
  name keeps its bytes; the recorder takes the next free name instead.
- **Receipts are classified, never assumed.** A receipt is only created when the name is free and
  only updated when the bytes behind the handle prove the same transaction (`RecordingId` and
  `PartPath`). Foreign documents, other transactions' receipts, damaged bytes, reparse points and
  multi-linked files are reported and preserved. Updates are written through the handle that was
  classified, so a replacement in that window is neither truncated nor replaced, and the previous
  generation is kept in `.bak` for recovery.
- **Destructive boundaries bind to objects.** Sidecar retirement, empty-reservation cleanup,
  encoder temporaries and recovered outputs are deleted through the identity of the object that
  was created and verified. A recovered output is verified through the handle that survived its
  publication, rechecked at the published name before indexing, and a replacement is never indexed
  or deleted. Failure markers are only rewritten when they already hold a marker this application
  wrote.
- **The writability probe cannot overwrite anything.** The startup probe is created exclusively
  under a unique name and cleaned up by identity; the predictable PID-only name is gone.
- **Counter persistence follows the History/journal contract.** A damaged `counters.json` is kept
  as `counters.json.corrupt` and never rotated over a good backup; an unreadable primary refuses
  writes until access returns; a newer valid document is merged with `max` per key before the next
  value is allocated; increments survive a failed write in memory; exhaustion throws instead of
  restarting the sequence.
- **History rename is one transaction.** `HistoryStore.TryRename` rewrites the entry in a single
  document write, preserving notes, pin state, dates, duration, format and recovered state. A
  `history.json.rename.json` intent written before the file move is rolled forward on the next
  start, so a crash between the rename and the index write cannot lose the entry. A failed index
  write after a successful file rename is reported as partial, not as success.
- **Recycle-bin deletion reports index trouble.** A delete whose index write fails now says so
  instead of leaving a stale entry silently behind.
- **The regression witnesses are reproducible.** Four witnesses use only APIs that already existed
  before this pass; they fail on the previous tree and pass now, so the RED/GREEN pair is part of
  the repository instead of a claim in a report.

### Audio identity
- A completed segment's PCM payload is hashed before publication. The receipt carries the exact
  `SourceWavSha256`, and a WAV candidate must still match it before it can be indexed as this
  transaction.
- MP3 output is hashed while it is still encoder-owned. The exact `EncodedSha256` is written to the
  central journal and the beside-the-audio sidecar **before** the temporary file is renamed into
  its final destination; a crash after the rename therefore still leaves a durable expected
  identity.
- The intermediate WAV is deleted only after the final MP3 is decoded, the encoded hash matches,
  the intermediate's PCM payload matches `SourceWavSha256`, and the final file is re-hashed under a
  shared-read guard immediately before deletion. A mismatch keeps both files and reports why.
- Legacy receipts without an encoded identity never authorize deletion: the verified WAV is the
  authoritative recording and both files stay.

### Receipt generations and reconciliation
- Journal entries and sidecar receipts carry a stable transaction id and a monotonic revision.
  Reconciliation compares revisions (never wall-clock timestamps) and treats equal-revision
  disagreement, or different transaction identities, as a conflict: both receipts are preserved
  and no audio is deleted.
- Published-receipt reconciliation now runs under the same exclusive folder lease as ordinary part
  recovery; a held lease reports the skip and leaves every receipt untouched.
- A committing receipt whose genuine `.wav.part` still exists never adopts a competing file at the
  reserved final path.
- Canonical and fallback sidecars for the same transaction are ordered together; a newer sibling
  owns the outcome and a stale one is not acted on merely because it was enumerated first.

### Durable cleanup
- Cleanup returns an explicit outcome (`NotRequired`, `Completed`, `Deferred`,
  `UnsafeIdentityMismatch`, `PersistenceFailure`). Transaction receipts are retired only after
  indexing and a completed/not-required cleanup. A failed WAV deletion, a failed History removal,
  a failed journal retirement or a failed sidecar retirement keeps an actionable receipt and is
  retried idempotently.
- `HistoryStore.TryRemove` reports whether the index change reached the disk, so audio is never
  deleted while its intermediate History entry silently survives.

### Naming
- Collision resolution and recovery validation share one exact grammar: the reserved stem plus any
  number of `_NNN` groups. Successive WAV (`stem_001.wav`) and MP3 (`stem_001_001.mp3`) collisions
  are recovered without guessing or overwriting user files.

### Journal residual safety
- A cross-process OS lease serializes the generation re-read and replacement of
  `active-recordings.json`.
- A mostly parseable document keeps its exact bytes as `active-recordings.json.partial-corrupt`;
  duplicate transactions resolve by revision; an explicit reload re-applies pending mutations; a
  tombstone retires only the transaction instance it was created for; and a missing primary with an
  unreadable backup refuses writes instead of rotating that generation away.

### Final destructive boundaries (T-22)
- Deletion is now bound to the verified file object, never to a pathname that was checked earlier.
  `OwnedFile` opens the candidate with DELETE access, refuses directories, reparse points and
  multiply-linked files, and arms delete-on-close only when `TryDelete` is called; abandoning the
  instance closes it without deleting anything.
- `VerifiedAudioFile` hashes the bytes through one read guard, reads that handle's volume/file
  identity, then reopens the pathname and refuses unless both handles refer to the same object. A
  replacement that appears between verification and deletion keeps its bytes and is reported.
- Finalization and recovery cleanup now reopen the intermediate WAV by identity, re-check its PCM
  payload and delete it by handle. An unrelated or modified WAV at the intermediate name survives
  both the normal finalization path and the recovery retry.
- Encoder failures are contained: an encoder hook that throws counts as an encoder failure, its
  private output is removed only when its bytes still match the recorded identity, and publication
  is refused when neither receipt can persist the encoded identity and destination.

### Release surface (T-14)
- The repository now carries the release metadata the SAIPEN ship gate requires: a single
  `**v0.0.6**` marker and a language switcher in `README.md`, plus genuine localized mirrors
  (`README.ee.md` Estonian, `README.ded.md` Russian ded-style, `README.ja.md` Japanese). The T-14
  mechanism blocker is closed without an engine change and without empty placeholder files.

### Verification
- 272 xUnit tests (143 Core + 129 Integration), 0 failed, 0 skipped. The suite records
  `Mp3Encoder.IsAvailable=True` and reports zero conditional early-return notes when run with
  `FVR_REQUIRE_MP3=1`, so codec-dependent assertions actually executed.
- Publish safety: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1.

## 0.0.6 — 2026-11-27

Transactional-integrity pass (SAIHANDOFF-5). 0.0.5's tag and archive predate the T-15..T-18
reliability commits; 0.0.6 is rebuilt from the current source tree and is the first candidate that
contains all of them.

### History index
- Load now reports an explicit mechanical state (missing, readable, backup recovery, unreadable
  primary, damaged primary/backup) and never collapses a locked or damaged primary into "no
  entries". A damaged primary is kept as `history.json.corrupt` and is never rotated into a valid
  `.bak`; an unreadable primary or backup keeps both files untouched.
- The store remembers the primary's SHA-256 and re-reads it before every write. A newer valid
  document written by another process is merged path-by-path: untouched entries keep the newer
  notes/pins while local adds, updates and removals are reapplied. A newer unreadable or malformed
  document refuses the stale write with an actionable status.
- Access restored during the same process lifetime re-reads and merges the primary instead of
  remaining read-only until restart. A no-change save never creates or rewrites an empty index.
- `Snapshot`/`Latest` return detached copies; the live entry objects stay under the store lock.

### Startup and cross-session exclusion
- A writable portable root whose instance lease cannot be acquired for reasons other than a live
  owner now refuses startup with a clear message. Previously the app composed anyway, which could
  let two Windows sessions write the same History, settings, counters and journal.
- Both leases (instance and recovery) use a stable lock file that is never deleted during ordinary
  release. Ownership is proven atomically with `FileMode.CreateNew`; an existing file is opened
  exclusively and is never truncated or re-attributed. Concurrent acquisition, repeated dispose,
  a directory at the lock path and read-only user lock files are covered by tests. A stale lock
  from a crash is reusable.
- A read-only portable folder remains supported as a genuinely non-mutating mode: settings,
  History, counters and the recovery journal are loaded but never written.

### Durable finalization
- Segment finalization is now a small state machine: the journal records the exact reserved final
  path before the rename (`committing`) and the published path, duration and size after it. A WAV
  segment retires its receipt only after the History write succeeded; an MP3 segment keeps the
  receipt until the MP3 is published and indexed. Journal write failures are observable.
- On the next launch, `committing`/`published` receipts are reconciled first: a verified committed
  WAV (or verified MP3 sibling) is indexed exactly once and only then retired. The crash matrix
  before rename, after rename, during History persistence and during MP3 transition is covered by
  injected-failure tests: no lost audio, no duplicate index entry, existing notes/pins preserved.

### Recovery source identity and path safety
- A read guard handle (`FileShare.Read`) is held for the whole recovery, denying writers and
  deleters after the ownership probe. Source length/last-write identity is re-checked before
  publication; a changed source discards the output and writes no permanent receipt.
- The configured root and journal-derived directory chains are checked for reparse points; a
  journal path outside the configured roots is accepted only through a real directory chain.
  Recovery work is bounded (2000 folders / 10000 candidates) with the remainder retried later.

### Packaging
- One immutable manifest generation governs the whole package: the bytes are read and parsed once,
  that exact snapshot is staged and hashed, and a live manifest/source change during staging aborts
  the package. Checksums in `SHA256SUMS.txt` are now derived from the verified archive member, not
  from the source folder.
- The checksum ledger is replaced atomically. A same-version archive with different bytes is never
  replaced; a byte-identical rebuild keeps the existing artifact. Release and source publication
  locks serialize concurrent packaging/publishing, staging is copied inside the release volume, and
  a failed ledger write removes an archive that this run was first to publish.
- Non-ASCII entry names are staged through deterministic ASCII aliases of identical UTF-8 length
  and restored in the archive (ZIP UTF-8 flag), so the Windows bsdtar limitation no longer forces
  ASCII-only payloads. Reproducibility across PowerShell 5.1 and 7 is preserved.
- `Package.ps1` rejects manifest entries that name runtime data, journals, partial/recovered files
  or lock files even when a damaged/external manifest lists them.

### Journal persistence safety (second 0.0.6 candidate)
- `RecordingJournal` now has the same explicit read-state model as History: missing, readable,
  backup-recovered, unreadable primary, malformed primary and malformed backup are distinct and
  reported (`LoadState`, `LoadDetail`, `CanSave`, `LastSaveState`). An unreadable primary is never
  collapsed into an empty journal and is never overwritten while it cannot be read.
- The loaded document generation is tracked by SHA-256. Every save re-reads the primary; a newer
  valid document is merged transaction-by-transaction, untouched receipts keep the newer on-disk
  state, and a stale mutation whose target was changed or retired by another process is refused
  with `RefusedConflict` instead of silently resolving it.
- Malformed primaries are preserved as `active-recordings.json.corrupt`, a valid backup is never
  rotated behind a malformed primary, and failed `Add`/`Update`/`Remove` calls keep their pending
  mutation (including remove tombstones) so a retry after access returns still commits.

### Durable beside-the-audio transaction
- The existing `.recovery.json` sidecar is now a real transaction receipt with recording identity,
  exact intended/final/intermediate paths, format, duration, size and explicit
  `recording`/`committing`/`encoding`/`published` states. It is written before the rename and is no
  longer deleted merely because the rename succeeded.
- A WAV/MP3 segment retires its journal entry and sidecar only after the History write succeeded.
  If both central documents are unavailable, the sidecar alone makes the completed recording
  discoverable on the next launch. A verified collision-resolved name is recorded before the
  rename, never guessed from a sibling filename.
- If no durable receipt can name the reserved final path, the verified audio is left as the
  discoverable `.wav.part` instead of being renamed into an unreceipted name.
- Receipt degradation is surfaced in `RecordingCompletedEventArgs.DurabilityNotice` and as a UI
  banner, not only in the log. A History write failure marks the save `PartialSaved` instead of
  claiming full success.
- Recovery scans beside-the-audio receipts as an independent source, prioritizes the exact
  recorded path, verifies the audio, and is idempotent across repeated runs. A bounded scan keeps
  a persisted lexicographic watermark (`config/recovery-scan.json`) so a tree larger than one pass
  advances instead of revisiting the same first batch.

### MP3 transaction identity
- The exact, collision-resolved MP3 destination is reserved in both receipts before encoding.
- Recovery accepts an MP3 only after Media Foundation decoding and a plausible duration check
  against the recorded source; a positive-length file, an unrelated MP3 or an unavailable decoder
  falls back to the verified WAV. The WAV is never deleted on the strength of an unverified MP3,
  and the intermediate WAV stays indexed until the MP3 is verified and indexed.
- An MP3 that exists but cannot be indexed keeps both files and both receipts for the next launch;
  encoding/verification failure retires the MP3 claim only after the kept WAV is indexed.

### Crash matrix and tests
- The existing `DurableFinalizationTests` suite now covers WAV completion, structural
  verification, both receipt reservations, before/after rename, published receipts, History
  persistence, MP3 reservation/encoding/indexing, intermediate-WAV cleanup, segment rotation and
  deferred writer finalization. Restart semantics reconstruct the stores and recovery services.
- A new `FastVRecorder.CrashHarness` child process terminates itself immediately after the rename,
  and the test recovers the exact committed file from the real on-disk crash footprint.
- Suite: 213 xUnit tests (125 Core + 88 Integration), plus `Test-PublishSafety.ps1`.

### Physical hardware (0.0.6 candidate)
- The ATR2100x-USB is now the active default capture endpoint on this host. Real recordings through
  the production engine produced nonzero 16-bit signal (peak ≈ 0.0005, max |sample| 17–18 ambient),
  including pause/resume, explicit endpoint selection, WAV, verified MP3 (1.56 s), playback of the
  last file and settings persistence across a reload. In the packaged candidate, global `Alt+0`
  produced a real 3.3 s WAV (316,844 bytes, max |sample| 19) and a forced termination during a
  second recording was recovered on restart (1.51 s `_RECOVERED.wav`, one History entry, clean
  journal, source part preserved). Device unplug/reconnect, packaged-UI pause/resume and the
  playback hotkey remain manual.

## 0.0.5 — 2026-11-26

Final stabilization pass (SAIHANDOFF-4): recovery ownership, durable indexing, receipt identity,
settings reconciliation and reproducible packaging.

### Recovery ownership
- A live writer is now detected with the OS sharing rules instead of a 200 ms length-growth
  heuristic. Recovery opens the `.wav.part` with `FileShare.None`; the recorder keeps it open with
  `FileShare.Read`, so a paused, buffered or storage-stalled writer is still recognized and its
  file is never snapshotted. Access-denied/unknown ownership also skips instead of guessing.
- Recovery coordinators serialize on an exclusive per-folder lease file (OS-enforced, cross-session
  and cross-installation). If the lease or the ownership proof cannot be acquired, the scan is
  skipped and reported — never run unprotected. The previous `Global\` mutex could fail to be
  created and silently continue scanning.
- Journal entries must name a `.wav.part`; entries are normalized to full paths so relative
  aliases are removed after recovery, and property names are read case-insensitively. A partial
  that is itself a reparse point is refused. Journal paths outside the configured folder remain
  supported (explicitly configured or moved storage).
- The part file, its metadata and the original audio are still never deleted.

### Durable History reconciliation
- Recovered audio publication no longer depends on History persistence. History failures return a
  result (`TryAdd`/`TrySave`), keep the journal entry, surface a warning and are retried on the
  next launch without creating another recovered WAV.
- A verified recovered output left by an interrupted transaction is adopted from any canonical
  sibling (`_RECOVERED.wav`, `_RECOVERED_001.wav`, …) only when its PCM SHA-256 equals the part's
  payload. History entries are added only when missing, so pins and metadata are preserved.
- A recovery transaction is closed only when both indexing and a recovery receipt landed.
  Index failures during recording, rename, delete and folder rescan are surfaced in the UI.

### Unrecoverable receipts
- Receipts are bound to the source's length, a bounded sample hash (first/last 1 MiB), the header
  hash and the last-write ticks. A repaired header or rewritten audio at the same file length is
  re-evaluated.
- Malformed or identity-less legacy receipts no longer suppress audio forever; they are
  re-evaluated once and rewritten. Destination-side verification/copy failures are transient and
  never write a permanent receipt; unreadable sources are not classified as corrupt.
- Explicit **Retry Recovery** bypasses matching receipts. A matching receipt still prevents
  repeated parsing/work on genuinely unrecoverable files.

### Settings and runtime
- A valid newer `settings.json` written by another process after startup is never overwritten by a
  stale in-memory copy; the save is refused with a clear message, the on-disk document and its
  backup are preserved, and a restart adopts them.
- When previously unreadable settings become readable, the reloaded document is adopted and
  applied to the live window: theme, language, diagnostics, startup state, hotkeys, device list,
  tray and window bindings — then saved. The shutdown save can no longer persist stale defaults.
- A language switch emits one change notification instead of five, so one switch rebuilds the
  device list and re-registers hotkeys once.
- Pause/resume keeps the capture device snapshot taken at recording start; a settings reload
  during an active recording cannot silently swap the microphone.

### Packaging
- New `scripts/Package.ps1` produces `release/FastVRecorder-<version>-win-x64.zip` from the verified
  `publish-manifest.json` only: every file and hash is checked against the manifest, runtime data,
  journals, partial/recovered files, logs and staging metadata are excluded, and the archive is
  byte-identical on PowerShell 7 and Windows PowerShell 5.1 (ordinal entry order, fixed timestamps,
  bsdtar). It updates `release/SHA256SUMS.txt` append-only.

### Tests
- 159 xUnit tests (101 Core + 58 Integration). New regressions cover held/paused writers, folder
  lease contention, journal aliases, malformed/legacy/repaired receipts, forced retry, held
  History saves with retry indexing, numbered interrupted outputs, and external settings edits.
- Publish-safety suite unchanged at 139 assertions; verified on PowerShell 7 and 5.1.

### Performance and environment
- Startup on this host: the isolated staging copy reached a visible window in 1.33–1.99 s warm;
  the final packaged artifact measured 5.2 s cold and 4.4–6.6 s warm while another application
  was loading the host. Working set ≈ 160 MB, private bytes ≈ 105 MB, managed heap ≈ 13 MB,
  23–25 threads, ≈ 860–880 handles, idle CPU 0.031 s per 30 s.
- Real microphone acceptance remains NOT VERIFIED on this host: no default capture endpoint
  (`Core Audio error 0x80070490`); the only enumeration entry is the system-default placeholder.
  MP3/Media Foundation encoding is available (`available=True`).

## 0.0.4 — 2026-11-26

Final reliability audit (SAIHANDOFF-3): publication trust, recovery identity and settings safety.

### Security and publication
- The publish manifest now has a strict relative-path contract: parent traversal, rooted/UNC
  paths, alternate data streams, reserved device names, ambiguous segments, invalid digests and
  case-insensitive duplicates are rejected before any mutation. Every destination is proven to
  stay inside the authorized root.
- A damaged or missing manifest can no longer authorize a destructive legacy update; unowned or
  user-modified destination files are refused instead of overwritten.
- Reparse points are refused on every existing destination file and ancestor, so a junction or
  symlink cannot redirect a write or a deletion.
- Updates are transaction journaled: complete preflight, per-file atomic replacement, preserved
  previous generation and automatic rollback on failure or interruption. A concurrent publish is
  refused by an exclusive target lock, and staging ownership is proven by a marker plus a live
  lease instead of a folder-name prefix.
- Publishing refuses to proceed when a running FastVRecorder process cannot be inspected.
- Rollback is hash-conditioned: the journal records each published file's new hash, and a
  rollback restores or deletes only bytes this transaction wrote (or its verified pre-image).
  A file edited after its backup is preserved as a newer local edit instead of being overwritten.

### Recording completion
- Deferred writer finalization now shares the single completion path with the normal stop route:
  it retries gate acquisition, reconciles History and state to Idle, never emits a duplicate
  terminal event or a false success cue, and always clears the pending flag even after a crash.
- Application exit while deferred finalization is pending waits for it and records a precise
  recovery message when the partial file must be recovered on the next launch.
- MP3 conversion indexes the intermediate WAV before encoding, records a missing segment instead
  of silently skipping it, tolerates post-encode metadata I/O errors, and keeps/indexes the WAV
  when it cannot be removed after a successful conversion.
- `HistoryStore.RefreshExistence` updates entries under the same lock that serializes saves.

### Recovery
- Recovery markers and metadata are advisory. A surviving output is trusted only when its PCM
  SHA-256 payload matches the partial recording's payload and its path is the canonical sibling
  `_RECOVERED.wav`; arbitrary, external, damaged or unrelated same-length files are rebuilt from
  the original audio.
- Unrecoverable markers are bound to the partial file's length, folder scans never follow
  junctions, and `RecoverAll` is serialized (process and cross-session) so a startup scan and
  Retry cannot duplicate output. A crash-recovery scan no longer blocks starting a recording.

### Settings
- Explicit Missing/Readable/AccessDenied/SharingViolation/IoError states distinguish a missing
  document from an inaccessible one. An unreadable primary with a valid backup keeps the backup
  in memory but stays read-only, so the newer primary can never be overwritten by older state.
- A damaged primary is never rotated into the last valid backup, a settings file that appears
  after a defaults load is not overwritten, and access restored inside the same window is
  re-read instead of discarded.

### Performance
- Language packs load lazily (English plus the active language); Media Foundation probing runs
  after the window is visible. Startup now writes a phase-timing diagnostic line.
- Measured on this host: window visible in 1.5–2.6 s (settings ≈ 20 ms, language/theme ≈ 65 ms),
  managed heap ≈ 12.5 MB, tray working set ≈ 158 MB (0.0.2 baseline 170.3 MB), tray idle CPU
  0.00–0.05 s per 30 s. Real microphone acceptance is NOT VERIFIED: this host exposes no capture
  endpoint (`Core Audio error 0x80070490`).

### Tests
- 141 xUnit tests (97 Core + 44 Integration), including reparse refusal, interrupted-publication
  rollback, publish locking, recovery identity/adoption, junction scans, unreadable-primary
  settings and recovery-race coverage.
- Publish-safety suite covers 139 assertions on PowerShell 7 and Windows PowerShell 5.1.

## 0.0.3 — 2026-11-26

Review follow-up for trusted recordings.

### Fixed
- Queue overflow is no longer reported as success. Dropped audio bytes force
  `PartialSaved`, persist the dropped-byte note in History, show a warning and play the error cue
  instead of `done.wav`.
- An existing `settings.json` that cannot be read (for example a transient antivirus/backup lock)
  is no longer treated as corruption. The app keeps defaults in memory, refuses to overwrite the
  file, and tells the user to restart after fixing access; hotkeys and settings cannot be silently
  replaced.
- MP3 finalization wraps post-encode I/O in the engine error path, so an exception cannot strand
  the state machine in `Finalizing` without a completion event.
- A recovery marker whose output file is missing no longer hides the `.part`; recovery rebuilds
  the verified `_RECOVERED.wav`.
- Assets installed before manifests existed are adopted into the manifest only when byte-identical
  to the shipped file, so later updates replace them while user-modified themes, languages and cues
  remain protected.
- `Publish.ps1` now stages `THIRD-PARTY-NOTICES.md`, `LICENSE.txt` and `ThirdPartyNotices.txt`
  from the SDK, making the release package reproducible instead of relying on a manual step.

### Tests
- 127 xUnit tests (89 Core + 38 Integration), including queue-overflow outcome, locked settings
  preservation and stale recovery markers.
- Publish-safety suite covers 45 assertions, including adoption of pre-manifest assets.

## 0.0.2 — 2026-11-26

Data-safety and reliability hardening.

### Fixed
- Publishing and clean scripts no longer remove the portable runtime directory. Publishing
  builds in an isolated staging folder, validates the package, replaces only owned application
  artifacts, and preserves `config/`, recordings, journals, partial files, custom themes,
  language overrides, cues and unknown user files. Unsafe, reparse-point, source-tree and
  non-runtime targets are refused; a failed build leaves the last package untouched.
- Writer ownership: a stop that times out no longer finalizes concurrently. The session stays
  blocked with a truthful error until the writer exits, then finalizes under the engine gate.
- Recovery no longer deletes zero-byte files referenced by metadata, writes through an owned
  temporary path, adopts verified output after a crash, tolerates short stream reads, keeps
  journal entries for disconnected volumes, distinguishes transient from permanent failures,
  and exposes a retry action.
- Recording outcomes are an explicit contract (`Success`, `PartialSaved`, `FailedRecoverable`,
  `FailedNoOutput`, `CancelledNoAudio`); `done.wav` is played only for complete success,
  `error.wav` for partial/failed, and stale session events are ignored.
- MP3 is encoded through a temporary file, validated with Media Foundation for duration and
  decodability, published without overwrite, and the WAV is kept on any failure.
- History saves are serialized with their write; latest-existing selection skips missing files
  and uses file time; a bounded folder rescan indexes existing recordings without deleting data.
- Hotkey editor warns when Ctrl+Alt is AltGr on international layouts.

### Tests
- Publish-safety script covers 42 protected-file/target scenarios with SHA-256 checks.
- 123 xUnit tests (87 Core + 36 Integration), including writer timeout, partial outcomes,
  recovery transaction/idempotency, MP3 validation and audio-signal fidelity.

### Release
- Self-contained win-x64 package with documentation and screenshots, no `config/`, recordings,
  logs or recovery artifacts; SHA-256 checksums and a clean-extraction recording test.

## 0.0.1 — 2026-11-26

Initial autonomous build.

### Added
- Portable .NET 10 WPF application with a single window: Recorder, History, Keys, Settings.
- WASAPI shared-mode capture, raw mode preferred; float/PCM conversion, channel mapping and
  resampling on the writer thread.
- WAV PCM 16-bit / 24-bit / Float32 output and Media Foundation MP3 (probed; hidden when
  unavailable).
- Explicit recording state machine with serialized commands; concurrent start/stop protection;
  pause/resume.
- Bounded audio queue with overflow reporting; 1.5 s fsync checkpoints; 2 GiB segment rollover.
- Crash-safe `.wav.part` + `.recovery.json` pipeline; startup scan builds verified
  `_RECOVERED.wav` files and indexes them in History; damaged parts are kept for diagnosis.
- Atomic, portable settings with schema version, backup, per-section tolerant load, import,
  export, reset, and read-only detection.
- OBS-like filename presets, persistent counters, collision suffixes, date folders, safe names,
  and atomic reservation.
- Microphone test with a live level meter and an automatic no-signal warning during recording.
- 33 UI languages (English, Russian, 29 European languages, Simplified Chinese, Japanese, Korean,
  Arabic with right-to-left layout), switchable at runtime, embedded packs with `languages/`
  overrides.
- Editable recording-folder path in Settings (absolute, relative, or `%ENV%` variables), with
  create-on-apply and inline invalid/unavailable feedback.
- Notification output-device selector using WASAPI shared playback, with a WaveOut fallback.
- Persistent History with playback, open/reveal/copy, inline rename, and Recycle Bin deletion.
- Native `RegisterHotKey` + `MOD_NOREPEAT` hotkeys with a transactional editor for eight actions,
  global/local scopes, reserved-combination checks, and capture-safe suspension.
- Default `Ctrl+Alt+L` opens and plays the last recording in the Windows default player
  (schema v2 migration assigns it to existing settings).
- Tray icon with idle/recording/paused/error variants and a full context menu.
- Original start/done/error cues with 35 % default volume, per-event toggles and previews;
  missing assets never block recording.
- Wintage Golden Default theme and all original Wintage theme files; live theme switching and
  English/Russian runtime language switching.
- Multi-resolution application icon and tray derivatives from the original `media/favicon.png`.
- 103 xUnit tests covering core behaviour and end-to-end recording/recovery with a fake device.
- Build, test, publish, and clean scripts; README, architecture, acceptance matrix, roadmap.

### Fixed
- Global **Show / hide window** shortcut did nothing: the view-model event was never
  connected to the window. Wired it, and an unfocused visible window is now brought forward
  instead of being hidden.
- Silent recordings: `BoundedAudioQueue` wrote at the read index instead of a separate write index,
  corrupting queued audio under load. A dedicated write cursor and regression tests fixed the
  end-to-end signal path; a live microphone recording now contains non-zero samples.

### Notes
- FLAC and Opus are deliberately not offered: no codec is bundled and unsupported formats must
  not appear in the production UI.
- Version requested by the operator: 0.0.1.
