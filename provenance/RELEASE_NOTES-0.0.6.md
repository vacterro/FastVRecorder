# FastVRecorder 0.0.6 — release notes

0.0.5's tag and archive predate the post-release reliability commits (T-15/T-16/T-17). 0.0.6 is
built from the product commit named below and contains every fix up to this candidate. It is a
portable, self-contained win-x64 build; no installer and no external .NET runtime are required.

## Highlights

- **Receipt generations have an owner.** The previous generation is written only into a `.bak`
  that is classified with the same `RecordingId` and `PartPath`, re-read through the acquired
  write handle, and never replaced when it holds a newer revision. The revision is revalidated on
  the bytes behind that handle, so a backup advanced inside the classification-to-mutation window
  is preserved instead of downgraded; same-revision divergent bytes are equally preserved. A
  stale primary submission is refused rather than rolling a newer durable generation back.
  Foreign, malformed, unreadable, linked and reparse-point backups keep every byte, and a backup
  that cannot be written is reported as a durability warning instead of silently costing the last
  generation.
- **A rename cannot outrun its own record, or move the wrong object.** A History rename captures
  the recording's content and file-object identity, creates an exclusive intent and flushes it to
  disk before anything moves; if the intent cannot be created, the recording is not moved and the
  refusal is shown. The move is issued on a handle whose object identity matches the capture, so a
  replacement that takes the source name after the intent exists is never moved, and the
  destination must resolve to that same object before the index is rewritten. Reparse points and
  multiply-linked sources are refused as ambiguous, and a destination that cannot be reopened
  after the move is treated as an unproven outcome: the record is kept so the next start verifies
  the bytes and repairs the index. An unresolved, malformed or foreign intent is never replaced,
  and completion deletes only the transaction record it created.
- **Recovery proves it is looking at the same recording.** The intent carries the recording's size
  and SHA-256 from before the move; the index is updated only when the destination still holds
  those bytes. A legacy intent written before content identity existed is never accepted from
  timestamps alone: it is kept with a diagnostic; the operator can accept the legacy destination
  or abandon the record with `--resolve-rename=accept|abandon`, and neither route moves or deletes
  audio. A failed record retirement is reported as an incomplete resolution, never as success.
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
  lock-file lease across the read-allocate-persist section. Without the lease a value is allocated
  in memory only: the shared document is not written, the lease failure is retained and the
  pending increment is merged by the next leased operation. Loading and peeking never create
  corruption witnesses, so inspecting a damaged counter document leaves the disk untouched. The
  file itself is still created with `CreateNew`, so existing audio is never overwritten even when
  persistence is unavailable.
- **Release truth:** 0.0.5 (`3e00337`, archive `B66394AB…`) does not contain the reliability
  commits; 0.0.6 is the first candidate that does. The T-14 release surface is complete: the
  repository carries genuine Estonian, Russian ded-style and Japanese README mirrors, and the
  SAIPEN release-parity gate returns `PARITY_OK` without an engine change.

## Verification

- 382/382 xUnit tests (208 Core + 174 Integration), 0 failed, 0 skipped with `FVR_REQUIRE_MP3=1`;
  core 8 s, integration 24 s, command wall 72.2 s on the final recorded run (identical runs this
  cycle measured 17.9-26.0 s, recorded as host-load variance, not a test regression). SAIPEN suite
  record `.saipen/evidence/suite/fa879f7fd75255c4-20261129T165833757374Z.json`, PASS, exit 0.
- Focused RED/GREEN pair for the SAIHANDOFF-10 findings: `Saihandoff10RedWitnessTests` fails 5/5
  on the pre-fix tree `f802792` and passes 5/5 in the final suite, using only APIs that already
  existed before the fix.
- One focused independent review of the repaired paths found two material issues (an unproven
  destination retired the durable intent; a failed legacy retirement reported success), both
  fixed in the final product commit with dedicated witnesses.
- Publish-safety suite: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1 and on
  PowerShell 7.
- Real hardware microphone acceptance: **MANUAL_NOT_VERIFIED in this cycle.** PnP enumeration
  lists a `Microphone (ATR2100x-USB Microphone)` endpoint with status `Unknown`, and the last
  dynamic Core Audio probe still returned `0x80070490`. No authorized operator was available to
  speak, press `Alt+0`, pause/resume or replug the device, and unattended ambient recording is
  prohibited, so no physical acceptance check was performed. Historical non-zero capture on the
  T-21 candidate line (peak −66.2 / −65.7 dBFS, RMS −78.5 dBFS) is evidence of live signal, not
  of speech intelligibility.
- The packaged app was extracted to an empty directory (346 files) and started twice from it: it
  created `config/`, `docs/`, `languages/`, `media/` and `themes/`, stayed alive, and the second
  extraction reported product version `0.0.6+401c76b` from the packaged executable. It was
  stopped by its own process id.
- Every archive entry was re-hashed against `publish-manifest.json`: 345/345 match, 0 missing, 0
  unexpected, and no runtime data (`config/`, `Recordings/`, logs, journals, partial or recovered
  files) is present in the archive.

## Artifact

- File: `release/FastVRecorder-0.0.6-win-x64.zip`
- Bytes: 68,982,025
- SHA-256: `7D4F0C01359B6ED2FE323EE091A49A718F6FAF00204A359854B4BF6564EC0967`
- Extracted `FastVRecorder.exe`: SHA-256
  `D3BCEF717D6615E8D21B0497EBA77F910C7A67E8F7299F515FCD716BE0B8D266`, product version
  `0.0.6+401c76b1b4417f7a50a889b6bd83515b0eb59dd8`, file version `0.0.6.0`, self-contained
  (included frameworks `Microsoft.NETCore.App 10.0.15`, `Microsoft.WindowsDesktop.App 10.0.15`).
- Built from product commit `401c76b` (annotated tag `v0.0.6`, object `3312f1a2`, names that
  commit; product code unchanged since `5aa89e7`, the changelog shipped inside the archive is the
  `401c76b` revision); the archive was produced through `scripts/Publish.ps1` and
  `scripts/Package.ps1 -RebuildCandidate`, which re-opened the archive and verified every entry
  against `publish-manifest.json`. An independent Python re-hash of the archive matched all 345
  manifest entries, with no unexpected package files.
- Machine-verifiable provenance is tracked at `provenance/RELEASE_EVIDENCE.json`, independent of
  this gitignored `release/` directory. It preserves the superseded 272-, 315- and 354-test
  candidates with their own hashes so historical evidence is not confused with the current
  artifact, and it records the historical T-24/T-25 RED witness pairs next to the T-26 pair.
- Size and SHA-256 are also recorded in `release/SHA256SUMS.txt` (generated from the verified
  archive).
- Contents: 346 entries (345 manifest-owned files plus `publish-manifest.json`), including all four
  README files (`README.md`, `README.ee.md`, `README.ded.md`, `README.ja.md`); no `config/`,
  `Recordings/`, logs, journals, partial/recovered files, staging metadata or publication locks.
- Packaging is byte-reproducible from the recorded staged tree; byte-reproducible compilation is
  not claimed, because build inputs also include project properties, the SDK version, media,
  themes, languages and other packaged resources.
- Publication status: **PUBLISHED.** `main` (`802a383`) and the annotated `v0.0.6` tag
  (`3312f1a`, peeled to `401c76b`) are present on both
  `github.com/vacterro/FastVRecorder` and `gitlab.com/vacuum34/FastVRecorder`.
  The candidate ZIP was not re-uploaded: its SHA-256 and all 345 manifest-owned entries were
  re-verified locally against `publish-manifest.json` before publication.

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
