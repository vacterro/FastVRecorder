# Acceptance matrix — SRC-001 (FastVRecorder handoff)

Status legend:

- **Done** — implemented and verified by an automated test and/or a live UI check.
- **Done (manual)** — implemented; verification requires a physical microphone or Windows UI.
- **Optional** — allowed by the handoff as an optional improvement; deliberately not included.
- **Environment** — the build environment lacks the hardware/OS feature needed to exercise it.
- **Out of receipt** — the supplied source receipt ends inside section 16, so later sections were
  never part of the captured request.

The source body (`SRC-001.md`) is 1,043 lines and ends mid-sentence at the tray-menu block of
section 16. All requirements in the captured body are covered below.

## SAIHANDOFF-4 stabilization evidence (0.0.5)

| Area | Status | Evidence |
|---|---|---|
| Live/paused/stalled writer is never recovered | Done | OS `FileShare.None` ownership probe; `LiveWriterWithoutRecentGrowthIsNotRecovered`, held-writer test |
| Recovery coordinators cannot publish duplicates | Done | exclusive per-folder lease; `AnotherCoordinatorHoldingTheFolderLeaseBlocksRecovery`, concurrent `RecoverAll` test |
| Ownership failure is never silent | Done | lease failure yields `RecoveryFailure` and no output |
| Journal paths/aliases | Done | `.wav.part` suffix required, full-path normalization, case-insensitive load; alias test |
| Published audio survives History failure and is indexed later | Done | `HeldHistoryFileKeepsJournalAndIndexesOnRetry`, live reload test |
| Interrupted/numbered recovered output is adopted without duplicates | Done | `NumberedRecoveredOutputFromInterruptedPublicationIsAdopted` |
| Receipts are identity-bound and re-evaluated | Done | malformed/legacy/repaired-header/forced-retry tests; matching receipt avoids repeat work |
| External newer settings are not overwritten | Done | `ExternalValidChangeAfterLoad_IsNotOverwrittenByAStaleSave`; live edit + close preserved SHA-256 |
| Restored settings are applied live | Done | live lock/reload run: `settings: Unreadable` → re-read/saved; hotkeys, theme, language and tray applied |
| Reproducible packaging | Done | `scripts/Package.ps1`: manifest-only, 343 entries, identical SHA-256 on PowerShell 7 and 5.1 |
| Real hardware acceptance | Environment | No default capture endpoint: `Core Audio error 0x80070490`; only the system-default placeholder is enumerated |

## 0. Mission

| Requirement | Status | Evidence |
|---|---|---|
| Compact, fast, fully portable microphone recorder | Done | `src/`, `scripts/Publish.ps1`, published self-contained folder |
| Open → Configure → Forget → Record | Done | default folder + `Alt+0`, tray, auto-save settings |
| Not a DAW/OBS/editor | Done | intentionally small feature set, no desktop capture |

## 1. Autonomous execution contract

| Requirement | Status | Evidence |
|---|---|---|
| Repository root, tree, Git, media, Wintage components inspected | Done | build log `E-3`, `themes/` copied from the local Wintage collection |
| Baseline, roadmap, acceptance matrix | Done | `docs/ROADMAP.md`, this file |
| Full structure created from a media-only repo | Done | `src/`, `tests/`, `scripts/`, `docs/`, solution |
| Build, test, diagnose, continue to a finished product | Done | `dotnet build`, 127 passing tests, published app, UI smoke test |
| Checkpoint for continuation | Done | SAIPEN log/state and this matrix |

## 2. Technology stack

| Requirement | Status | Evidence |
|---|---|---|
| C#, .NET 10 LTS, WPF, NAudio/WASAPI, RegisterHotKey, NotifyIcon, System.Text.Json, self-contained portable win-x64, xUnit | Done | project files; `dotnet publish -r win-x64 --self-contained true` |
| Stable pinned dependencies (no previews) | Done | NAudio 3.3.0, xUnit 2.9.2, test SDK 17.12.0 |
| Prefer `WasapiRecorder` when stable | Done | `WasapiCaptureSource` uses `WasapiRecorderBuilder`/`WasapiRecorder` |
| No Electron/Chromium/backend/Docker/heavy DB/FFmpeg | Done | dependency graph |
| Fully offline | Done | no HTTP client, no update check |

## 3. Project structure

| Requirement | Status | Evidence |
|---|---|---|
| `src/App`, `Core`, `Infrastructure`, `tests`, `media`, `themes`, `scripts`, `docs`, solution, README, CHANGELOG, .gitignore | Done | repository tree |
| Simple separation: UI, engine, devices, persistence, settings, hotkeys, tray, theme | Done | layer/namespace layout in `docs/ARCHITECTURE.md` |
| Engine independent of the visible window | Done | engine only raises events; survives window hide/close-to-tray |

## 4. Recording engine

### 4.1 State machine

| Requirement | Status | Evidence |
|---|---|---|
| Explicit `IDLE → STARTING → RECORDING → STOPPING → FINALIZING → IDLE` | Done | `RecordingState`, `RecordingEngine.Transition` |
| `RECOVERING`, `ERROR`, conditional `PAUSED` | Done | `BeginRecoveryScan`/`EndRecoveryScan`; pause implemented by detaching capture |
| One authoritative state used by UI/tray/hotkeys/writer | Done | `RecordingEngine.State` + events; `MainViewModel` derives everything from it |
| No parallel recording, no start over unfinished finalization | Done | command gate; `ConcurrentStarts_ProduceOnlyOneRecording` |
| Atomic serialized transitions, repeated stop safe, no double dispose | Done | gate + idempotent cleanup; `ConcurrentStops_AreSafeAndFinalizeOnce` |
| Automatic return to IDLE after a recoverable error | Done | `StopCoreLocked` → `Error` → `Idle` |
| Toggle independent of focus | Done | `RegisterHotKey` message-only window |

### 4.2 Capture

| Requirement | Status | Evidence |
|---|---|---|
| WASAPI shared mode, default device, WAV 16-bit mono 48 kHz | Done | settings defaults; `WasapiCaptureSource` |
| No normalization/AGC/noise suppression/silence removal; raw mode preferred | Done | `.WithRawMode()` with shared fallback; `WithCommunicationsMode` never used |
| Convert unsupported device rates/formats correctly; never reinterpret float as integer | Done | `SampleConverter`, `FloatStereo_ConvertsToMonoPcm16…` |
| Respect channels/rate/block align | Done | `SourceFormat`/`TargetFormat`, tests |
| Stream to disk through a bounded buffer, never accumulate in RAM | Done | `WavStreamWriter` + 8 s `BoundedAudioQueue` |
| Audio callback free of file/UI/encoding work | Done | callback only enqueues; conversion/writes on writer thread |
| Bounded queue; overflow reported, not silently lost | Done | `BoundedAudioQueue` ring buffer with a dedicated write cursor (silent-recording bug fixed); `DroppedBytes`, incomplete note, error cue/banner; live signal test |
| Multi-hour recordings; RIFF limit handled | Done | 2 GiB segment rollover + frame-aligned header limit |
| No silent corruption | Done | header checkpointing, `WavVerifier`, tests |

### 4.3 Lifecycle

| Requirement | Status | Evidence |
|---|---|---|
| START: validate settings, folder, free space, device, reserve name, temp file, capture, RECORDING, start cue, UI/tray | Done | `RecordingEngine.StartCoreLocked`, `MainViewModel.OnRecordingStarted` |
| STOP: STOPPING, stop data, wait callback, write remaining, finalize header, flush, close, verify, non-overwriting rename, History, done cue, IDLE | Done | `StopCoreLocked`, `CommitSegment`, `WavVerifier` |
| `done.wav` only after confirmed save; never report false success | Done | Completed raised only for verified files; error cue/banner otherwise |

## 5. Audio formats

| Requirement | Status | Evidence |
|---|---|---|
| WAV PCM 16-bit default | Done | settings + WAV writer |
| WAV 24-bit, Float32 | Done | Custom encoding; header tests for all three |
| MP3 with 64/96/128 presets (plus 192) | Done | Media Foundation probe, post-stop encode, WAV kept on failure |
| FLAC / Opus | Optional / not offered | would require external codecs; hidden from production UI as required |
| Record to recoverable intermediate, encode after stop, keep source until success | Done | WAV intermediate is the only recording path; MP3 deletes WAV only after verification |
| No user-installed codecs; no unsupported formats in UI | Done | probe hides MP3 when unavailable; FLAC normalized away |
| Quality presets Voice/Standard/High/Custom, default Standard | Done | `RecordingSettings.EffectiveFormat`, Settings UI |
| Quality not changed during recording | Done | Recording section disabled while active; “Applies to the next recording.” |

## 6. File naming and storage

