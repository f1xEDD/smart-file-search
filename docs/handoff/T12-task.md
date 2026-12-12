# T12 — Edge cases and integration suite (spec 001, T12)

Risk M. Spec §7 (all rows), AC-19, AC-27, NFR-4. Branch `feature/t12-edge-cases` (from main after T11). Do not edit
`docs/**`, do not commit. Offline, no AI/ML, no new packages. Synthetic test data only (generate fixtures in code or
under `tests/fixtures/**`); never open or reference files outside the repository. Decisions: ADR §49–§52.

## Allowed paths

- `src/SmartFileSearch.Application/**`, `src/SmartFileSearch.Infrastructure/**`, `src/SmartFileSearch.Cli/**`.
- `src/SmartFileSearch.Search/Indexing/**` — only for §49 disk-full mapping and §51 metadata reading.
- `src/SmartFileSearch.DocumentProcessing/**` — only to fix a §7 behaviour that a new test proves wrong.
- Tests: `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**`, `tests/fixtures/**`.
- Core: no changes (`InsufficientDiskSpace` and `DocumentProcessingException.RequiredBytes` already exist). If a
  Core change is unavoidable, stop and report.

## 1. Audit first

Go through every row of spec §7 and find the existing test(s) that cover it at Application or CLI level (unit tests
of a single extractor do not count alone for rows that describe app behaviour). Produce
`tests/SmartFileSearch.IntegrationTests/EdgeCases/README.md`: a table "§7 row → test name(s) → status
(covered / added / T15+)". Add missing tests under `tests/SmartFileSearch.IntegrationTests/EdgeCases/`. If a test
reveals wrong behaviour, fix the code and say so in the report.

Rows that need special attention:
- scanned PDF (≥ 90% pages < 20 chars) → `NoTextLayer`, no index, record not `Ready`;
- partially scanned PDF → indexed, warning with page list surfaced in the outcome;
- user-password PDF → `PasswordProtected`; owner-password-only PDF → indexed normally;
- wrong extension / corrupted `.pdf`/`.docx` → detection by signature; structure failure → `CorruptedDocument`
  (not `UnsupportedFormat`), record `Failed`, no index directory;
- empty document (each format) → `EmptyDocument`;
- source deleted after indexing → search still works; the record/outcome lets the UI know the source is missing
  (check what `IDocumentService` exposes; add a `SourceExists`-style flag on the listing DTO if missing, in
  Application only);
- interrupted build (crash) → startup removes `*.building`, record `Failed`, re-index offered (AC-27);
- two processes index the same file → second gets `AlreadyIndexing`/`IndexLocked` (child process test exists? reuse);
- corrupted index → `Stale` + `IndexNotReady`, no crash;
- invalid dictionary entry → warning naming the entry, search works without it;
- empty query / stop-words only; > 64 concepts → truncation with warning;
- document > 500 MiB → warning **before** indexing starts (test with a sparse/fake-size seam, not a real 500 MiB file).

## 2. New behaviour

1. **§49 Disk space.** Introduce an Application abstraction for free space of the indexes volume (default:
   `DriveInfo`; tests inject a fake). Pre-check before the build; insufficient → `Failed` outcome with
   `InsufficientDiskSpace` and required bytes, nothing created. Map disk-full I/O during the build (Windows HResult
   `0x80070070`, `0x80070027`; Unix errno 28 / message-independent detection via HResult where possible) to the
   same code; `.building` removed, previous `Ready` kept (as `IndexStorageFailed`). CLI: exit 2, RU/EN message with
   required MiB. Test the in-build path with an injected failing Lucene `Directory`/write seam.
2. **§50 Changed during reading.** In the build's error handling, `CorruptedDocument` with source size/mtime no
   longer matching the opened snapshot → `FileChangedDuringIndexing`, record `Stale`. Test: an extractor seam that
   rewrites the file and then throws `CorruptedDocument`.
3. **§51 `app.db` recovery.** Check what the index commit metadata contains. After the damaged database is archived,
   startup recovery rebuilds `Ready` records from `indexes/{id}` directories with readable, complete metadata (same
   id, path, hash, stats); deletes directories with unreadable metadata; promotes an orphan `.previous`. If the
   metadata lacks something needed for a record, report it and implement lazy reuse by SHA-256 instead. Test: index
   two documents, corrupt `app.db` (write garbage), restart → both listed `Ready` and searchable without
   re-extraction; history/settings unaffected.

## 3. Verification and report

- `dotnet build -c Release` 0 warnings; full-solution `dotnet test` twice in parallel and once sequentially, green,
  per-project counts.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Keep the new suite fast: total added test time ≤ 60 s on a dev machine; no real large files.
- Report: the README table, per new-behaviour item file:line + tests, code fixes found by the audit, deviations.
