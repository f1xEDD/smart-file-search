# Checkpoint C1 — iteration 2 (defect fixes from the local-corpus run + calibration iteration 2 of 3)

Branch `feature/c1-calibration` (HEAD 9da53c4 = iteration 1: P@5norm, UnmatchedConceptWeight 0.83). Constraints of
`C1-calibration.md` remain in force for Part B. Do not edit `docs/**`; do not commit.

**Privacy (hard rule):** the user's real document is NOT available to you and must never be opened, copied or
referenced. Every defect below is described by geometry only; reproduce it with synthetic PDFs generated in tests.

## Part A — extraction defects found on a real 358-page PDF (fix first)

### A1 (MAJOR). Running headers/footers are indexed (violates spec §5: «Повторяющиеся колонтитулы и номера страниц не индексируются»)
`PdfRunningMargins` only considers lines within `band = min(60, 0.08 × height)` of the page edge.
Real document geometry (PDF points, origin bottom-left):
- A4 portrait 595×842 (338 pages) and A4 landscape 842×595 (20 pages) in one file, landscape pages in runs.
- Header: three lines with baselines 44, 50 and 56 pt from the top edge (the 2nd is a short right-aligned
  "Version 18.0"-style line at x≈485 that sits between the other two, so a line builder may merge it).
- Footer: one line with baseline **63 pt from the bottom** ("<Org unit> <Company>, 2026 Страница N").
- Result: the footer is never in the band (63 > 60), and on landscape pages (band 47.6) the third header line and the
  footer are missed too. Snippets and phrase matches then come from page furniture.
Fix:
- Band = `clamp(0.12 × height, 60, 100)` pt (both edges), measured on the line's region, not the baseline only.
- Detection must work across page-size changes (portrait↔landscape run) — compare positions relative to the nearer
  edge (already done) with the existing 5 pt tolerance; a run of ≥ 3 landscape pages must be detected on its own.
- Keep the "≥ 3 of a 5-page window" rule and the digit normalisation.
- Tests: synthetic PDF reproducing the geometry above (mixed orientation, 3-line header incl. a right-aligned
  short line, footer with page number at 63 pt) → no header/footer text in any fragment, no page numbers; body text
  that legitimately sits 70–100 pt from the edge but differs per page is kept.

### A2 (MINOR). Table of contents is indexed as normal text
TOC lines look like `1.1.4 Title text ....................... 29` (dot leaders, trailing page number) and outrank
real sections for title queries.
- **[D]** Lines with a leader of ≥ 5 consecutive dots / `…` / middle dots followed by a page number at line end are
  TOC lines: they are not indexed and never create headings. A page/region whose lines are ≥ 60% TOC lines is skipped
  entirely. Document this as ADR §24 (the lead writes the ADR text; you add a code comment pointing to it).
- Tests: TOC page skipped; a normal sentence containing "..." or a single "....5" is kept.

### A3 (MINOR). Section path inherits a broken bookmark tree
The real PDF's outline nests the numbered chapter `1.1 …` (with all `1.1.x` children) under the unnumbered
front-matter bookmark «Список сокращений» (an authoring error in the source). Every section path then starts with it.
- **[D]** When building section paths from the outline: a bookmark whose title starts with a numeric section number
  (`^\d+(\.\d+)*\s`) is not nested under an ancestor whose title has no section number; it is re-attached to the
  nearest numbered ancestor, or to the root. Letter-numbered appendices (`А.1`, `B.2`) count as numbered.
- Tests for both directions (unnumbered parent with numbered child → promoted; numbered parent kept).

### A4 (MINOR). CLI prints non-ASCII paths as `?` on Windows
Set UTF-8 console output encoding in the CLI at startup (stdout and stderr), without breaking redirected output.
Test: `sfs list` / `index` with a Cyrillic file name round-trips through redirected stdout.

## Part B — calibration iteration 2
Re-run eval after Part A (it may shift numbers; report the A-only delta separately), then calibrate.
Targets still open: class R@10 exact .917, synonym .917, morph .944, typo .944 (goal ≥ .95); negation R@10 .444,
natural-question .595. Levers and hard constraints exactly as in `C1-calibration.md`.

**[D] Qrels correction allowed only for this definitional case:** a query of class `exact` runs in Exact mode; a
judgment whose anchor shares none of the query's exact forms (e.g. `examine` vs `inspect`) is not reachable by
definition — re-grade it to 0 **or** move the query/anchor to the `synonym` class. List every such qrels edit with
reason in the report. No other qrels/corpus edits.

Investigate and report (fix only if a general lever exists):
- `morph-06`: grade-2 passage above the grade-3 answer due to BM25.
- Bench warm-search p95 rose from 86.6 ms to 138.5 ms in iteration 1 — determine whether it is noise (parallel
  load) or caused by the change; report 3 sequential bench runs.

## Done when
0 warnings; all tests pass; eval and bench run. Report: Part A changes + tests; eval A-only delta; iteration-2
table (lever → before/after, overall + per class, no-answer, rank changes); remaining failing queries with cause;
3 bench runs. Do not update `baseline.json` and skip the Linux determinism check unless all §10 targets are met.