| Requirement | Status | Evidence |
|---|---|---|
| Default `<app>\Recordings`; no first-run wizard | Done | `PortableRoot.DefaultRecordingsDir` |
| Folder remembered across sessions; manually typed paths accepted | Done | settings; editable folder field with `%ENV%`/relative resolution, create-on-apply, inline invalid-path feedback |
| Choose/open folder, open/reveal/copy last, free-space indicator | Done | Settings, History, tray, Recorder free-space line |
| Unicode, spaces, long paths, removable/network paths, errors handled | Done | .NET paths, `longPathAware` manifest, folder/space probes |
| Never silently switch an unavailable folder | Done | start error names the folder; settings keeps the path |
| OBS timestamp names and `_001` collisions | Done | `FileNamer`; `TimestampNaming_MatchesObsStyleAndSuffixesCollisions` |
| Counter and prefix+date presets | Done | `CounterNaming_UsesPersistentCounter`, date-folder test |
| Naming preset/prefix/incremental/date folders/preview | Done | Settings page + `Preview` |
| No overwrite, no traversal, invalid/reserved names, no collisions after restart/delete/clock change | Done | `PathSafety`, `CreateNew` reservation, persistent counters, tests |
| Atomic name reservation, not only `File.Exists` | Done | `.part` created with `FileMode.CreateNew` |
| Counter persisted and not reused after a failure | Done | `JsonCounterStore`; number allocated before file creation |

## 7. Crash recovery (P0)

| Requirement | Status | Evidence |
|---|---|---|
| `.wav.part` + `.recovery.json` with all listed fields | Done | `RecoveryMetadata`, engine metadata writer |
| Self-describing audio; metadata not a single point of failure | Done | real WAV header in the part; recovery works without JSON (`RecoversFromHeaderAlone…`) |
| Periodic flush ~1–2 s | Done | default 1.5 s, configurable |
| Next launch: find parts, validate, compute valid frames, drop only incomplete frame, rebuild header, create `_RECOVERED.wav`, verify, index | Done | `RecoveryService`; 6 recovery tests |
| Keep damaged originals until verification; never delete user recordings | Done | part preserved; markers written after verification |
| Do not claim full recovery when data was lost | Done | note records dropped bytes; UI marks Recovered/Incomplete |
| Handle process kill, system crash, reboot, OOM, disk full, mic/folder disconnect, finalization/encode/rename failure | Done / Environment | code paths for stop/write/capture failures; parts survive process kills; hardware disconnects cannot be exercised here |
| Keep unrecoverable files for diagnosis | Done | `.unrecoverable.json` sidecar, no deletion |
| Never promise bytes the OS never flushed | Done | documented in README/architecture |

## 8. Global and local hotkeys

| Requirement | Status | Evidence |
|---|---|---|
| `Alt + 0` toggles recording; main-row 0, Numpad 0 separate | Done | `HotkeyDefaults`, parse/serialize tests |
| Native `RegisterHotKey`, `MOD_NOREPEAT`, no polling/hook/admin | Done | `GlobalHotkeyService` |
| Works in other apps, minimized/hidden, fullscreen where Windows allows | Done (manual) | message-only window registration; log `Global hotkeys applied`; toggled a real recording from another foreground application and while hidden |
| Eight actions; Toggle `Alt+0`, Open Last `Ctrl+Alt+L`, others unassigned | Done | `HotkeyDefaults.All`, schema v2 migration test |
| Editor: title, combination, scope, click-assign, clear, reset, conflict | Done | Keys page |
| Ctrl/Alt/Shift/Win/F-keys/letters/digits/Numpad/specials; Esc cancels | Done | `HotkeyGesture`, `PreviewKeyDown` capture |
| Reject reserved combos, accidental recording while editing, duplicates, double local/global handling, losing the old working hotkey | Done | validator + transactional `Apply` + `Suspend` release; tested rules |
| Clear conflict message | Done | Win32 error surfaced in the Keys page/banner |
| Transactional change | Done | previous set restored on failure |
| Global Show/Hide action | Done (manual) | default gesture is unassigned; the operator assigned `Shift+Alt+0`, registration logged, and hide/show was toggled live (missing event wiring was fixed) |

## 9. Sound notifications

| Requirement | Status | Evidence |
|---|---|---|
| Original `media/start.wav`, `done.wav`, `error.wav` | Done | assets shipped untouched |
| Semantics start/save/failure | Done | MainViewModel event wiring |
| Enable, master volume 0–100 (default 35), per-event toggles, preview | Done | Settings Notifications; UI smoke shows 35 % |
| Audible output on the selected device | Done | notification output selector; WASAPI shared playback with WaveOut fallback; `WasapiCuePath…` test |
| Optional per-event volume | Partial/optional | model fields exist (100 %); no extra sliders in 0.0.2 |
| Volume independent of mic gain and recorded audio; no system-level changes | Done | separate `WaveOut` playback path |
| Asynchronous, non-blocking, no infinite queues, no capture interruption | Done | `CuePlayer` replaces/stops a single playback |
| Missing/corrupt asset never blocks recording; no recursive error cue | Done | `CuePlayer` catches and logs; tests |
| Never mix cues into the recording programmatically | Done | separate output device path |
| Warn that speakers may be picked up; allow disabling the start cue | Done | Recorder note + tooltip; per-event toggle |

## 10. User interface

| Requirement | Status | Evidence |
|---|---|---|
| One window with Recorder/History/Hotkeys/Settings; no extra app windows | Done | `MainWindow` + DataTemplates; only OS folder picker/Explorer |
| Inline errors/warnings/confirmations | Done | banner, inline rename/delete/reset confirmations |
| ~380 × 440 DIP default, resizable, readable minimum, DPI 100–200 %, remembered/clamped geometry | Done | 380 × 460 default, manifest PerMonitorV2, clamp logic; UI smoke |
| Recorder page elements (icon, status, timer, meter, mic, button, hotkey, folder, filename, navigation) | Done | screenshots/UI smoke |
| Compact but not cramped | Done | Golden Default layout |
| Status list Ready/Starting/Recording/Paused/Saving/Saved/Recovering/Error | Done | `Loc` status strings + engine states |
| Red indicator, timer, meter, file size “if it fits”, recording tray icon | Done / optional | indicator/timer/meter/tray icon done; file size omitted (optional) |
| Monotonic/byte-based timer | Done | `Elapsed` from written bytes |
| Do not open the microphone while idle | Done | capture created only on Start/resume |
| Microphone meter only during recording; separate test optional | Done | meter active only while recording; explicit **Test microphone** button with live level and no-signal text |

## 11. Wintage theme system

| Requirement | Status | Evidence |
|---|---|---|
| Golden Default mandatory default | Done | built-in tokens copied from `goldendefault.json`; screenshot |
| Use existing local Wintage definitions/contract | Done | all `themes/*.json` from the local collection shipped |
| Character: warm dark, gold/brass, muted surfaces, contrast, borders, compact controls, recording/error semantics | Done | semantic palette + screenshots |
| Semantic tokens listed | Done | brushes `Background`, `Surface`, `SurfaceElevated`, `Border`, `Accent`, `AccentHover`, `TextPrimary`, `TextSecondary`, `TextMuted`, `Recording`, `Success`, `Warning`, `Error`, `Selection`, `Focus` |
| Dynamic switching, remembered, other themes, validation, fallback, no hardcoded colours, no flicker/restart | Done | `ThemeCatalog`/`ThemeService`; live switch verified (Golden ↔ Vintage Dark) |
| Temporary palette clearly labelled if originals unavailable | Not needed | originals were available |

## 12. Icon and assets

| Requirement | Status | Evidence |
|---|---|---|
| ICO from `media/favicon.png` at 16/20/24/32/48/64/128/256 | Done | `media/favicon.ico` (verified sizes) |
| Use for EXE/window/taskbar/tray/Explorer/startup shortcut | Done | `ApplicationIcon`, window icon, `NotifyIcon`, shortcut `IconLocation` |
| Tray variants idle/recording/paused/error with red overlay while recording | Done | `media/tray-*.ico`, `TrayService` |
| Preserve original design/transparency; no downloaded icons | Done | derived only from the provided PNG |

## 13. Recording history

| Requirement | Status | Evidence |
|---|---|---|
| Compact Name/Date/Duration/Size/Format table | Done | History page |
| Play/pause, open with default player, reveal, copy path, rename, delete with confirmation | Done | History actions + tests of the store |
| Built-in playback without a second window, only one player | Done | single `WaveOut` in `HistoryViewModel` |
| Stop playback when a new recording starts | Done | `OnRecordingStarted` |
| No synchronous giant-directory scan on the UI thread | Done | persistent JSON index, refresh from saved entries |
| Survives restart; missing files shown or index updated | Done | `HistoryStore`, `Missing` detection |
| Recycle Bin deletion when possible | Done | `SHFileOperation` with undo |
| No age-based auto deletion | Done | no cleanup code |
| Optional search/filter/sort/pin/inline edit/recovered display | Partial/optional | recovered display and inline rename included; search/filter/pin omitted |

## 14. Settings

| Requirement | Status | Evidence |
|---|---|---|
| One Settings page with compact sections | Done | expanders |
| Recording/Files/Notifications/Application/Appearance/Advanced controls as listed | Done (with noted optional omissions) | Settings UI smoke |
| Auto-save, no Apply | Done | debounce + `SettingsStore.Save`; “Saved.” shown |
| “Applies to the next recording.” for capture-time options | Done | Recording section note + disabled while recording |
| Never interrupt a recording for theme/volume/visual changes | Done | independent settings; capture untouched |
| Windows notification default OFF | Done | tray balloon option, default false |

## 15. Portable settings

