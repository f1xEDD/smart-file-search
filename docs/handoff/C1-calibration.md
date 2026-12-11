# Checkpoint C1 — calibration (iteration N of max 3)

User decisions (2026-12-11): up to 3 calibration iterations; P@5 gate replaced by `P@5norm`; regression rule unchanged.
Branch: `feature/c1-calibration` (from main 4564613). The lead reviews metrics after each iteration and decides
whether to continue.

## Part 1 (iteration 1 only). `P@5norm` metric — spec §10 (already updated by the lead)
- `P@5norm` = (number of distinct relevant anchors, grade ≥ 1, found in the top-5 result units) / min(5, |R|);
  |R| = number of grade ≥ 1 judgments of the query. No-answer queries are excluded (as for P@5).
- Add it to `QualityMetrics`, the eval report (overall + per class), `--baseline` deltas, `baseline.json`,
  and the regression gate (> 0.02 drop = red). Raw P@5, P@5 ceiling and Success@5 stay informational.
- Unit tests for P@5norm (|R| < 5, |R| ≥ 5, duplicates counted once, grade-0 ignored).

## Part 2. Calibration
Current baseline (Medium): R@10 0.839, MRR@10 0.892, nDCG@10 0.841, no-answer 5/5; class R@10 exact .917,
morph .944, typo .944, synonym .917; natural-question R@10 .452, negation R@10 .444. Four queries return nothing
at Medium but find the answer at rank 1–3 at Low (natural-question-03/05, negation-01/02).

Goal (§10): R@10 ≥ 0.85; MRR@10 ≥ 0.70; nDCG@10 ≥ 0.65; P@5norm ≥ 0.50; class R@10 exact/morph/typo/synonym ≥ 0.95;
no-answer ≥ 0.80.

**Hard constraints**
- Exact, morph, typo, synonym class metrics and the no-answer rate must not get worse vs baseline (any metric,
  tolerance 0.005). Phrase and technical-id-number must stay at R@10 1.0.
- No query-specific hacks: no rules keyed to corpus words, doc ids or query ids. Every change must be a general rule
  or parameter with a one-line linguistic/IR justification.
- Dictionary changes: only `dictionaries/thesaurus/demo-payments.json` (demo layer), only general-language
  synonyms/related terms that a real user dictionary would contain (e.g. «списать деньги» ↔ «оплата прошла»), and the
  demo must still load with 0 diagnostics. Do not edit corpus texts or qrels.
- No new dependencies, no LLM/ML/network. Stay within NFR-1…3 (bench p95 ≤ 500 ms; index/text ≤ 3).

**Allowed levers** (prefer in this order)
1. Coverage thresholds (`SearchOptions.Low/Medium/HighCoverageThreshold`) and how coverage counts concepts
   (`RankingOptions.UnmatchedConceptWeight`, query-only stop words in `QueryStopWords`).
2. `RankingOptions` weights (incl. `NegationBonusWeight`, `NegationWindowTokens`), match-kind weights.
3. Demo thesaurus entries (see above).
4. Small, general changes in `Search/Ranking/**` or `Search/Query/**` if a lever above cannot express the fix;
   each such change needs unit tests.

**Method per iteration**
- Diagnose the failing queries with `--explain` (feature breakdown) before changing anything.
- Change one coherent set of levers; run eval; record a table: lever → before/after → overall and per-class
  metrics, no-answer, list of queries whose first-relevant rank changed (better/worse).
- If an iteration makes any constrained class worse, revert it and report.
- Do not update `baseline.json` until the lead accepts the final iteration (the lead will tell you in a later
  iteration packet). Keep the eval report JSON of each iteration in the scratch/temp dir and give its path.

## Done when (each iteration)
0 warnings; all tests pass (the quality regression test must pass against the existing baseline, except metrics
that improved — if the gate is one-sided this is automatic); bench run; Windows/Linux determinism re-checked only in
the final iteration. Report: the per-iteration table, remaining failing queries with cause, files changed,
justification for each changed default.
