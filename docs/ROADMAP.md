# Roadmap

0.0.6 is functionally complete: the captured handoff plus the reliability audits (SAIHANDOFF-3
through SAIHANDOFF-9). Everything below is deliberately deferred, not accidentally missing.

## Completed in 0.0.6

1. **History cannot be destroyed by a transient lock or a bad write** — mechanical read state,
   `history.json.corrupt` preservation, never rotating a damaged primary over a valid backup,
   merge-on-external-change, refuse-on-malformed.
2. **Receipt ownership** — the recording name reserves its beside-the-audio receipt and its
   backup; a receipt is created only when the name is free and updated only for the same
   transaction, through the handle that was classified. The previous generation is written only
   into a backup that still belongs to the same transaction and is never downgraded.
3. **Identity-bound destructive boundaries** — part files, encoder temporaries, recovered outputs
   and sidecars are deleted through file-object identity, so a pathname replacement keeps its
   bytes; a recovered output is verified through the handle that survived publication and is
   rechecked at its name before indexing.
4. **Non-destructive startup probe** — exclusive, uniquely named, identity-cleaned.
5. **Counter persistence contract** — damaged/unreadable documents preserved, external
   generations merged before allocation, pending increments retained, exhaustion throws. The
   read-allocate-persist section is serialized across store instances through a bounded lock-file
   lease; without the lease, naming still uses `CreateNew`.
6. **History rename transaction** — one-document index rewrite plus a durable, exclusive intent
   record. A rename refuses to move the recording when the intent cannot be created, never
   replaces an unresolved or malformed intent, records the recording's content identity before
   the move, and recovery attaches metadata only to a destination it can prove is the original.
7. **Release truth** — `provenance/RELEASE_EVIDENCE.json` records the product source subject, tag
   object, artifact and executable digests so the claim survives `release/` cleanup.

## Candidate next steps

1. **Optional history polish** — search, date filter, sorting presets, pinning, a larger inline
   editor. The persistent index already supports these without schema changes.
2. **Waveform / trim preview** — would require a decoder and a rendering control; kept out of the
   compact recorder scope.
3. **FLAC / Opus** — only if a codec that ships with Windows (or an approved bundled codec) is
   confirmed. The UI must keep hiding formats whose probe fails.
4. **Toast notifications** — replace the tray balloon with a real Windows toast if the project
   acquires a packaged identity; the current balloon is dependency-free.
5. **RF64** — only if 2 GiB segments prove inconvenient; segmentation already keeps RIFF safe.
6. **Per-event volume sliders** — the model already stores per-event volume; expose it in the
   collapsed notification details.
7. **Compact mode** — a denser layout for small screens; the current 380 × 460 layout is already
   compact.
8. **Additional languages** — the embedded JSON packs and `languages/` overrides are isolated in `LanguagePacks`; no engine changes are needed.
9. **Installer** — optional MSIX/Inno Setup wrapper; the portable folder remains the primary
   distribution.
10. **Manual hardware matrix** — capture testing on USB/Bluetooth microphones, network shares,
    removable drives, sleep/resume, and secure-desktop boundaries.

## Non-goals

- Desktop/system audio capture, streaming, cloud sync, accounts, telemetry.
- Audio editing, effects, normalization, silence removal, VAD.
- Multiple simultaneous recordings or multiple visible windows.
- A background service or a database.
