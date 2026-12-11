# T9 — correction 2 (review cycle 2 of max 3)

Base: current uncommitted T9 work (after correction 1) on `feature/t09-cli-quality`. All constraints of
`T09-task.md` / `T09-correction-1.md` still apply. Do not change ranking weights, thresholds, fragmenter/engine code,
`docs/**`; do not commit. Scope is the corpus, qrels, their validation tests, and the small CLI/metric fixes below.

## A (MAJOR). Sections must split into several fragments
Today every section is 335–373 words; with TargetWords 300 and `AbsorbShortTail` (< 200 words tail folded, ≤ 500
words) each section is one fragment, so fragments == headings and top-10 ≈ the whole document.
- Make sections **700–1500 words** of **varied** text (no copied filler blocks; at most ~15% of a document's words may
  be shared with other sections of the same document — add a test that measures it, e.g. by distinct 8-word shingles).
- Place tested passages so that the answer and its contrasting/distractor passage fall into **different fragments
  of the same section** for at least 8 queries (cover natural-question, negation, different-meaning, morph).
- Assert per corpus document (excluding the 1500-page bench doc): ≥ 20 fragments, and ≥ 3 sections that yield ≥ 2
  fragments. Keep page counts reasonable (a doc may grow to ~30 pages; dispense-calibration may stay longer).
- Extend the "two judged anchors in one result unit" validation to results that the assembler would merge
  (overlapping neighbours), not just single fragments.
- Keep all class minimums (≥ 60 queries, 11 classes ≥ 5), the `doc` field, RU/EN/mixed, columns and table rows.

## B (MINOR). Judgments must reflect query intent
- `morph-02` and `word-order-05`: the current grade-0 distractors are legitimately relevant to the literal query.
  Either grade them 1 or reword the queries so the intent excludes them (e.g. "…не передают сигнал"). Prefer
  rewording when the class is meant to test the hard distinction.
- Add missing relevant judgments: `dispense-calibration.txt` "При отсутствии выдачи оператор проверяет датчик
  контейнера" (NQ-01/02, negation-05) and `water-treatment.txt` "The terminal for pump control keeps a record of
  pressure" (typo-05). After rewriting the texts in A, re-audit every query for missing relevant passages and
  over-strict distractors.
- Reword `negation-02` and `negation-04` so they are not near-copies of their anchors.

## C (MINOR). Exit-code mapping
`SfsCli.cs:201` maps every `ArgumentException` to 1. Introduce a dedicated input/usage exception (and an eval-data
error type if needed); map only those to 1. Everything else from document/index/engine → 2. Add a test where an
`ArgumentException` from a lower layer yields 2.

## SUGG (do these)
- `CorpusEvaluation.cs:108`: separate message when a relevant anchor and a grade-0 anchor share a result unit
  ("move the distractor to another fragment"), not "merge at highest grade".
- `QualityMetrics.cs:83`: count a distractor as above the answer also when no relevant hit is in the top 20.
- `PdfBenchmark.cs:95`: `GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();` before taking the starting
  working set.

## Done when
0 warnings; all tests pass; Windows/Linux byte-identical eval JSON (Docker) re-verified; `baseline.json` regenerated as
the first honest measurement on this corpus. Report: metrics overall and per class vs §10 (incl. P@5 ceiling,
Success@5, distractors above answer), no-answer, bench, failing queries (rank and cause), fragment count and
"sections with ≥ 2 fragments" per document, shared-text ratio per document, and how A/B/C/SUGG were addressed.
