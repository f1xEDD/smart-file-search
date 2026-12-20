# T18 — Preview, neighbouring fragments, copy, open source (spec 001, T18)

Risk M. Spec §3 (preview of extracted text with neighbour navigation, open source in the system app), §7 (deleted
source: search works, "Open source" unavailable with a warning), VIS-01, VIS-05, VIS-10…VIS-12, NFR-5. Decisions:
ADR §78–§84 (read first); §54–§77 stay in force. Mockup notes: `docs/design/T14-ui-mockup.md` (screen 1, decision 6;
screen 5 hotkeys). Branch `feature/t18-preview` (created from main). Do not edit `docs/**`, do not commit.
Offline, no AI/ML, no new packages. Never open or reference `local-corpus/` or files outside the repository.
Synthetic test data only.

## Allowed paths

- `src/SmartFileSearch.Desktop/**`, `tests/SmartFileSearch.Desktop.Tests/**` (main work).
- `src/SmartFileSearch.Application/**` — only for ADR §78 (public fragment read API). Tests in
  `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**`.
- Core, Search, DocumentProcessing, Infrastructure, Cli: no changes. If unavoidable, stop and report.

## 1. Application (§78)

Public fragment read (e.g. on `ISearchService` or a new public service registered in the existing composition):
`(documentId, fragmentId) → outcome + Fragment?` with statuses found / DocumentNotFound / IndexNotReady /
IndexUnavailable / FragmentNotFound; reads only `Ready` documents; cancellable; runs off the UI thread. Reuse the
existing internal `IDocumentIndexReader.GetFragmentAsync`. Integration tests: neighbours via `PrevId`/`NextId`, edges,
missing fragment, non-ready document, corrupted index handling consistent with search (§76).

## 2. Desktop

1. **Preview (§79):** previous fragment (muted) · result text with highlights and location · next fragment (muted),
   each neighbour with its location; async load with cancellation and stale-response suppression; edges without
   placeholders; neighbour failure keeps the main text.
2. **Navigation (§80):** `Alt+←/→` (`⌥` on macOS) and ‹ › buttons (tooltip + automation name) step through document
   fragments beyond the result; stepped-to fragment has no highlights; "Back to result" restores; selecting another
   result restores; buttons disabled at edges; result list selection unchanged.
3. **Copy (§81):** button + `Ctrl+Shift+C` (`⌘⇧C`): plain text = main preview text, blank line, "<file name> ·
   <location>"; "Copied" confirmation ~2 s; `Ctrl+C` in text inputs untouched. Clipboard through Avalonia `TopLevel`.
4. **Open source (§82):** button + `Ctrl+Shift+O` (`⌘⇧O`) via Avalonia launcher (no process arguments); disabled
   with "Source unavailable" tooltip when the source is missing; failure → localized message in the document area.
   Abstract the launcher behind a small Desktop interface so tests use a fake.
5. **History (§83):** recent query items show an "Exact" tag for exact mode and a tooltip with the query's document
   name; click behaviour unchanged.
6. **Hotkeys (§84, VIS-10):** every hotkey listed in Settings (screen 5) works: open file, search focus, results
   ↓/↑, fragments Alt+←/→, explanation, mode, copy, open source, settings, Esc. `⌘`/`⌥` on macOS. New strings RU/EN;
   new tokens and muted neighbour text covered by the contrast test in both themes (VIS-02, VIS-05).

## 3. Tests and verification

- VM/headless tests with fakes: neighbour loading (both, start edge, end edge, failure), cancellation and stale
  suppression on fast selection changes, Alt+←/→ stepping incl. edges and "Back to result", copy payload format
  (PDF/DOCX/TXT location strings), copy hotkey not stealing `Ctrl+C` from the search box, open-source enabled/
  disabled/failure states, recent-query exact tag and tooltip, one test per Settings-listed hotkey.
- End-to-end headless test with real services on a small synthetic RU document (≥ 5 fragments): search → select →
  neighbours shown → step forward/back → copy payload correct.
- UI responsiveness while stepping fragments rapidly: p95 ≤ 100 ms, max ≤ 250 ms (ADR §71).
- **G4 smoke (§84):** one headless smoke test walks start → indexing (fake progress) → results with explanation and
  neighbours → states (no results, truncated query, index not ready, source missing) → settings, saving PNGs at
  1280×800 and 960×800, Light/Dark × RU/EN, to `artifacts/g4-screenshots/` (not committed). Keep the existing T15–T17
  screenshot tests working.
- `dotnet build SmartFileSearch.slnx -warnaserror -c Release` 0 warnings; test projects run sequentially (ADR §71)
  with per-project counts; Desktop.Tests total ≤ 90 s.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Report: files changed; ADR §78–§84 mapping (file:line + test names); deviations; commands with exit codes;
  screenshot paths.
