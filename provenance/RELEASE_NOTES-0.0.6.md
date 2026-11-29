# FastVRecorder 0.0.6 — release notes

0.0.5's tag and archive predate the post-release reliability commits (T-15/T-16/T-17). 0.0.6 is
built from the product commit named below and contains every fix up to this candidate. It is a
portable, self-contained win-x64 build; no installer and no external .NET runtime are required.

## Highlights

- **Receipt generations have an owner.** The previous generation is written only into a `.bak`
  that is classified with the same `RecordingId` and `PartPath`, re-read through the acquired
  write handle, and never replaced when it holds a newer revision. Foreign, malformed,
  unreadable, linked and reparse-point backups keep every byte, and a backup that cannot be
  written is reported as a durability warning instead of silently costing the last generation.
- **A rename cannot outrun its own record.** A History rename creates an exclusive intent and
  flushes it to disk before the file moves; if the intent cannot be created, the recording is not
  moved and the refusal is shown. An unresolved, malformed or foreign intent is never replaced,
  and completion deletes only the transaction record it created.
- **Recovery proves it is looking at the same recording.** The intent carries the recording's size
  and SHA-256 from before the move; the index is updated only when the destination still holds
  those bytes. Legacy intents are accepted only when the destination predates the request, and an
  ambiguous or inaccessible state keeps the intent instead of touching unrelated audio.
- **Scratch files are deleted by identity.** Recovery temporaries, encoder temporaries, the
  writability probe and `AtomicFile` temporaries capture their file-object identity at creation;
  a replacement at the old name survives, and an identity that was never captured leaves an
  identifiable residue instead of a guessed delete.
- **History cannot be destroyed by a transient lock.** An unreadable `history.json` is preserved
  (never treated as "no entries"); a damaged primary is kept as `history.json.corrupt` (or the
  first free numbered variant, never overwriting an earlier witness) and never rotated into a
  valid backup; a newer valid document from another process is merged path-by-path so pins and
  notes survive; a newer malformed document refuses the stale write.
- **Startup refuses rather than run two writers.** If a writable portable folder's exclusive lease
  cannot be acquired, the app shows an explicit error and exits. A read-only portable folder runs
  as a genuinely non-mutating limited mode (settings, History, counters and journal stay in
  memory).
- **Durable finalization receipts.** The journal records the reserved final path before the rename
  and the published path after it; a receipt is retired only after the History write succeeded.
  The next launch indexes a committed WAV/MP3 exactly once, without duplicating a recording.
- **Recovery keeps the source identity.** A read guard denies writers/deleters for the whole
  recovery, source length/last-write is rechecked before publication, redirected directory chains
  are refused, and the scan is bounded.
- **Packaging is one verified transaction.** One immutable manifest generation governs the
  package; checksums come from the verified archive member; the ledger is replaced atomically; a
  same-version archive with different bytes is never replaced; non-ASCII names are supported while
  PowerShell 5.1/7 reproducibility is preserved.
- **Counters are serialized, not merely merged.** `JsonCounterStore.Next` holds a bounded OS
  lock-file lease across the read-allocate-persist section, so two store instances cannot hand
  out the same number; the file itself is still created with `CreateNew`, so existing audio is
  never overwritten even when persistence is unavailable.
- **Release truth:** 0.0.5 (`3e00337`, archive `B66394AB…`) does not contain the reliability
  commits; 0.0.6 is the first candidate that does. The T-14 release surface is complete: the
  repository carries genuine Estonian, Russian ded-style and Japanese README mirrors, and the
  SAIPEN release-parity gate returns `PARITY_OK` without an engine change.

## Verification

- 354/354 xUnit tests (184 Core + 170 Integration), 0 failed, 0 skipped with `FVR_REQUIRE_MP3=1`;
  integration duration 12-14 s, command wall time 21 s including build.
- Publish-safety suite: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1 and on
  PowerShell 7.
- Real hardware microphone acceptance: **MANUAL_NOT_VERIFIED in this cycle.** The build host
  exposed no capture endpoint (Core Audio `0x80070490`; its endpoint list holds output devices
  only), so the ATR2100x path could not be exercised. Historical non-zero capture on the T-21
  candidate line (peak −66.2 / −65.7 dBFS, RMS −78.5 dBFS) is evidence of live signal, not of
  speech intelligibility. Global hotkey registration in the packaged app is verified from the
  startup log; physical key presses, speech intelligibility and unplug/reconnect remain MANUAL.
- The packaged app was extracted to an empty directory and restarted from it: it created `config/`,
  registered `Alt+0` and `Ctrl+Alt+L`, probed Media Foundation (`available=True`) and reported no
  recovery failures.
- Every archive entry was re-hashed from the extracted package: 345/345 manifest entries match,
  0 missing, 0 unexpected, and no runtime data (`config/`, `Recordings/`, logs, journals, partial
  or recovered files) is present.

## Artifact

