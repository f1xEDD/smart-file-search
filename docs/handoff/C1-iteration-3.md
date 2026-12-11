# Checkpoint C1 — calibration iteration 3 of 3 (final)

Branch `feature/c1-calibration`, uncommitted iteration-2 work in the tree (A1–A4, Bm25Weight 0.20,
UnmatchedConceptWeight 0.50, demo synonym group, exact-01 regrade). Constraints of `C1-calibration.md` remain.
Do not edit `docs/**`; do not commit. Synthetic data only.

Open §10 targets: class R@10 morph 0.944 (`morph-04`) and typo 0.944 (`typo-05`) < 0.95. Both causes are general
expansion gaps, so fix them as general rules (lever 4: small changes in `Search/Query/**` with unit tests).

## B1. Abbreviation relations work in both directions — [D] ADR §28
Today an abbreviation relation expands only abbreviation → full name. A query with the full (multi-word) name must
also match a passage that uses only the abbreviation. Rule: for `type: abbreviation`, the full-name → abbreviation
direction is added with the abbreviation weight (0.8); the multi-word full name is grouped as one concept the same
way thesaurus multi-word terms are (ADR §18: Smart mode only, Exact ignores the thesaurus). Inflected/plural
forms of the full name must still match (lemma-based multi-word lookup as for synonyms).
Tests: full name (singular and plural) → abbreviation passage found; abbreviation → full name unchanged; Exact mode
unaffected; budgets (ADR §17) respected.

## B2. Typo-corrected forms get thesaurus/translation expansion — [D] ADR §29
Today the typo stage and thesaurus stage are independent, so `термнал` → `терминал` is never translated to
`terminal`. Rule: after a typo correction, the corrected form is looked up in the thesaurus once (no further typo
correction of thesaurus outputs); the expansion weight is `typo weight × relation weight` (e.g. 0.6 × 0.75 = 0.45).
Only the best correction(s) already chosen by the typo stage are expanded; budgets per concept/query apply.
Tests: typo + translation found; weight is the product; no chain beyond one hop; budgets hold.

## B3. Re-measure
Report the table as before (lever → before/after, overall + per class, no-answer, rank changes, distractors above
answer). Hard constraints unchanged: no regression in exact/morph/typo/synonym/phrase/technical-id/no-answer and
different-meaning (tolerance 0.005). 3 sequential bench runs (p95 must stay ≤ 500 ms; report).

## Done when
0 warnings; all tests pass. If all §10 targets are met: regenerate `baseline.json` (incl. P@5norm and per-query
ranks) and verify Windows/Linux byte-identical eval JSON in Docker (`mcr.microsoft.com/dotnet/sdk:10.0`). If a
target is still missed: do not change the baseline; report the exact remaining gap and cause.
