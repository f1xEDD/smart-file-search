# T16 — Document loading in the UI (spec 001, T16)

Risk M. Spec §7 (rows about opening, scans, passwords, corruption, empty, changed, deleted source, interrupted,
already indexing, disk space, > 500 MB), AC-01 (UI part), AC-14, AC-15, AC-25, AC-26, AC-27, NFR-5, VIS-08, VIS-09,
VIS-10…12. Decisions: ADR §63–§69 — read them first; T15 decisions §54–§62 stay in force. Mockup notes:
`docs/design/T14-ui-mockup.md` (screens 2, 3, 4). Branch `feature/t16-document-loading` (already created from main).
Do not edit `docs/**`, do not commit. Offline, no AI/ML, no new packages. Never open or reference `local-corpus/` or
files outside the repository. Synthetic test data only.

## Allowed paths

- `src/SmartFileSearch.Desktop/**`, `tests/SmartFileSearch.Desktop.Tests/**` (main work).
- `src/SmartFileSearch.Application/**` — only for ADR §63 (public progress counters) and §64 (public pre-check);
  keep CLI output unchanged. Tests for them in `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**`.
- Core, Search, DocumentProcessing, Infrastructure, Cli: no changes. If unavoidable, stop and report.

## 1. Application (ADR §63, §64)

- Public `IndexingProgress` gains `ProcessedUnits`, `TotalUnits?` and a unit enum (Bytes / Pages / Fragments), mapped
  from the Core raw progress the CLI already receives. Existing consumers keep working.
- Public pre-check (e.g. `IDocumentService.InspectAsync(path)`): size, `IsLarge` (> 500 MiB, reuse the existing
  constant), estimated disk bytes (same formula as §49). Does not read the content; missing/unreadable path →
  a result the UI can map to `SourceUnavailable`.

## 2. Desktop

1. **Open entry points (§65):** sidebar "+", Start "Choose file… Ctrl+O" (enable it), `Ctrl+O`/`⌘O`, drag & drop of
   one file onto the window (drop-zone highlight while dragging; several files → localized message). File picker via
   Avalonia `StorageProvider` behind an interface (tests inject a fake). Large file → confirmation dialog before
   indexing (§64), with size and disk estimate, "Index" / "Cancel".
2. **Indexing (§63, §66):** progress card on the Document page per mockup screen 3: document name and pages, current
   stage label with counter, elapsed time and ETA (rules in §63), five-segment stage bar, partial-scan warning as soon
   as it is known (or after completion), Cancel button + `Esc` with note "Esc · up to 2 s; previous index is kept".
   Sidebar row shows "Indexing… N %". Navigation stays possible. Throttle UI updates (≤ 10/s). One indexing at a
   time (§65 message for a second request). Window close cancels and waits.
3. **Outcomes (§67):** localized title/text/one action for every `DocumentErrorCode`, `Cancelled` and
   `AlreadyIndexing` (mockup screen 4 "Opening a document" texts; "Not enough space" shows required size from
   `RequiredBytes`). Shown in the document area; no codes or stack traces. Success with warnings → banner on the
   document card.
4. **Document card (§68):** fields and actions as in §68 ("Reindex" with `Force`, "Delete index" with confirmation).
   `Stale` banner with "Reindex"; missing source banner, reindex disabled. Failed after interrupted build (AC-27):
   "Indexing was interrupted" + "Reindex". Selecting a sidebar document shows its card without indexing.
5. **Recents (§69):** sidebar order by `IndexedAtUtc` desc (fallback `LastWriteUtc`); list refreshes after indexing
   and deletion; the newly opened document becomes selected.
6. All new strings in RU/EN `.resx`; icon-only controls have tooltip + automation name; keyboard focus order covers
   the new controls; contrast tokens from T15 (add new tokens only if needed and include them in the contrast test).

## 3. Tests and verification

- VM/headless tests with a fake `IDocumentService` (controllable progress, delays and outcomes):
  progress text/counter/stage segments update; ETA rules; throttling; Cancel and `Esc` stop within 2 s and leave the
  previous document state; second open during indexing → message; every error code → non-empty localized title and
  text in both languages and at most one action; large-file dialog shown before indexing and "Cancel" does not call
  indexing; drop of one/several files; file picker cancel does nothing; window close cancels indexing.
- UI responsiveness (AC-14/NFR-5): while a fake indexing streams progress, UI commands (navigation, typing in the
  filter) execute and the dispatcher is never blocked > 100 ms (measure with a dispatcher probe).
- One end-to-end headless test with the real services on small synthetic TXT/MD/DOCX/PDF files (generate in code or
  use `tests/fixtures/**`): open → indexed → card shows correct fields; reopen unchanged → `Reused`, no re-extraction;
  modify file → reopen → reindexed (AC-26); delete index → gone from list.
- Application tests for §63 (units/counters for PDF pages and TXT bytes) and §64 (threshold via a size seam, not a
  real 500 MiB file).
- `dotnet build SmartFileSearch.slnx -warnaserror -c Release` 0 warnings; full `dotnet test` green with per-project
  counts; Desktop.Tests ≤ 60 s total.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Screenshots 1280×800 into `artifacts/t16-screenshots/` (not committed), Light/Dark × RU/EN: Start with drag-over
  highlight, indexing in progress (fake ~46 %, with partial-scan warning), large-file dialog, document card (Ready
  with warning), document card (Stale), one error state (NoTextLayer).
- Report: files changed; ADR §63–§69 mapping (file:line + test names); deviations; commands with exit codes;
  screenshot paths.