- File: `release/FastVRecorder-0.0.6-win-x64.zip`
- Bytes: 68,979,502
- SHA-256: `F8440322062DCE01F5747A49CC8CB7A14EAF59AAA03544247BF54C76A8D970AC`
- Extracted `FastVRecorder.exe`: SHA-256
  `CFB81DF791EAD040F298320EBADD5505E0D0882AEE10050E10C9761BECC30100`, product version
  `0.0.6+06777fb`, file version `0.0.6.0`, self-contained (included frameworks
  `Microsoft.NETCore.App 10.0.15`, `Microsoft.WindowsDesktop.App 10.0.15`).
- Built from product commit `06777fb` (annotated tag `v0.0.6` names that commit); the archive was
  produced through `scripts/Publish.ps1` and `scripts/Package.ps1 -RebuildCandidate`, which
  re-opened the archive and verified every entry against `publish-manifest.json`. An independent
  PowerShell re-hash of the extracted tree matched all 345 manifest entries, with no unexpected
  package files.
- The first install-copy attempt stopped with a transient `Insufficient quota to complete the
  requested service.` error and rolled back automatically (the V: volume then reported about
  163 GB free); a clean retry to the same empty target succeeded. The failure is recorded as an
  unexplained transient, not classified as environmental.
- Machine-verifiable provenance is tracked at `provenance/RELEASE_EVIDENCE.json`, independent of
  this gitignored `release/` directory. It also lists the superseded 272- and 315-test candidates
  with their own hashes so historical evidence is not confused with the current artifact.
- Size and SHA-256 are also recorded in `release/SHA256SUMS.txt` (generated from the verified
  archive).
- Contents: 346 entries (345 manifest-owned files plus `publish-manifest.json`), including all four
  README files (`README.md`, `README.ee.md`, `README.ded.md`, `README.ja.md`); no `config/`,
  `Recordings/`, logs, journals, partial/recovered files, staging metadata or publication locks.
- Packaging is byte-reproducible from the recorded staged tree; byte-reproducible compilation is
  not claimed, because build inputs also include project properties, the SDK version, media,
  themes, languages and other packaged resources.

## Release surface (T-14 candidate)

- The SAIPEN ship parity gate requires `VERSION`, `README.md`, `README.ee.md`, `README.ded.md`,
  `README.ja.md`, `CHANGELOG.md` and `.saipen/IDENTITY.md`, with exactly one literal
  `**v<version>**` marker in every README. The repository now carries a genuine localized release
  surface: Estonian, Russian ded-style and Japanese mirrors of the same README, each with a
  `**v0.0.6**` marker and a language switcher.
- `Publish.ps1` packages all four README files so the switcher also resolves in the extracted
  folder; the publish guard validates their relative links before the package is installed.
- Direct `_check_parity(root, "0.0.6")` returns `PARITY_OK`; `saipen ship --dry-run` no longer
  reports a parity failure or `TAG_CONFLICT`. Remote publication remains blocked by missing
  GitHub credentials on this host (`gh` is unauthenticated), not by the release surface.

## Final destructive boundaries (T-22 candidate)

- Deleting the intermediate WAV and deleting an MP3 that failed decoder verification now use
  delete-on-close on the verified file object instead of a pathname checked earlier. A replacement
  that appears between verification and deletion keeps its bytes in both the normal finalization
  path and the recovery retry.
- `OwnedFile` refuses directories, reparse points and multiply-linked files and arms the delete
  disposition only when deletion is requested, so an abandoned handle never removes anything.
  `VerifiedAudioFile` proves the reopened pathname is the same volume/file identity as the handle
  whose bytes were hashed.
- An encoder hook that throws is treated as an encoder failure: its private output is removed only
  while its bytes still match the recorded identity, and publication is refused when neither
  receipt can record the encoded identity and destination.
- Verification: 272 xUnit tests (143 Core + 129 Integration), 0 failed, 0 skipped with
  `FVR_REQUIRE_MP3=1`; publish safety 161 passed / 0 failed / 0 skipped on Windows
  PowerShell 5.1.

## Transaction identity and receipt convergence (T-21 candidate)

- Completed WAV segments carry their exact PCM SHA-256; an MP3 carries the SHA-256 of the
  encoder-owned bytes, persisted in both receipts before the rename. The intermediate WAV is
  deleted only after the final MP3 and the intermediate payload are both revalidated; a mismatch,
  a failed deletion or a failed History retirement keeps both files and an actionable receipt.
- Journal and sidecar receipts carry a stable transaction id and a monotonic revision. Recovery
  reconciles them by revision, preserves equal-revision conflicts and unrelated transaction ids,
  runs published-receipt reconciliation under the folder lease, and never adopts a competing final
  file while the genuine source part still exists.
- Cleanup outcomes are explicit and retried idempotently; composed WAV/MP3 collision names
  (`stem_001_001.mp3`) are recovered without overwriting user files; the journal write path holds
  an OS lease, preserves partially unreadable documents byte-for-byte and refuses to rotate an
  unreadable backup away.
- Verification: 258 xUnit tests (143 Core + 115 Integration), 0 failed, 0 skipped, Media
  Foundation MP3 codec available; publish safety 158 passed / 0 failed / 2 skipped on Windows
  PowerShell 5.1 and PowerShell 7.