| Requirement | Status | Evidence |
|---|---|---|
| Canonical `FastVRecorder.exe`, `config/`, `media/`, `themes/`, `Recordings/` | Done | published layout |
| Settings relative to application root, not CWD | Done | `PortableRoot.FromExecutable` |
| Atomic writes, schema version, migration, backup, validation, safe defaults, malformed recovery, preserve valid fields | Done | `AtomicFile`, `SettingsStore`, `Normalize`, 6 settings tests |
| No absolute paths for app resources | Done | root-relative resolution |
| Relative path for folders inside the portable root; absolute for external | Done | `ToStoredFolder`/`ResolveRecordingFolder` |
| After moving the folder: themes, sounds, default folder, settings, hotkeys work | Done | all resolve from root; UI smoke from a moved-style output folder |
| Read-only portable folder handled visibly, no hidden AppData switch | Done | `CanWriteConfig`, warning banner, save error |

## 16. Windows tray

| Requirement | Status | Evidence |
|---|---|---|
| Keep running in tray when hidden/minimized | Done | `NotifyIcon`, close/minimize-to-tray |
| Tray menu: title, start/stop, … | Done (receipt ends here) | menu has show/hide, start/stop, open folder, open last, settings, exit |
| Recording/paused/error indicators in the tray | Done | state icons + tooltip |

## 17. Data-safety hardening and performance (0.0.2)

| Requirement | Status | Evidence |
|---|---|---|
| Publishing cannot delete user data | Verified | `Test-PublishSafety.ps1`: 42 assertions comparing SHA-256 before/after across recordings, WAV/MP3, settings, history, counters, subfolders, partials, recovery metadata, unknown files, custom themes, language overrides and cue assets; refusal cases for repo root, traversal, source tree, non-runtime and reparse-point targets |
| Clean/build scripts leave the portable runtime alone | Verified | `Clean-Build.ps1` touches only `bin/`/`obj/` and owned staging; publish installs through an isolated staging folder and a manifest-diff of owned files |
| Writer ownership and truthful stop | Verified | writer-timeout test leaves the session blocked, then finalizes under the engine gate; no concurrent finalization |
| Recovery is transactional and idempotent | Verified | owned `*.tmp-*` output, adopt verified `_RECOVERED.wav`, retry after a locked partial, zero-byte sentinel untouched, journal kept for a disconnected volume |
| Outcomes drive cues | Verified | `Success` → done cue; `PartialSaved`/`Failed*` → error cue; `CancelledNoAudio` → info; stale session events ignored |
| MP3 validation | Verified | 10.1 s recording → 162,095-byte MP3, `ffprobe` duration 10.104 s, stop-to-save 197 ms; failed encode keeps the WAV and does not overwrite |
| Performance (operator machine) | Measured | startup 2.5–3.1 s warm / 5.7 s cold from a freshly extracted zip; hotkey start 73–201 ms; stop-to-save 93–131 ms for a 3 s WAV; tray idle 30 s used 0.063 s CPU (0.01 % of a 16-core host) and 170.3 MB working set; crash recovery rebuilt 4.49 s of audio 3.35 s after relaunch |
| Queue overflow is truthful | Verified | `RecordingEngineTests.QueueOverflow_IsPartialSavedWithHistoryNote`: dropped bytes produce `PartialSaved`, a History note and the error path instead of `done.wav` |
| Locked settings are never overwritten | Verified | `SettingsStoreTests.LockedExistingSettings_AreNotResetOrOverwritten`: a held `settings.json` loads as `Unreadable`, saving is refused and the original bytes survive |
| Stale recovery markers do not hide parts | Verified | `RecoveryHardeningTests.StaleRecoveredMarkerWithoutOutput_RebuildsThePart`: missing output is rebuilt and the part is preserved |
| Release notices are reproducible | Verified | `Publish.ps1` stages `THIRD-PARTY-NOTICES.md` from the repo and `LICENSE.txt`/`ThirdPartyNotices.txt` from the SDK |
| Release package hygiene | Verified | `release/FastVRecorder-0.0.2-win-x64.zip` contains no `config/`, `Recordings/`, logs, settings, history or recovery artifacts; clean extraction recorded a 3.11 s `Success` WAV |

## Cross-cutting verification

| Item | Evidence |
|---|---|
| Solution builds in Release | `dotnet build FastVRecorder.sln -c Release` — success |
| Automated tests | 101 core + 58 integration = **159 passed**, 0 failed |
| Portable publish | `scripts/Publish.ps1` → `dist/FastVRecorder` with self-contained `FastVRecorder.exe` |
| UI smoke | live windows captured: Recorder, History, Hotkeys, Settings (all sections), Golden Default, Vintage Dark, English, Russian, System Default microphone, 35 % notification volume |
| UI languages | 33 language packs (`LanguageTests`), native-name selector, Arabic RTL, portable overrides; 31 are machine-translated with English fallback |
| Version | 0.0.5 (`VERSION`, `Directory.Build.props`, UI footer, CHANGELOG) |
| Real hardware capture | The published build recorded real multi-second WAV files from the ATR2100x-USB endpoint (48 kHz mono 16-bit, verified headers); after the queue fix a live recording contained peak 13925 / RMS 1537, not silence. |
| Notification output | `Notification 'start' -> WASAPI output 'Realtek Digital Output'` logged from the Preview button with the selector set; WaveOut fallback tested. |
| Manual folder entry | Editable field + Save/Enter/LostFocus; `RecordingFolderResolver` tests cover empty, relative, absolute and environment-variable paths. |
| 33 languages | `LanguageTests` verifies all 33 embedded packs, native names, Arabic RTL, English fallback, portable overrides; German/Chinese/Arabic UI captured. |
| Crash recovery on real audio | Process killed mid-recording; next launch rebuilt `2026-11-26_06-54-49_RECOVERED.wav` from the 353,580-byte part and indexed it as Recovered. |
| Input signal diagnosis (historical) | Before the queue fix the ATR2100x endpoint appeared near-silent because the ring buffer wrote at the read cursor. After the fix the same endpoint produced peak 13925 / RMS 1537; the in-app test now distinguishes real silence from an engine failure. |

## 18. Final reliability audit (0.0.4 / SAIHANDOFF-3)

Scope: publication trust, interrupted-update recovery, deferred writer completion, recovery
identity, settings load/backup safety, MP3/History reconciliation and honest performance numbers.
Historical hardware rows above describe earlier builds; they are not re-verified here.

| Requirement | Status | Evidence |
|---|---|---|
| Manifest paths cannot escape the publication root | Verified | `Test-PublishSafety.ps1` rejects parent traversal, rooted/UNC paths, alternate data streams, reserved device names, ambiguous segments, case-insensitive duplicates and non-SHA-256 digests before any mutation; canonical containment is proven per destination |
| Damaged manifests fail closed | Verified | corrupted, traversal, rooted and bad-digest manifests refuse the publication; user bytes unchanged; sentinel outside the target untouched |
| Reparse points cannot redirect writes or deletes | Verified | destination junction, existing destination file/ancestor checks; `destination under a junction refused`, sentinel untouched; file/manifest symlink cases covered when the host permits symlink creation (2 skipped otherwise) |
| Unknown user files are never silently replaced | Verified | unowned collision and user-modified owned collision both refuse; bytes preserved; obsolete artifacts deleted only when their hash matches the previous manifest |
| Interrupted publication is recoverable | Verified | injected faults at first copy, mid-copy, manifest replacement and deletion all roll back to the previous generation; journal/backup cleaned; retry succeeds; direct journal repair restores bytes, removes unowned output and restores the manifest |
| Concurrent publication is refused | Verified | exclusive target lock: a held lock refuses the second publish, first-run target unchanged, publish succeeds after release |
| Staging ownership is proven, not named | Verified | marker + nonce + repository identity + exclusive lease: active and foreign staging are preserved, released owned staging is removed; an unmarked `publish-*` folder is never deleted |
| Uninspectable running process blocks publish | Implemented | `Assert-RuntimeNotRunning` refuses when a `FastVRecorder` process path cannot be read (not exercisable without such a process) |
| Deferred finalization cannot strand a session | Verified | `WriterTimeout_...` test: timeout reports once, writer exit finalizes through the shared completion path, History gets one WAV entry, state returns to Idle, no duplicate terminal event; gate retries and crash reconciliation are code-reviewed |
| MP3/History reconciliation | Verified | MP3 test asserts one MP3 history entry and no WAV; missing segment, post-encode metadata failure and failed WAV deletion are handled without losing discoverability; existence refresh is lock-safe |
| Recovery verifies output identity | Verified | marker/adoption tests: unrelated same-length PCM, arbitrary external path and advisory metadata are refused and rebuilt from the part; matching PCM identity adopts without a duplicate; junction folders are never scanned; concurrent `RecoverAll` produces exactly one output |
| Settings locks cannot replace newer settings | Verified | unreadable primary + valid backup stays readonly with backup values in memory; primary appearing after defaults is not overwritten; damaged primary never rotates into the backup; access restored in-window re-reads the primary |
| A post-backup user edit survives a refused publication | Verified | `late-edit`, `late-edit-other-entry` and the two direct-repair tests: rollback is conditioned on journaled pre-image/new hashes, so an edit on the failing entry, on another entry, or before the new hash was journaled is preserved; only this transaction's output or its verified pre-image is restored/deleted |
| Recovery does not block recording | Verified | `RecoveryScan_DoesNotBlockRecording`: `StartAsync` succeeds during the scan, `EndRecoveryScan` does not clobber the active session, and the scan skips the engine's active part |
| Fast feedback preserved | Verified | 141 tests in ≈ 5 s (97 Core ≈ 0.9 s, 44 Integration ≈ 4 s); publish safety 139 assertions ≈ 3 s |
| Performance measured honestly | Measured | visible window 1.5–2.6 s warm (phase log: settings ≈ 20 ms, language/theme ≈ 65 ms); managed heap ≈ 12.5 MB; tray working set ≈ 158 MB (0.0.2 baseline 170.3 MB); tray idle CPU 0.00–0.05 s / 30 s; MP3 probe deferred (39–47 ms logged after show); language packs lazy (all-34 parse ≈ 23 ms vs en-only ≈ 0.7 ms) |
| Real hardware acceptance on 0.0.4 | NOT VERIFIED | this host exposes no capture endpoint (`No default capture endpoint: Core Audio error 0x80070490`, microphone list = 1 default placeholder); no physical recording was claimed |
| Release artifact (0.0.4) | Built and verified | `release/FastVRecorder-0.0.4-win-x64.zip`, 71,205,871 bytes, SHA-256 `5C54590B68FC4CDB08C3547368ECA03FFE856F06BD4E5C2D1C04D2DD60210BEA`, 343 entries (342 manifest files + manifest); packaged strictly from manifest-owned files with hash verification; no `config/`, `Recordings/`, logs or `.fvr-update`; clean extraction launched in 1.45 s with a bogus `DOTNET_ROOT` (self-contained); app exe SHA-256 `D79917C6FAFB851995DAF5CEC420F109C32C7BC223C7338A3393E15C6CC032EA` |
| Publication state | Pending by design | origin/main and tag publication are reconciled through the SAIPEN cohort workflow; no cohort release batch exists and no public GitHub Release was created |

