# FastVRecorder 0.0.7 — release notes

Single-file portable win-x64 build. One self-contained `FastVRecorder.exe` carries the .NET
runtime, native libraries, cue sounds, icons, themes and all 33 language packs. Documentation and
screenshots remain loose files; settings, History and recordings stay beside the executable.

## Verification

- Full suite: 209 Core tests + 175 Integration tests passed, 0 failed.
- Publish-safety suite: 161 passed, 0 failed, 0 skipped.
- `scripts/Publish.ps1 -SkipTests` produced a single 68 MiB `FastVRecorder.exe` plus docs and
  screenshots; `scripts/Package.ps1 -Version 0.0.7` verified the archive entry-by-entry against
  `publish-manifest.json`.
- Smoke test: extracted executable started, logged `CreatedDefaults` and loaded 33 language
  overrides from the embedded packs.
- ZIP SHA-256: `ADBA31F440600C651832EA4AD62E38F1BF23B12D09D46EA32A2C2D5DB3FF92A2`
- Executable SHA-256: `97E5103F3C418F21830137C646CAC218B77741647A4685237118E17A99046770`
