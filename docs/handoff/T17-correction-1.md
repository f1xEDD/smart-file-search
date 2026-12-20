# T17 — correction 1 (spec 001, T17)

Independent review verdict: ACCEPT WITH MINOR FIXES. Lead verification: Release build 0 warnings; Unit 590,
Integration 216, Desktop 62, Quality 13 — all passed. Fix the items below in the same working tree (no commit).
Rules of `docs/handoff/T17-task.md` still apply (allowed paths, no `docs/**` edits, synthetic data only, never open
`local-corpus/` or files outside the repository).

1. **"Why found" toggles wrong on a non-selected row** (`MainWindowViewModel.Search.cs` ~238–246, `ResultRow.cs`
   ~34–38). The open flag survives deselection, so clicking "Why found" on a previously expanded but unselected row
   closes it; re-selecting with `↓` reopens it unasked. Reset the explanation flag when a row is deselected (only the
   selected row may show the explanation). Test: open on A, select B, click on A → A open; `↓/↑` never opens it.
2. **`Enter` records history before the outcome** (`MainWindowViewModel.Search.cs` ~153–160). Record an
   `Enter`-started query only after a `Succeeded` response (results or `NoRelevantResults` both count as succeeded);
   never for `DocumentNotFound`, `IndexNotReady`, `IndexUnavailable`, `Cancelled`. Refresh "Recent searches" after.
   Same rule for first-selection recording (it already implies success). Tests for each non-success status.
3. **History tests assert before async work completes** (`SearchResultsTests.cs` ~192–193, ~206–211). Await
   `FinishPendingWorkAsync()` (or equivalent) before every count assertion so duplicate/disabled-history writes would
   fail the test.
4. **Latency probe measures an idle UI thread** (`SearchResultsTests.cs` ~394–429). Release the 200-result response
   during sampling and keep sampling until `Results.Count == 200` and a layout pass has completed (scroll the list a
   few times while sampling). Criterion unchanged: p95 ≤ 100 ms, max ≤ 250 ms (ADR §71).
5. **List blanks on each keystroke** (`MainWindowViewModel.Search.cs` ~122–129, ~250–253). During the debounce keep the
   previous rows; show the "searching" indicator without clearing them; replace rows only when the current response
   arrives. Empty query still clears immediately (§72). Stale-response suppression unchanged.
6. **`IndexNotReady` with missing source** (`MainWindowViewModel.Search.cs` ~90, ~99). When reindex is impossible,
   show a separate localized detail (source unavailable, index must be rebuilt once the file is back) instead of the
   reindex text.
7. **All-zero contributions read as "High"** (`ResultRow.cs` ~51, ~73–75). If the max contribution is ≤ 0, label every
   concept "Low". Test.
8. **Results list accessible name** (`SearchResultsView.axaml` ~71). Use a dedicated resource key ("Search results" /
   «Результаты поиска») instead of the count label. Resource test covers RU/EN.

Not in scope: showing mode in "Recent searches" (review nit 9) — keep as is.

Verification: Release build `-warnaserror` 0 warnings; test projects run sequentially (ADR §71) with per-project
counts; Desktop.Tests ≤ 90 s; eval SHA-256 unchanged (`eaf99ca8…80da`); regenerate screenshots. Report: per item —
change (file:line) and test names; commands with exit codes.