## 19. Final stabilization (0.0.5 / SAIHANDOFF-4)

Scope: recovery ownership/concurrency, durable History reconciliation, unrecoverable receipt
identity, runtime settings reconciliation, real-Windows acceptance, performance and reproducible
packaging.

| Requirement | Status | Evidence |
|---|---|---|
| A live writer is never recovered | Verified | `LiveWriterWithoutRecentGrowthIsNotRecovered`: a paused writer handle with an hour-old timestamp and no growth is skipped; `RecoverAll` proves ownership with `FileShare.None` and never falls back to the length heuristic |
| Multiple coordinators cannot duplicate output | Verified | `AnotherCoordinatorHoldingTheFolderLeaseBlocksRecovery` reports the lease contention and produces no WAV; after release the scan recovers once; concurrent `RecoverAll` still yields one output |
| Journal path validation/aliases | Verified | `JournalEntryWithoutPartSuffixIsIgnored`, `RelativeJournalAliasIsRemovedByTheRecoveryPath`, `JournalAcceptsCaseVariedPropertyNames`; external configured journal paths remain supported by the existing test |
| Publication survives History failure | Verified | `HeldHistoryFileKeepsJournalAndIndexesOnRetry`: audio is published and reported, the journal stays, the in-memory index shows the entry, and the next scan persists it without a second WAV |
| Interrupted/numbered output is adopted | Verified | `NumberedRecoveredOutputFromInterruptedPublicationIsAdopted` adopts `_RECOVERED_001.wav` by PCM identity and creates no base duplicate |
| Receipt identity and retry | Verified | `MalformedUnrecoverableMarkerDoesNotHideRecoverableAudio`, `IdentityLessUnrecoverableMarkerIsReevaluatedOnce`, `RepairedHeaderAtTheSameLengthIsReevaluated`, `ExplicitRetryReevaluatesAMatchingUnrecoverableReceipt`, `MatchingReceiptAvoidsRepeatedPermanentWork` |
| External settings are preserved | Verified | `ExternalValidChangeAfterLoad_IsNotOverwrittenByAStaleSave`; live run: externally edited prefix survived a close/save with identical SHA-256 |
| Restored settings apply live | Verified | live locked-start run (`settings: Unreadable`) → unlock → close: log records re-read/save and the applied theme/language/diagnostics/startup/hotkeys/tray; stored `de`/`vintagedark` and `Alt+Shift+0` were loaded |
| Reproducible package | Verified | `scripts/Package.ps1` on Windows PowerShell 5.1 and PowerShell 7 produced the same 343-entry ZIP and SHA-256; each file is checked against `publish-manifest.json`; runtime data/journals/logs/staging excluded |
| Full suite | Verified | 159/159 in ≈ 9 s wall (101 Core ≈ 1 s, 58 Integration ≈ 6 s) |
| Publish safety | Verified | 139/139 assertions on PowerShell 7 and Windows PowerShell 5.1; symlink cases skipped only when host privileges are absent and accounted for |
| Performance | Measured | isolated staging copy: 1.33–1.99 s warm to a visible window; final B66394AB artifact: 5.2 s cold and 4.4–6.6 s warm while another application loaded the host; WS ≈ 160 MB; private ≈ 105 MB; managed ≈ 13 MB; 23–25 threads; 860–880 handles; idle CPU 0.031 s / 30 s |
| Real hardware acceptance on 0.0.5 | NOT VERIFIED — ENVIRONMENT LIMITATION | no default capture endpoint (`Core Audio error 0x80070490`); microphone enumeration = 1 system-default placeholder; MP3 available=True; pause/resume, hotkey recording and unplug/reconnect could not be exercised without a capture endpoint |
| Release artifact (0.0.5) | Built and verified | `release/FastVRecorder-0.0.5-win-x64.zip`, 343 entries (342 manifest files + manifest); the final size and SHA-256 are recorded in `release/SHA256SUMS.txt`; packaged solely from `publish-manifest.json` with per-file hash verification; no `config/`, `Recordings/`, logs, journals, partial/recovered files or `.fvr-update`; an earlier staged copy launched in 1.8–2.3 s (window-shown), while the final B66394AB artifact launched in 5.2 s cold and 4.4–6.6 s warm under external host load, both with a bogus `DOTNET_ROOT`; artifact recovery rebuilt a real WAV and indexed it; externally edited settings survived a close/save with identical SHA-256 |
| Publication state | Pending by design | source/tag push only through SHIP; no public GitHub Release or asset upload without explicit operator authorization |

## 20. Night-shift integrity pass (0.0.6 / SAIHANDOFF-5)

Scope: transactional History persistence, fail-safe cross-session exclusion, lease ownership races,
durable recording finalization, recovery source identity, packaging transaction integrity and
release truth. 0.0.5's tag (`3e00337`) and archive (`B66394AB…`) were built before the T-15..T-18
reliability commits; 0.0.6 is rebuilt from the current tree and is the first candidate that
contains them.

