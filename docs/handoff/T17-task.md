# T17 — Search and results in the UI (spec 001, T17)

Risk M. Spec §5.5, §7 (search rows: empty query/stop words, > 64 concepts, cancel search with 250 ms debounce,
deleted source, corrupted index), AC-08, AC-09, AC-10, AC-21, AC-22, AC-23, AC-29, NFR-5, VIS-01, VIS-04…VIS-07,
VIS-09…VIS-12. Decisions: ADR §72–§77 (read first); T15/T16 decisions §54–§71 stay in force. Mockup notes:
`docs/design/T14-ui-mockup.md` (screen 1, decisions 3–7). Branch `feature/t17-search-results` (created from main).
Do not edit `docs/**`, do not commit. Offline, no AI/ML, no new packages. Never open or reference `local-corpus/` or
files outside the repository. Synthetic test data only.

## Allowed paths

- `src/SmartFileSearch.Desktop/**`, `tests/SmartFileSearch.Desktop.Tests/**` (main work).
- `src/SmartFileSearch.Application/**` — only for ADR §73 (history opt-out parameter and public record method);
  CLI behaviour unchanged. Tests in `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**`.
- Core, Search, DocumentProcessing, Infrastructure, Cli: no changes. If unavoidable, stop and report.

## 1. Application (§73)

`SearchAsync` gains a way to skip history (e.g. optional `SearchOptions`/parameter, default = record, so the CLI is
unchanged) and a public `RecordHistoryAsync(documentId, query)` honouring `HistoryEnabled` and skipping an identical
consecutive entry. Tests for both.

## 2. Desktop

1. **Toolbar on the Document page (§72):** real search field (placeholder, clear button with tooltip/automation
   name), mode segmented control Smart/Exact with the one-line note from the mockup ("synonyms, typos and word forms" /
   "all words required, word forms only"), sensitivity Low/Medium/High, results count 10/20/50. Enabled only for a
   `Ready` document. Debounce 250 ms, `Enter` immediate, cancellation of the previous query, stale responses ignored.
   Defaults from settings; toolbar changes are per document session.
2. **Results (§74):** virtualized list; each item: tier bars + word, location line (VIS-06 rules), snippet with
   highlights (Mark/MarkInk), match-kind chips optional. Header "N fragments · 84 ms". `↓/↑` selection, selected item
   kept in view.
3. **Explanation (§75):** expander under the selected result, mouse and `Ctrl+E`, table + feature lines, words only.
4. **Preview (§77):** right column with the selected result's full `Text`, highlights and location; stacked below the
   list when the content area is narrower than ~900 px. Empty preview state explains itself.
5. **States (§76):** every listed notice/status with localized text and at most one action; no-results action lowers
   sensitivity and re-runs; `IndexNotReady`/`Stale` reuse the T16 reindex flow; missing-source banner above results.
6. **History (§73):** recording on `Enter` or first result selection; sidebar "Recent searches" refreshes; clicking a
   recent query fills text + mode and searches the current document; hidden when history is off (T15 behaviour).
7. **Hotkeys:** `Ctrl+F`, `Ctrl+M`, `Esc` (clear query; when indexing runs, `Esc` keeps cancelling indexing as in
   T16), `↓/↑`, `Ctrl+E`; `⌘` on macOS. All new strings RU/EN; tooltips and automation names for icon-only controls;
   highlighted text and new tokens covered by the contrast test (VIS-02, VIS-05) in both themes.

## 3. Tests and verification

- VM/headless tests with a fake `ISearchService` (controllable delays and responses): debounce (no call before
  250 ms, one call after a burst), `Enter` immediate, cancellation and stale-response suppression, mode/sensitivity/
  count re-run, history recorded only on `Enter`/selection and not duplicated, tier word + bars for each tier, VIS-06
  location strings for PDF/DOCX/TXT/MD (single and range), snippet highlight ranges map exactly to the matched words
  (offset math incl. snippet start), explanation contribution words by the 2/3 and 1/3 rules and feature lines, every
  notice/status state, `Ctrl+E`/`↓/↑`/`Ctrl+F`/`Ctrl+M`/`Esc` behaviour, narrow layout stacking.
- End-to-end headless test with the real services on a small synthetic RU document (TXT or DOCX) and the demo
  dictionary: type a query → results with highlights; negation query excludes the term (AC-22); exact mode with a
  typo gives no typo matches (AC-23); a nonsense query shows the no-results state (AC-21).
- UI responsiveness: while a fake search returns 200 results, dispatcher latency p95 ≤ 100 ms and max ≤ 250 ms (ADR §71; reuse the
  T16 probe pattern: warm up, measure only while waiting).
- `dotnet build SmartFileSearch.slnx -warnaserror -c Release` 0 warnings; full `dotnet test` with per-project counts;
  Desktop.Tests total ≤ 90 s.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Screenshots 1280×800 into `artifacts/t17-screenshots/` (not committed), Light/Dark × RU/EN: results with the
  first result selected and explanation open; no-results state; truncated-query banner; narrow layout at 960 px.
- Report: files changed; ADR §72–§77 mapping (file:line + test names); deviations; commands with exit codes;
  screenshot paths.

## Notes from the Lead's real-document check (2026-12-13)

- Snippet ranges can be ~2 500 chars; the list shows a ≤ 3-line window around the densest highlight cluster (§74).
- One Low result had an exact concept match in its explanation but zero `Highlights`. Investigate the cause (read-only
  in Search) and report; do not change Search in T17 — the Lead decides whether it becomes a separate fix.
