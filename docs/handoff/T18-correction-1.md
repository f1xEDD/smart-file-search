# T18 — correction 1 (spec 001, T18)

Independent review verdict: ACCEPT WITH MINOR FIXES. Lead verification: Release build 0 warnings; Unit 590,
Integration 220, Desktop 97, Quality 13 — all passed; eval SHA-256 unchanged. Fix the items below in the same working
tree (no commit). Rules of `docs/handoff/T18-task.md` still apply (allowed paths, no `docs/**` edits, synthetic data
only, never open `local-corpus/` or files outside the repository).

1. **Preview does not bring the main passage into view** (`SearchResultsView.axaml.cs` ~20–26, called from
   `MainWindow.axaml.cs` ~65–68). Bringing a 1×1 point into view leaves the main passage at the bottom edge when the
   previous neighbour is taller than the viewport (real fragments reach ~2 500 chars; stacked 960 px layout has a short
   preview). Scroll so the main passage's top aligns with the viewport top (on selection, on each step and after
   neighbours load). Headless test with a long previous fragment in both layouts: main passage top is inside the
   viewport and at (or near) its top.
2. **Stepping back onto the result's own fragment** (`MainWindowViewModel.Preview.cs` ~53–59). If the stepped-to
   `FragmentId` belongs to `SelectedResult.Result.FragmentIds`, restore the result view (highlights, no "Back to
   result") instead of a stepped view (ADR §80). Update the real-services test that currently asserts the opposite;
   add a merged-result case ([3,4]).
3. **Alt+←/→ steals text-box word navigation** (`MainWindow.axaml.cs` ~111–119). Do not handle fragment stepping when
   focus is in a `TextBox` (macOS ⌥←/→ moves by word). Test: focus in search box + Alt+→ → preview unchanged.
4. **`IndexNotReady`/`IndexUnavailable` from a neighbour read is silent** (`MainWindowViewModel.Preview.cs` ~129). On
   `IndexNotReady`, refresh the document state and show the same reindex banner as search (§76); on
   `IndexUnavailable`, keep the main text and do not show neighbours (no extra banner). Tests for both.
5. **Test gaps** (`SearchResultsTests.Preview.cs`): stepped/neighbour state resets on a new search response, document
   switch and reindex; §83 tooltip when the query's document was deleted; a burst of Alt+→ presses without waiting for
   loads ends in a consistent state without exceptions (keep the latency criterion p95 ≤ 100 ms, max ≤ 250 ms).
6. **G4 screenshots: history leaks between variants** (`SearchResultsTests.G4.cs` ~40–47). Clear history per
   theme/language variant; seed recent queries in that variant's language, including one exact-mode query so the
   "Exact" tag is visible.
7. **Copy line breaks** (`MainWindowViewModel.Preview.cs` ~173). Use `Environment.NewLine` for the payload separators
   and normalise line breaks inside the copied text to it; update tests.
8. **API doc** (`IFragmentService.cs` ~22). Document in XML doc that cancellation throws `OperationCanceledException`
   (unlike `ISearchService`, which returns `Cancelled`).

Verification: Release build `-warnaserror` 0 warnings; test projects run sequentially (ADR §71) with per-project
counts; Desktop.Tests ≤ 90 s; eval SHA-256 unchanged (`eaf99ca8…80da`); regenerate G4 screenshots. Report: per item —
change (file:line) and test names; commands with exit codes.
