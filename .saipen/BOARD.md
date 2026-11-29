# Board

<!-- Ticket shape is RFC § 1.2's, exactly: a checkbox, the T-### id, a
     description, then only the fields that apply, space-pipe separated.
     Shown here WITHOUT its leading "- " on purpose (see below):

       [ ] T-001 short description | verify: pytest -q

     Other legal fields (RFC § 1.2): the dependency one, taking a
     comma-separated list of T-### this ticket waits on; owner and
     claim_time for claims (§ 1.4); blocker for facts + dead ends; verify as
     shown above. Named rather than shown here on purpose -- see below.

     A real line starts with "- ". Checkbox: [ ] open, [/] in progress
     (## DOING), [x] done (## DONE). A status change MOVES the line between
     sections -- cut and paste, never copy, or the same id ends up under two
     headings. All four headings below are required, even while empty.

     Why the example is de-fanged: neither validator skips HTML comments, so
     anything ticket-shaped in here is read as a real ticket on a brand-new,
     untouched board. Two separate traps, both hit for real while writing
     this very file: a full checkbox line parses as a live ticket, and the
     dependency field followed by an id is flagged as a dangling reference
     even without a leading dash -- tests/validate.sh scans for that field
     across the whole file, not only ticket lines, making it stricter here
     than tools/validate.py. So: no leading dash on any example, and never
     write that field name next to a concrete id anywhere in this file. -->

## DOING

## TODO

## DONE
- [x] T-25 [P2] SAIHANDOFF-9 bounded final correctness and release closure for 0.0.6 | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-016 | owner: saipen | claim_time: 2026-11-29T13:32:31Z | closure_mode: own_patch | publication_state: pending
- [x] T-24 [P2] SAIHANDOFF-8 autonomous final safety and release convergence: sidecar ownership, destructive boundaries, writability probes, counter integrity, history renam... | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-015 | owner: saipen | claim_time: 2026-11-29T06:13:55Z | closure_mode: own_patch | publication_state: pending
- [x] T-23 [P3] refresh RELEASE_NOTES-0.0.6.md to the final verified candidate (tests 272, publish safety 161, 346 entries = 345 manifest files + manifest, T-14 parity resolved) | verify: the top Highlights/Verification/Artifact sections of release/RELEASE_NOTES-0.0.6.md match the shipped 0.0.6 artifact and suite: no 178/178 or 156-pass claim, no unresolved T-14 engine-blocker claim, and the contents arithmetic reads 346 entries = 345 manifest-owned files plus publish-manifest.json | owner: saipen | claim_time: 2026-11-28T17:07:59Z | closure_mode: own_patch | publication_state: pending
- [x] T-14 [P2] saipen ship release parity gate demands absent README mirrors and a README version marker; make the gate project-scoped or complete for this repository without fabricated... | verify: saipen ship on a clean checkout without... [detail_ref: .saipen/recovery/board-compaction/T-14/T-14-cb492ea36781babdfa70bd70.json] | owner: saipen | claim_time: 2026-11-28T13:34:28Z | recurrence: Every project without README.ee.md, README.ded.md, README.ja.md and a README version badge reaches the same SHIP wall; the local bypass through ticket done is attractive and leaves no single... | weak_model: A weak model creates empty or machine-translated README mirrors just to pass the gate, or silently skips the gate and reports a normal ship; the fix must be a project-scoped release-surface rule... | detail_ref: .saipen/recovery/board-compaction/T-14/T-14-cb492ea36781babdfa70bd70.json | closure_mode: own_patch | publication_state: pending
- [x] T-22 [P2] SAIHANDOFF-7 autonomous final transaction safety and release convergence for FastVRecorder 0.0.6 (Waves A-J) | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-014 | owner: saipen | claim_time: 2026-11-28T12:32:25Z | closure_mode: own_patch | publication_state: pending
- [x] T-21 [P2] Complete remaining audio identity, receipt reconciliation and cleanup defects (Waves A-I) | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-013 | owner: saipen | claim_time: 2026-11-27T07:48:31Z | closure_mode: own_patch | publication_state: pending
- [x] T-20 [P2] Finish transactional-integrity defects: journal persistence safety, finalization sidecar, MP3 identity, crash matrix, packaging evidence | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-012 | owner: saipen | claim_time: 2026-11-27T01:52:17Z | closure_mode: own_patch | publication_state: pending
- [x] T-19 [P2] Autonomous night shift Wave A-J: history persistence safety, cross-session lease, durable finalization, recovery identity, packaging integrity, release truth... | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-011 | owner: saipen | claim_time: 2026-11-26T23:43:05Z | closure_mode: own_patch | publication_state: pending
- [x] T-15 [P2] recovery lease must never delete a pre-existing user file named .fastvrecorder-recovery.lock | verify: create Recordings/.fastvrecorder-recovery.lock with user bytes, run the recovery scan, and verify the file and bytes survive while a stale owned lease is still handled safely | owner: saipen | claim_time: 2026-11-26T13:50:41Z | closure_mode: own_patch | publication_state: pending
- [x] T-16 [P2] Package.ps1 must verify the produced ZIP entries and hashes against publish-manifest.json | verify: corrupt or omit one staged file and verify Package.ps1 fails after re-opening the archive; a good package passes entry-by-entry name/size/SHA-256 comparison | owner: saipen | claim_time: 2026-11-26T13:47:53Z | closure_mode: own_patch | publication_state: pending
- [x] T-17 [P3] protect History index from cross-session lost updates (Local single-instance mutex allows two sessions; HistoryStore is process-local) | verify: two stores/processes add different entries and a reload contains both, or the second save is refused with a surfaced conflict; reproduce the current one-entry loss first | owner: saipen | claim_time: 2026-11-26T13:42:42Z | closure_mode: own_patch | publication_state: pending
- [x] T-18 [P3] correct final-artifact performance evidence in ACCEPTANCE/CHANGELOG and note host-load variance | verify: the 0.0.5 final artifact is measured cold and warm on the same host and the docs state the observed range and staging differences | owner: saipen | claim_time: 2026-11-26T13:35:12Z | closure_mode: own_patch | publication_state: pending
- [x] T-13 [P2] SAIHANDOFF-4 FastVRecorder final stabilization and release readiness | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-010 | owner: saipen | claim_time: 2026-11-26T13:04:48Z | closure_mode: own_patch | publication_state: pending
- [x] T-12 [P2] FastVRecorder SAIHANDOFF-3 MODE 2 final reliability audit: P0 publish manifest path containment, P0/P1 safe package update transaction, P1 deferred finalizat... | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-009 | owner: saipen | claim_time: 2026-11-26T10:26:56Z | closure_mode: own_patch | publication_state: pending
- [x] T-11 [P1] fix review findings: queue-overflow must be PartialSaved with error cue/note, unreadable settings must not reset/overwrite, MP3 finalization I/O must not strand Finalizing, recovery marker must verify output, manifest must own all shipped assets | verify: Dropped queue bytes yield PartialSaved + history note + error cue; locked settings load is Unreadable/refuses overwrite; MP3 I/O failure completes with PartialSaved; missing recovered output is re-recovered; republish updates omitted manifest assets | owner: saipen | claim_time: 2026-11-26T07:49:16Z | closure_mode: own_patch | publication_state: pending
- [x] T-10 [P2] refresh localized settings screenshots at 0.0.2 after real runtime verification | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-008 | owner: saipen | claim_time: 2026-11-26T07:35:46Z | closure_mode: own_patch | publication_state: pending
- [x] T-9 [P2] ensure FastVRecorder persists settings and hotkey assignments across restarts | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-007 | owner: saipen | claim_time: 2026-11-26T07:23:45Z | closure_mode: own_patch | publication_state: pending
- [x] T-8 [P2] harden FastVRecorder data safety, recovery, writer ownership and release per SAIHANDOFF-2 | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-006 | owner: saipen | claim_time: 2026-11-26T07:06:32Z | closure_mode: own_patch | publication_state: pending
- [x] T-7 [P2] add a default global hotkey to open and play the last recording | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-005 | owner: saipen | claim_time: 2026-11-26T05:56:08Z | closure_mode: own_patch | publication_state: pending
- [x] T-6 [P2] fix global Show window hotkey Shift+Alt+0 | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-004 | owner: saipen | claim_time: 2026-11-26T05:50:32Z | closure_mode: own_patch | publication_state: pending
- [x] T-5 [P2] publish FastVRecorder to https://github.com/vacterro/FastVRecorder and include media/screenshots | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-003 | owner: saipen | claim_time: 2026-11-26T05:45:37Z | closure_mode: own_patch | publication_state: pending
- [x] T-3 [P2] Settings: allow typing a recording folder path manually | verify: Settings -> Files: type an absolute path, blur/Enter applies it, the path is saved and used for the next recording | owner: saipen | claim_time: 2026-11-26T05:42:38Z | closure_mode: own_patch | publication_state: pending
- [x] T-4 [P0] Audio: fix silent recordings (bounded queue) and notification output selection | verify: Live microphone recording contains non-zero signal; notification cue can be routed to a selected output endpoint and previews without error | owner: saipen | claim_time: 2026-11-26T05:42:04Z | closure_mode: own_patch | publication_state: pending
- [x] T-2 [P2] FastVRecorder: expand UI localization to 33 languages with runtime switching and RTL support | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-002 | owner: saipen | claim_time: 2026-11-26T05:41:20Z | closure_mode: own_patch | publication_state: pending
- [x] T-1 [P2] # SAIHANDOFF — FastVRecorder | verify: the requested change is present and demonstrated against the user own description of it | request_witness: model_supplied | source_receipts: SRC-001 | owner: saipen | claim_time: 2026-11-26T05:07:06Z | closure_mode: own_patch | publication_state: pending

## BLOCKED