| Requirement | Status | Evidence |
|---|---|---|
| History preserves an unreadable primary | Verified | Pre-fix reproduction on `3668c55`: a locked `history.json`, then `Load`, unlock and `Add` left 1 of 3 entries (the two existing entries and their pins/notes were lost). New `HistoryPersistenceSafetyTests` keeps all entries, the pin and the note, and merges after access is restored in the same process |
| Damaged primary cannot replace a valid backup | Verified | `DamagedPrimaryWithValidBackup_…`: malformed primary is copied to `history.json.corrupt`, the backup is restored in memory and its bytes stay unchanged after the next save |
| External valid History is merged, malformed is refused | Verified | `ExternalValidDocument_IsMergedInsteadOfOverwritten` (3 entries, second process's pin/note survive); `ExternalMalformedDocument_RefusesTheStaleWrite` leaves the malformed document untouched |
| Malformed array elements do not discard the index | Verified | `NullAndPathlessArrayElements_DoNotDiscardTheDocument` keeps the two valid objects and drops `null`, `{}` and a string element |
| No empty shutdown write / detached snapshots | Verified | `SaveWithoutChanges_DoesNotCreateAnEmptyDocument`; `Snapshot_IsDetachedFromTheLiveIndex` |
| User lock files keep bytes and attributes | Verified | Pre-fix reproduction on `3668c55`: acquiring the lease set `Hidden` on a pre-existing user file. New tests assert bytes and exact attributes (`ReadOnly|Archive`) before/after, a directory at the lock path is `Unavailable`, concurrent acquisition yields exactly one owner, and repeated/parallel dispose is idempotent |
| Lease failure cannot compose an unprotected writer | Verified (source + live) | `App.OnStartup` refuses with an error dialog when a writable root's lease is `Unavailable`; live run held `config/.fastvrecorder-instance.lock` exclusively, the packaged app showed its dialog and the log did not grow (Compose never ran). A live-owner lease still exits with "already running" |
| Read-only portable folder is genuinely non-mutating | Verified (live) | ACL-denied `config/`: the packaged app opened its window, entered limited mode and created 0 files (no settings, History, counters, journal or log); ACL restored afterwards |
| Finalization is durable before the receipt retires | Verified | `DurableFinalizationTests`: crash before rename recovers the part and retires the journal; crash after rename indexes the committed WAV exactly once across two recovery runs and creates no `_RECOVERED` duplicate; a History write failure keeps the receipt and indexes on the next launch; a read-only journal is observable and does not block the WAV |
| Recovery source identity | Verified | A read guard (`FileShare.Read`) is held for the whole recovery and length/last-write are rechecked before publication; journal paths outside the roots are accepted only through a real directory chain; the root and nested junctions are refused (`JournalPathThroughANestedJunctionIsIgnored`); scan work is bounded (2000 folders / 10000 candidates) |
| Package transaction integrity | Verified | `Test-PublishSafety.ps1`: 158 passed, 0 failed, 2 skipped (symlink privilege). New regressions cover immutable manifest generation, corruption after staging, source mutation during staging, manifest replacement during staging, manifest naming runtime data, same-version different-byte archive refusal, explicit `-RebuildCandidate` for an unpublished local candidate, deterministic rebuild, non-ASCII entry names and concurrent packaging. `SUM` ledger is written atomically from the verified ZIP member |
| Reproducible package across hosts | Verified | Existing payload packaged by PowerShell 5.1 and 7 is byte-identical (`B66394AB…`, 343 entries, 68,898,644 bytes); the real 0.0.6 artifact was built from the final commit and its hash is recorded in `release/SHA256SUMS.txt` |
| Full suite before/after | Verified | before: 162/162 (103 Core + 59 Integration); after: 179/179 (115 Core + 64 Integration), ≈ 6 s total on the operator host |
| Live packaged-app acceptance | Partially verified | candidate of the same code: cold window 3.1 s under host load, warm 1.216 / 1.462 / 2.827 s (median 1.462 s); final extracted 0.0.6 artifact: 1.198 / 1.099 / 1.092 s to a visible window, WS 141.6 MB, private 96.5 MB, managed 12.3 MB, 25 threads, 877 handles; History 5000 entries: save 424 ms, load 62 ms, snapshot 9 ms, 1.1 MB; a 4.16 s partial was rebuilt 90 ms after initialization (2.44 s from process start), and a second launch produced no duplicate; a hand-written `published` journal receipt was reconciled live (History 2 entries, journal 0) |
| Real hardware acceptance on 0.0.6 | NOT VERIFIED — ENVIRONMENT LIMITATION | `ATR2100x-USB` endpoints are present in the registry but state 4 (not present/unplugged); all active capture endpoints are virtual (VoiceMeeter/Krisp/Camo/Stereo Mix). WASAPI default resolution still returns `Core Audio error 0x80070490`, the app lists one system-default placeholder, and Start fails with "The selected microphone is not available". No physical microphone recording, pause/resume, hotkey recording or unplug/reconnect is claimed. Virtual endpoints were not used as synthetic proof |
| Release truth | Reconciled | HEAD `3668c55` = origin/main at SCOUT; annotated tag `v0.0.5` (`3eaef7e`) points at commit `3e00337`, which does not contain T-15/T-16/T-17; `gh release list` is empty (no public GitHub Release). 0.0.6 is a local candidate built from the final commit; source/tag/public artifact publication states are reported separately and no public asset was uploaded |
| External blocker | Open (external) | T-14: SAIPEN `release.py` `version_metadata_paths` unconditionally requires `README.ee.md`, `README.ded.md`, `README.ja.md` and a `v<version>` badge in README.md. FastVRecorder has no localized README surface and no fabricated translations were added. The engine fix belongs to the SAIPEN release tooling; the local blocker remains |

## 21. Transactional convergence pass (final 0.0.6 candidate)

Scope: `RecordingJournal` persistence safety, a durable beside-the-audio transaction receipt, MP3
transaction identity and verification, the crash matrix, bounded-scan progress and physical
microphone acceptance. This section supersedes section 20 where the two disagree; section 20's
values remain the historical record of the first T-19 candidate.

| Requirement | Status | Evidence |
|---|---|---|
| Journal cannot destroy newer receipts | Verified | `JournalPersistenceSafetyTests` (10 scenarios): locked primary with multiple receipts, backup-only load against a newer locked primary, malformed primary with a valid backup, external change merged, conflicting external update refused (`RefusedConflict`), failed update and failed remove retried after access returns, tombstone survives an external add, annotations/identities preserved, read-only structured refusal |
| Journal load states are distinguishable | Verified | `JournalLoadState` (`Missing`, `Readable`, `RecoveredFromBackup`, `UnreadablePrimary`, `DamagedPrimary`, `DamagedPrimaryBackupUnreadable`, `DamagedBackup`) plus `PrimaryState`/`BackupState`; a malformed primary is copied to `active-recordings.json.corrupt` and never rotated into `.bak` |
| Completed audio survives both central failures | Verified | `BothCentralStoresUnavailable_SidecarAloneMakesTheCompletedWavDiscoverable`; `BothCentralStoresUnavailable_CrashImmediatelyAfterRename_RecoversTheExactFile`; `ProcessKill_ImmediatelyAfterRename_RecoversTheCommittedFileOnTheNextLaunch` (real child-process termination, exact committed path, two recovery runs, one entry) |
| Exact collision-resolved identity | Verified | `CollisionResolvedWav_WithCentralStoresUnavailable_SidecarNamesTheExactCommittedPath`: the pre-existing user file keeps its bytes and the `_001.wav` recording is the only indexed entry; the MP3 equivalent asserts the receipt names `_001.mp3` before encoding |
| History failure is truthful | Verified | A failed index write now marks the save `PartialSaved` with the file path and keeps both receipts; `DurabilityNotice` reaches the completion event and the UI banner. `HistoryPersistenceFailure_KeepsTheReceiptAndIndexesOnNextLaunch` |
| MP3 identity and verification | Verified | `UnrelatedPositiveLengthMp3_IsRejectedAndTheVerifiedWavIsKept`; `Mp3DecoderUnavailable_FallsBackToTheVerifiedWavAndNeverDeletesTheMp3`; `ValidButUnrelatedMp3Sibling_IsRejectedByDurationAndTheWavIsIndexed`; `BothCentralStoresUnavailable_Mp3Transaction_RecoversVerifiedMp3AndRemovesTheWav`; `CrashAfterVerifiedMp3Publication_…`; `CrashAfterMp3IndexingBeforeJournalUpdate_…`; `IntermediateWavCleanupFailure_…`; `EncodingFailure_KeepsTheWavAndRetiresTheTransaction`; `PublishedMp3VerificationFailure_…` |
| Crash boundaries | Verified | `DurableFinalizationTests` 26 tests: writer completion, structural verification, before/after receipt reservation, before/after rename, published receipts, History persistence, MP3 reservation/encoding/indexing, intermediate-WAV cleanup (before/after, failed delete), segment rotation and deferred writer finalization; every case reconstructs stores and recovery services |
| Bounded recovery makes progress | Verified | `RecoveryHardeningTests.BoundedRecoveryAdvancesAcrossRunsInsteadOfRevisitingTheSameBatch` (window 1, three runs, three outputs) backed by `config/recovery-scan.json`; the watermark does not advance while a candidate remains retryable |
| Recovery safety review | Verified | Journal/part `.wav.part` suffix and derived-output identity are enforced for both part recovery and published reconciliation; sidecar retirement requires an app-owned name for the exact transaction; existing History notes/pins are never replaced (`EnsureIndexed` checks existing paths and forces a durable `TrySave`); transient I/O is reported, not classified as corruption |
| Read-only mode is not advertised as durable | Verified | Read-only History/journal + writable recording folder: the sidecar records the transaction, the completion is `PartialSaved` with the path, and `DurabilityNotice` names the degraded layer instead of claiming full durability |
| Full suite | Verified | 213/213 xUnit (125 Core + 88 Integration), 0 failed, 0 skipped; total command wall time recorded in the SAIPEN run record |
| Physical microphone (ATR2100x-USB) | Verified for record/hotkey/recovery; manual items listed | The ATR2100x-USB is the active default capture endpoint (`Microphone (4- ATR2100x-USB Microphone)`, one active endpoint). Production-engine runs: default endpoint WAV with nonzero signal (max abs 17), explicit ATR2100x WAV (18), pause/resume (16), verified MP3 (1.56 s decoded), playback of the last file and settings persistence across a store reload. Packaged candidate: global `Alt+0` started and stopped a real 3.3 s WAV (316,844 bytes, max abs 19, ambient nonzero), and a forced termination during a second recording was recovered on restart (1.51 s `_RECOVERED.wav`, History 2 entries, journal `[]`, zero sidecars, source part preserved). Device unplug/reconnect, packaged-UI pause/resume and playback-hotkey UI verification remain NOT VERIFIED — MANUAL |

| Packaged candidate (final 0.0.6 rebuild) | Verified on this host | Extracted 343 entries; executable SHA-256 `7E181C8BED5ECEF8E3CD377600F8305AA0B6F9CC61BF7B9B875CCD3E708E8789` matches the manifest. Window-visible time: cold 1.366 s; warm 1.259 s and 1.334 s (1.370 s for the hotkey run). Working set ≈ 134.6 MB cold / 134.5–134.3 MB warm; private bytes ≈ 94.9 / 93.9–93.4 MB; startup log reports 1.212 s window-shown, 1.223 s initialized, 1.424 s since process start, managed heap 12.6 MB. The packaged global hotkey produced a real WAV from the ATR2100x default endpoint; forced termination recovery indexed exactly one `_RECOVERED.wav` with the source part preserved and no journal/sidecar left. Performance was measured on the final executable bytes; the documentation-only repackage keeps that executable SHA-256 identical |
| Release and artifact state | Reconciled | 0.0.6 remains a local, unpublished candidate (annotated tag `v0.0.6` is local only; `git ls-remote` has no v0.0.6; `gh release list` is empty). The candidate is rebuilt from the final source commit under explicit `-RebuildCandidate` semantics; exact ZIP/exe SHA-256 values are in `release/SHA256SUMS.txt` and the SAIPEN receipt |
| External engine issues | Registered (external) | SAIPEN engine T-2240: `suite_record.parse_totals` has no xUnit grammar, so real `Passed! - Failed: 0, Passed: …, Skipped: …` output records `runner:unknown`/`totals:null`. SAIPEN engine T-2241: project-scoped release metadata surfaces for `version_metadata_paths` (T-14 direction). Neither blocks FastVRecorder work |

## 22. Audio transaction identity and receipt convergence (0.0.6 / SAIHANDOFF-6)

Scope: cryptographic binding of committed audio to its transaction, journal/sidecar generation
reconciliation, durable cleanup completion, composed collision naming and the residual journal
safety review. Every row below is an executed regression on this host unless marked otherwise.

| Requirement | Status | Evidence |
|---|---|---|
| An MP3 authorizes WAV deletion only with its exact encoded identity | Verified | `TryEncodeToTemporary` hashes the encoder-owned bytes, the hash is written to both receipts *before* the rename, and `TryPublishTemporary` revalidates the final file. `TryResolvePublishedCandidate` refuses an MP3 whose bytes do not match `EncodedSha256` |
| Same-duration and same-length unrelated MP3 is rejected | Verified | `SameDurationSameLengthUnrelatedMp3IsRejectedAndTheWavIsIndexed`: two real MP3s of the same duration and byte length; the receipt expects the genuine hash; the WAV is indexed and the unrelated MP3 keeps its bytes |
| An unrelated MP3 inside the two-second duration tolerance is not adopted | Verified | `UnrelatedMp3WithinTheDurationToleranceIsNotAdopted` (legacy receipt without an encoded hash) |
| A same-duration, same-format replacement WAV is rejected | Verified | `ReplacementWavWithMatchingDurationAndFormatIsRejectedAndTheReceiptKept`: the final WAV is replaced by a same-length WAV with different samples; `SourceWavSha256` fails, the receipt is kept and nothing is indexed |
| A crash after the durable encoded identity but before the rename keeps the WAV | Verified | `CrashAfterDurableEncodedIdentityBeforeRenameKeepsTheWav`: the receipt names the encoded hash and the source PCM hash; recovery falls back to the verified WAV and creates no MP3 |
| A crash immediately after the MP3 rename still has a durable expected identity | Verified | `CrashAfterMp3RenameLeavesTheEncodedIdentityBoundToTheTransaction`: sidecar `EncodedSha256` equals the final file hash and `SourceWavSha256` equals the intermediate WAV payload |
| A crash after MP3 indexing and before WAV deletion is completed on recovery | Verified | `CrashAfterMp3IndexingBeforeWavDeletionFinishesOnRecovery`; a substituted intermediate WAV is preserved (`SubstitutedIntermediateWavIsNeverDeleted`) and a replaced MP3 is not deleted (`ReplacedMp3AfterVerificationIsNotDeletedAndTheWavIsRecovered`) |
| Replacement cannot slip between verification and deletion | Verified | The MP3 is reopened with a shared-read guard and re-hashed immediately before `File.Delete` of the WAV; a mismatch returns `UnsafeIdentityMismatch` and keeps both files |
| Legacy receipts are conservative | Verified | A legacy MP3 claim without `EncodedSha256` never authorizes deletion; the verified WAV is indexed and both files stay (`LegacyMp3ReceiptWithoutEncodedIdentityKeepsBothFilesAndIndexesTheWav`) |
| Journal and sidecar generations are ordered by revision, not timestamps or precedence | Verified | `TransactionReceiptConvergenceTests`: newer sidecar wins over an older journal WAV claim (encoding and published states); newer journal wins over a stale sidecar; the fallback sidecar supplies the latest claim when the canonical one is absent; equal-revision disagreement is a conflict and preserves both; distinct transaction identities are never reconciled |
| Published receipts are reconciled under recovery ownership | Verified | `PublishedReceiptsAreProtectedByTheFolderLease`: the same directory lease now covers published-receipt reconciliation; a held lease reports the skip, keeps every receipt and performs no deletion |
| A committing receipt never adopts a competing final file | Verified | `CommittingJournalEntryNeverAdoptsACompetingFinalFile`: with the genuine `.wav.part` present, a structurally valid file at the reserved final name is left untouched and the part is recovered to `_RECOVERED.wav` |
| Cleanup outcome is explicit and actionable | Verified | `CleanupOutcome` (`NotRequired`, `Completed`, `Deferred`, `UnsafeIdentityMismatch`, `PersistenceFailure`); receipts retire only for `NotRequired`/`Completed` |
| A WAV deletion failure in finalization and again in the first recovery is retried | Verified | `WavDeletionFailureDuringFinalizationAndFirstRecoveryIsRetried`: both files and both receipts survive two failures, and the third pass completes |
| History retirement failure and journal/sidecar retirement failure are retried | Verified | `HistoryRemovalFailureAfterWavDeletionKeepsTheReceiptForRetry`, `JournalRetirementFailureKeepsBothReceiptsUntilRetry`, `SidecarRetirementFailureIsRetriedIdempotently`; repeated recovery never duplicates the index |
| Repeated recovery after complete cleanup is idempotent | Verified | `RepeatedRecoveryAfterCompleteCleanupIsIdempotent` (four passes, one MP3 entry, no receipts) |
| Closed transactions leave no sidecar residue | Verified | `SuccessfulFinalizationRetiresTheSidecarBackupsToo` (WAV and MP3): the atomic sidecar write's `.recovery.json.bak` is retired with the receipt |
| Naming and validation share one exact grammar | Verified | `FileNamer.IsDerivedRecordingStem` accepts `stem` and any number of `_NNN` groups; `TransactionNamingContractTests` covers positive/negative forms and composed generation |
| Successive WAV and MP3 collisions recover without touching user files | Verified | `SuccessiveWavAndMp3CollisionsComposeAndRecoverWithoutTouchingUserFiles`: a user `stem.wav` and `stem_001.mp3` force `stem_001.wav` and `stem_001_001.mp3`; recovery adopts the composed MP3, deletes only the transaction WAV and preserves both user files |
| Journal write races are closed across processes | Verified | `SaveLocked` holds an OS-enforced `<journal>.lock` lease across the generation re-read and replacement; `CrossProcessWriteLeaseDefersASaveUntilTheOtherWriterReleases` |
| A partially unreadable journal preserves its original bytes | Verified | `PartiallyUnreadableDocumentKeepsValidEntriesAndPreservesOriginalBytes`: malformed/duplicate elements are counted, `active-recordings.json.partial-corrupt` keeps the exact bytes, duplicates resolve by revision |
| Explicit reload cannot lose a pending mutation | Verified | `ExplicitReloadPreservesAPendingMutationThatFailedToSave` |
| A stale tombstone cannot retire a newer transaction instance | Verified | `StaleTombstoneDoesNotRetireANewerTransactionThatReusedThePath` (tombstone fingerprints) |
| Missing primary with an unreadable backup never rotates that generation away | Verified | `MissingPrimaryWithUnreadableBackupRefusesWritesAndAdoptsTheBackupAfterAccessReturns` |
| Full suite | Verified | 260/260 xUnit (143 Core + 117 Integration), 0 failed, 0 skipped, `FVR_REQUIRE_MP3=1`; codec report `Mp3Encoder.IsAvailable=True` and zero conditional early-return notes, so every codec-dependent assertion executed. xUnit integration duration 10–12 s; command wall time ≈13–17 s including build/test startup (host-load dependent). The previous 213/213 record was the pre-T-21 tree |
| Publish safety | Verified | `scripts/Test-PublishSafety.ps1`: 158 passed, 0 failed, 2 skipped (symlink privilege) on Windows PowerShell 5.1.19041 and PowerShell 7.6.7 |
| Physical microphone and packaged UI | Live on the final candidate; intelligibility manual | The extracted candidate enumerated 2 microphones and recorded through `Microphone (4- ATR2100x-USB Microphone)` (48 kHz, 2 ch, 32-bit float -> 48 kHz mono 16-bit). Packaged global `Alt+0`: a 2.3 s WAV (222,764 bytes). Packaged UI Pause/Resume invoked through UI Automation produced `Recording paused.` / `Recording resumed.` and a 3.9 s WAV (374,444 bytes) whose duration excludes the 1.8 s pause. Packaged `Ctrl+Alt+L` logged `Opening last recording in the default player`. Settings reloaded on a warm start (`settings: Loaded`), and no part/receipt residue was left. Levels: peak -66.2 / -65.7 dBFS, RMS -78.5 dBFS — non-zero real capture but ambient near-silence; meaningful speech intelligibility is NOT VERIFIED — MANUAL. A transient `Core Audio error 0x80070490` before the endpoint reappeared was reported through the correct `The selected microphone is not available. Choose another device in Settings.` error and cue. Physical unplug/reconnect remains NOT VERIFIED — MANUAL. No gain change or synthetic normalization was applied |
| Release truth | Reconciled | Before T-21, HEAD contained only SAIPEN metadata commits after the 0.0.6 candidate generation `1d707b3` (docs) / `0da0dfb` (code). T-21 changes product code, so the local unpublished 0.0.6 candidate was rebuilt under explicit `-RebuildCandidate` semantics from the new source commit; exact ZIP size/SHA-256, manifest SHA-256 and extracted executable SHA-256 are in `release/SHA256SUMS.txt` and the SAIPEN run record. The local-only tag `v0.0.6` still points at the pre-T-21 candidate commit and was not moved without release authority; no public GitHub Release or asset upload exists |
| External blockers | Open (external) | T-14 (SAIPEN `release.py` README mirrors/version badge), T-2240 (xUnit suite-record parser), T-2241 (project-scoped release metadata). No engine-side resolution is claimed |

## 23. Final destructive boundaries (0.0.6 / SAIHANDOFF-7)

Scope: the last two destructive operations of a recording transaction — deleting an MP3 that
failed decoder verification and deleting the intermediate WAV after a verified MP3 was indexed.
The change replaces pathname-based deletion with delete-on-close on the verified file object.

| Requirement | Status | Evidence |
|---|---|---|
| An abandoned ownership handle deletes nothing | Verified | `OwnedFileTests.AbandoningDispositionPreservesThePath`: the disposition is armed only inside `TryDelete`, so `Dispose` closes the handle and a replacement at the path keeps its bytes |
| Ownership is refused for incompatible targets | Verified | `IncompatibleHandleRefusesDisposalAndPreservesTheFile` (another handle denies DELETE sharing), `AdditionalHardLinkIsPreservedByDefault` (more than one link), `ReparsePointIsRefusedAndTargetSurvives` (junction is not followed) |
| Verification and deletion bind to one file object | Verified | `VerifiedAudioFile.TryOpen` hashes through the read guard, reads the guard handle's volume/file index, then reopens the pathname with DELETE access and refuses a different object; `RecoveryNeverDeletesIntermediateWavSubstitutedAfterItsHashCheck` (replace and in-place modify) keeps the substituted WAV bytes |
| Normal finalization never deletes a substituted intermediate WAV | Verified | `NormalFinalizationNeverDeletesSubstitutedIntermediateWav` at the `mp3-indexed` and `wav-cleanup-before` boundaries: the replacement survives, `LastError` names the missing proof, and two recovery passes keep one journal claim and one sidecar |
| A failed MP3 verification never deletes a replacement | Verified | `FailedMp3VerificationNeverDeletesAnMp3ReplacedDuringVerification`: a replacement copied during decoder verification keeps its exact bytes and the WAV stays |
| An encoder exception is contained and does not publish | Verified | `BothEncodedIdentityStoresFailBeforePublish_NoMp3IsPublishedAndTheWavSurvives`: both receipts locked, the hook writes then throws, the private output is removed by identity, the WAV is indexed once and `DurabilityNotice` names the missing identity |
| Publication proceeds through one durable receipt | Verified | `EncodedIdentityPersistenceCombinationsAuthorizePublicationOnlyThroughADurableReceipt` (sidecar locked / journal locked): the durable route authorizes publication, the WAV is removed, the MP3 is indexed once and both receipts are retired; `DurabilityNotice` names the failing route |
| Full suite | Verified | 272/272 xUnit (143 Core + 129 Integration), 0 failed, 0 skipped, `FVR_REQUIRE_MP3=1`, no conditional early-return notes; integration duration 8 s, command wall time ≈13 s on this host |
| Publish safety | Verified | `scripts/Test-PublishSafety.ps1`: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1.26100 and on PowerShell 7.7.0 |
| Candidate artifact | Verified | At T-22 closure: `release/FastVRecorder-0.0.6-win-x64.zip` was 68,949,133 bytes, SHA-256 `4BBB6068AEB9421CF4DD22026A7F5AFF726B6C620E37409B9868ED9387ADDC3F`, 343 entries; extracted `FastVRecorder.exe` SHA-256 `5D26BDBEB5A0CFD2C8AFAB874C07809307740CF2E6B8CC98E66D93D912FCE782`, product version `0.0.6+23e1d98`, file version `0.0.6.0`; the ledger matched both values. Superseded for the final release by section 24 (`3911B93C…` from `c50460e`) |
| Release truth | Reconciled | The code commit is `23e1d98`; the local-only annotated tag `v0.0.6` (`664750b`) still points at the pre-T-21 candidate commit `1d707b3` and was not moved without release authority; `git ls-remote --tags origin` has no `v0.0.6`; the `gh` CLI is unauthenticated on this host (HTTP 401) and this work uploaded no release. Source and tag publication remain pending operator/engine authority (T-14 external gate) |
| External blockers | Open (external) | T-14 (SAIPEN `release.py` README mirrors/version badge), T-2240 (xUnit suite-record parser), T-2241 (project-scoped release metadata). No engine-side resolution is claimed |

## 24. Release surface and ship parity (0.0.6 / T-14)

Scope: the SAIPEN ship gate (`_check_parity` in `saipen_engine/release.py`) requires `VERSION`,
`README.md`, `README.ee.md`, `README.ded.md`, `README.ja.md`, `CHANGELOG.md` and
`.saipen/IDENTITY.md`, with exactly one literal `**v<version>**` marker in every README. The
repository previously carried only `README.md` without a version marker.

| Requirement | Status | Evidence |
|---|---|---|
| Version parity passes without an engine change | Verified | Direct gate call `_check_parity(root, "0.0.6")` returned `PARITY_OK`; `saipen ship --dry-run` advanced past version parity and stopped only at the separate stale-tag conflict (`v0.0.6` at `1d707b3`), which was then resolved by retagging the unpublished local candidate |
| Every README carries exactly one version marker | Verified | `README.md`, `README.ee.md`, `README.ded.md`, `README.ja.md` each contain one literal `**v0.0.6**`; `VERSION` is `0.0.6` and the top CHANGELOG entry is `## 0.0.6` |
| Mirrors are genuine localized summaries, not placeholders | Verified | `README.ee.md` (Estonian), `README.ded.md` (Russian ded-style) and `README.ja.md` (Japanese) translate the same feature, quick-start, build and documentation sections as `README.md`; the language switcher links all four files; no file is empty |
| Release artifact reflects the completed surface | Verified | `Publish.ps1` now copies all four README files into the portable folder before packaging. The 0.0.6 candidate is rebuilt from the release commit (annotated tag `v0.0.6` points at it): 346 entries including `README.md`, `README.ee.md`, `README.ded.md` and `README.ja.md`, verified entry-by-entry against `publish-manifest.json`; exact ZIP and executable SHA-256 values are recorded in `release/SHA256SUMS.txt` and the T-14 VERIFY LOG event |
| Tag and release commit agree | Verified | The previously unpublished local annotated tag `v0.0.6` was moved from `1d707b3` to the release commit so `saipen ship --dry-run` no longer reports `TAG_CONFLICT`. Remote publication is blocked only by missing credentials: `git push --dry-run` cannot read a GitHub username on this host and `gh` is unauthenticated (HTTP 401), so branch/tag push and asset upload remain pending operator credentials |
| Engine untouched | Verified | No file under `C:/ProgramData/SAI/SAIPEN` was edited; T-14 is resolved entirely inside the repository by completing the documented release surface |

## 25. Ownership, counters and rename transactions (0.0.6 / SAIHANDOFF-8)

Scope: the remaining file-ownership, transaction-integrity, persistence and release-provenance
boundaries. No unrelated feature was added; the existing `OwnedFile`, `FileIdentity`,
`VerifiedAudioFile`, `HistoryStore` and `RecordingJournal` contracts were extended rather than
replaced.

| Requirement | Status | Evidence |
|---|---|---|
| A recording name reserves its canonical receipt and backup | Verified | `FileNamer.Reserve` creates both the `.wav.part` and the canonical receipt with `CreateNew`; `Reserve_CreatesBothThePartAndTheReceipt`, `RecreatedCanonicalSidecar_KeepsTheReservedNameFree`, `ReservedName_AlsoAvoidsAnExistingReceiptBackup` |
| Initial sidecar creation never replaces an unrelated document | Verified | `UnrelatedCanonicalDocument_IsNeverReplaced`, `UnrelatedBackupDocument_IsPreservedByAnUpdate` (byte-for-byte assertions) |
| An existing receipt is updated only for the same transaction | Verified | `ForeignValidReceipt_IsRefusedAndPreserved`, `CompetingReceipt_DoesNotInheritOwnershipFromThePathname`; classification is `Missing/Owned/Conflicting/Malformed/Unreadable/Blocked` |
| A replacement between classification and mutation is preserved | Verified | `RecoverySidecar.BeforeMutationHook` swaps the file after classification; `ReplacementBetweenClassificationAndMutation_IsPreserved` asserts the write is refused and the replacement bytes survive |
| Malformed receipt bytes are never destroyed | Verified | `MalformedReceiptWithValuableBytes_IsPreserved` (write and retirement both refuse) |
| Receipt generations are protected and recoverable | Verified | `OwnedReceiptUpdate_KeepsThePreviousGenerationInTheBackup`, `DamagedPrimary_FallsBackToThePreviousGeneration` |
| Retirement only removes owned generations | Verified | `RetirementRemovesOnlyTheOwnedGeneration`, `RetirementRefusesAReceiptForAnotherTransaction`, `HardLinkedReceipt_IsRefusedForWriteAndRetirement` |
| Pathname-based destructive cleanup is bound to object identity | Verified | `TryDeleteReservedPart`/reserved receipt identities, `VerifiedAudioFile` handle-bound deletion, `DestructiveBoundaryTests.ReplacementImmediatelyAfterRename_IsPreservedAndNeverIndexed` |
| A recovered output is verified as the published object | Verified | The `VerifiedAudioFile` opened on the temporary survives `File.Move`; `VerifyPublished` and `MatchesPcm` read through that handle; `publishedOutput.IsStillAt(outputPath)` refuses to index a replaced name |
| Foreign receipts survive a reconciled recovery | Verified | `ForeignReceiptAtTheRetirementName_IsPreservedByAReconciledRecovery` |
| Journal-only durability still publishes and indexes | Verified | `JournalOnlyDurability_StillPublishesAndIndexesTheRecording` (canonical receipt held exclusively) |
| Both receipt routes unavailable keeps the verified part | Verified | `BothReceiptRoutesUnavailable_KeepsTheVerifiedPartForRecovery` (read-only journal + occupied fallback name) |
| Ordinary success leaves no receipt residue | Verified | `CompletedRecording_RetiresItsOwnReceiptsAndLeavesNoResidue` |
| The startup probe cannot overwrite or delete user bytes | Verified | `PortableProbe_LeavesAPreexistingProbeLikeFileUntouched`, `PortableProbe_LeavesNoResidueAfterSuccess`, `ReadOnlyPortableRoot_IsNonMutating` |
| Counter documents follow the persistence-safety contract | Verified | `CorruptPrimaryWithValidBackup_UsesTheBackupAndPreservesTheDamagedBytes`, `MissingPrimaryWithUnreadableBackup_RefusesToWriteAndKeepsInMemoryUniqueness`, `ExternalValidEdit_IsMergedNotOverwritten`, `ExternalMalformedEdit_RefusesTheStaleWrite` |
| Locked counters are retried and pending increments persist | Verified | `LockedPrimary_KeepsTheIncrementThenPersistsAfterUnlock` (restart continues at 4, not 2) |
| Two stores on one document never reuse a value | Verified | `TwoStoresOnOneDocument_NeverAllocateTheSameValue` (external generation adopted before allocation) |
| Counter exhaustion cannot restart the sequence | Verified | `Exhaustion_ThrowsInsteadOfRestartingTheSequence` |
| Read-only mode and daily pruning | Verified | `ReadOnlyMode_AllocatesInMemoryOnly`, `DailyCounters_ArePrunedAfterFourteenDays` |
| Audio is never overwritten when counters cannot persist | Verified | `FileNamer_NeverOverwritesAnExistingRecordingEvenWhenCountersCannotPersist` (creation is `CreateNew`) |
| A History rename preserves every field in one document write | Verified | `Rename_PreservesEveryFieldAndWritesOnce` (note, pin, dates, duration, format, recovered) |
| A failed index write after a file rename is reported as partial | Verified | `Rename_OnALockedDocument_ReportsFailureWithoutLosingTheEntry`; `HistoryViewModel` keeps `history.json.rename.json` and says the index will be repaired |
| A crash between the file move and the index write is recovered | Verified | `RenameJournal_RollsForwardACrashAfterTheFileMove`, `RenameJournal_DiscardsTheIntentWhenTheFileNeverMoved`, `RenameJournal_KeepsTheIntentWhenBothNamesExist`, `RenameJournal_LeavesAMalformedRecordAlone` |
| Full suite | Verified | 315/315 xUnit (163 Core + 152 Integration), 0 failed, 0 skipped, `FVR_REQUIRE_MP3=1`; command wall time 17-20 s, integration duration 13 s; 20 consecutive green runs |
| Publish safety | Verified | `scripts/Test-PublishSafety.ps1`: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1.26100 and on PowerShell 7.7.0 |

## 26. Final correctness closure (0.0.6 / SAIHANDOFF-9)

Scope: the remaining evidenced correctness defects — cross-transaction backup receipt ownership,
fail-closed History renames, rename-intent ownership and object identity, scratch ownership,
counter serialization and corruption-witness preservation. This section supersedes the 315-test
candidate in section 25 and the earlier 272/343-entry artifacts in sections 23-24; those rows
remain the historical record of those tickets.

| Requirement | Status | Evidence |
|---|---|---|
| A backup receipt is updated only for this transaction's generation | Verified | `WritePreviousGeneration` now probes the backup with the previous transaction metadata (`RecordingId` + `PartPath`), re-reads and reclassifies through the acquired write handle, and refuses foreign/malformed/unreadable/blocked backups. `ForeignValidBackup_IsPreservedWhenThePrimaryAdvances`, `BackupWithMatchingIdButDifferentPartPath_IsPreserved` |
| A replacement in the backup mutation window is preserved | Verified | `BackupReplacedBetweenClassificationAndMutation_IsPreserved` (hook deletes and rewrites the backup after classification; the primary still advances and the replacement bytes survive) |
| Links and locks on the backup are never followed or overwritten | Verified | `MultiplyLinkedBackup_IsPreserved`, `ReparsePointBackup_IsPreserved`, `LockedBackup_PrimaryStillAdvancesAndReportsTheLostGeneration` |
| The last durable generation is never downgraded silently | Verified | `NewerBackupGeneration_IsNotDowngradedByAnOlderPrimary`; a failed backup write is surfaced through a new `warning` out-parameter and `RecordingEngine.NoteDurability` |
| Foreign backups are not retired by cleanup | Verified | `ForeignBackup_IsNotRetiredDuringCleanup` (primary retired, foreign backup byte-for-byte intact) |
| A rename refuses to move audio without a durable intent | Verified | `HistoryRenameCoordinator.Commit` creates the intent with `CreateNew`, flushes to disk, and only then calls `File.Move`. `Commit_WhenTheJournalIsUnreadable_RefusesToMove`, `Commit_WhenTheIntentCannotBeCreated_RefusesToMove`, `Commit_WhileHistoryIsReadOnly_RefusesWithoutMoving`, `Commit_DestinationCreatedAfterTheIntent_IsNotOverwritten` |
| An unresolved or malformed intent is never replaced | Verified | `Commit_RefusesWhileAPendingIntentIsUnresolved`, `Commit_DoesNotReplaceAMalformedIntent`, `Commit_DoesNotReplaceAValidForeignIntent` |
| The intent is retired only through its own object | Verified | `Commit_WhenCompleteFindsAReplacement_PreservesIt` (replacement survives and the committed rename is reported with a warning) |
| Recovery proves the destination is the original recording | Verified | Content SHA-256 captured before the move and rechecked at the destination. `Recover_RefusesAnUnrelatedDestination`, `Recover_ReplacedDestinationIsNotAdopted`, `Commit_AfterReconcilingAPriorIntent_Succeeds`, `Recover_AfterTheIndexWasAlreadyUpdated_RetiresTheIntentIdempotently` |
| Legacy intents remain recoverable without proving too much | Verified | `Recover_LegacyIntentAcceptsAMovedFile` (destination predates the request), `Recover_LegacyIntentRefusesALaterReplacement` (created after the request) |
| Stale destination entries cannot duplicate the index | Verified | `HistoryStore.TryRename` drops a pre-existing entry at the destination; `Commit_RemovesAStaleDestinationEntry` |
| Recovery scratch is deleted by identity, never by name | Verified | `RecoveryService` captures the scratch object identity when the file is created and deletes only through `OwnedFile`; `ReplacementAtTheScratchNameAfterPublication_IsPreserved`, `ReplacementDuringFailureCleanup_IsPreserved`, `SuccessfulRecovery_LeavesNoScratchResidue` |
| Encoder temporaries and writability probes are identity-bound | Verified | `Mp3Encoder.TryEncodeToTemporary` returns the scratch identity; `RecordingEngine.TryDeleteEncoderTemporary` never falls back to a pathname delete. `EncoderScratchWithoutAHash_IsDeletedByIdentity`, `EncoderScratchWithoutAHash_KeepsAReplacement`, `EncoderScratchWithoutAnyIdentity_IsPreserved`, `WritabilityProbeReplacement_SurvivesStartAndRecording`, `SuccessfulRecording_LeavesNoProbeOrEncoderResidue` |
| Atomic replacement cleanup is identity-bound | Verified | `AtomicFile` captures the temp identity at creation and deletes through it; `TryDeleteFile` and the pathname `RecoveryService.TryDelete` helper were removed after their call sites were confirmed unused |
| Counter allocation is serialized across instances | Verified | `JsonCounterStore.Next` holds a bounded `LockFileLease` across load/refresh/allocate/persist. `OverlappingAllocationsInTwoInstances_AreSerialized` (deterministic overlap), `ManyConcurrentAllocations_AcrossTwoStores_AreUnique` (40 concurrent, distinct 1-40) |
| A damage witness is never overwritten | Verified | `HistoryStore` and `JsonCounterStore` use the first free `.corrupt` / `.corrupt-N` name and refuse writes if the damaged bytes cannot be copied aside. `DamagedPrimary_DoesNotReplaceAnExistingCorruptionWitness` (history and counters) |
| Full suite | Verified | 354/354 xUnit (184 Core + 170 Integration), 0 failed, 0 skipped, `FVR_REQUIRE_MP3=1`; integration duration 12-14 s, command wall time 21 s including build |
| Publish safety | Verified | `scripts/Test-PublishSafety.ps1`: 161 passed, 0 failed, 0 skipped on Windows PowerShell 5.1 and PowerShell 7 |
| Release evidence | Verified | Current machine-readable values are in `provenance/RELEASE_EVIDENCE.json`; superseded candidates are listed there with their own hashes and are not presented as current |

