# T9 — correction 1 (review cycle 1 of max 3)

Base: current uncommitted T9 work on `feature/t09-cli-quality`. Allowed paths and all constraints of
`T09-task.md` still apply (plus `src/SmartFileSearch.Cli/*.csproj` assets and `tests/SmartFileSearch.IntegrationTests/*.csproj`).
Do not change ranking weights, `docs/**`, or commit.

Lead decisions are marked **[D]** — implement them as stated.

## MAJOR

### M1. Evaluation must be per document (spec §1 Out: no multi-document search)
`CorpusEvaluation` currently merges per-document rankings by score; scores are not comparable across indexes
(own IDF, BM25 normalised by the per-document maximum).
- **[D]** Each answerable query gets an explicit target document: add `"doc": "<corpus id>"` to every query in
  `queries.json` (all judgments of a query must refer to that doc; validation test enforces it). Search runs only in
  that document's index; metrics use that single ranking.
- No-answer queries: keep the current rule — every document must return `NoRelevantResults` (Medium).
- `different-meaning` distractors must live in the **same** document as the answer (e.g. water-treatment:
  pump control terminal vs container/shipping terminal). Same for other classes: grade-0 distractors belong in the
  target document, otherwise they test nothing.

### M2. Corpus must actually exercise fragmentation and in-document ranking
Docs are 7–43 lines; whole documents become 1–3 fragments, so anchor qrels degenerate to document/section qrels and
9 of 11 classes are at ceiling.
- Grow every document to **several pages** (target ≥ 3 pages, ≥ 1500 words; sections ≥ 300 words) so the fragmenter
  splits text into many fragments per document (assert in a test: every corpus doc yields ≥ 8 fragments).
- Topics recur inside a document: near-duplicate passages that differ in the tested aspect (morph form, synonym,
  typo target, negation, numbers/IDs, meaning) so that the answer competes with in-document distractors.
- Multi-column PDF: real flowing text (left column top-to-bottom, then right), with at least 3 anchors whose text
  wraps across a line break in the PDF.
- Table PDF: anchors that are whole rows (e.g. `FLT-602 … Intake filter`) and queries that require row association
  (ID → description / description → ID). If extraction cannot keep row association, record it as a failing query in
  the report — do not hide it.
- Text stays synthetic, deterministic, generated at test time; RU, EN and mixed docs remain.
- Rewrite trivially easy queries: `negation-01` must not be copied verbatim from its anchor; `natural-question`
  must contain ≥ 5 genuinely different targets (max 2 paraphrases of the AC-06 question).

### M3. P@5 and qrels completeness
52/57 queries have exactly one relevant anchor, so P@5 ≤ 0.218 regardless of engine quality.
- **[D]** qrels must list **every** genuinely relevant passage in the target document, graded 1–3 (now possible with
  recurring topics from M2). Do not add artificial/split anchors or count duplicate hits to inflate P@5.
- **[D]** Keep raw P@5 exactly as specified (§10). Additionally compute and report, informational only (not in the
  regression gate yet): `P@5 ceiling` (mean of min(|R|,5)/5) and `Success@5`. The threshold decision is made at
  checkpoint C1 by the user; do not change thresholds.

## MINOR (fix all)
1. nDCG ideal: build the ideal DCG from achievable hit units — if two relevant anchors can only appear in one
   fragment, the ideal must not assume two hits. Simplest acceptable rule: qrels validation fails when two judged
   anchors of one query land in the same fragment of the target doc (then merge them into one judgment with the max
   grade); keep the ideal as is. Update the `Score_OverlappingAnchors…` test accordingly.
2. Anchor validation against **extracted** text: each judged anchor must be found (same normalisation as matching) in
   at least one fragment of its indexed document; failure = data error with query id + anchor.
3. Bench memory: generate the 1500-page PDF before measurement and measure peak working set of indexing only
   (sampling during indexing or a child `sfs` process). Assert NFR-3 index/text ≤ 3 in the test.
4. AC-31: all 50 bench queries must be answerable (fix the `moorring` typo in `PdfBenchmark.cs:17` unless it is an
   intended typo query — then make it findable); assert 50/50 answered; report p95 over answered queries.
5. CLI: final catch-all for unexpected exceptions → message to stderr (no stack trace unless `--verbose`/debug env),
   exit code 1 for input/usage, 2 for document/index/storage failures; document the mapping in code comments.
6. Layering: CLI must not use `Search.Analysis` / `Infrastructure.Storage` directly — expose preload and
   database-in-use handling through Application. The test fixture font must not be shipped in Application/Desktop
   output: PDF generator takes the font path as a parameter; the font is copied only into Cli and test outputs.
7. `CliTests` must not run `dotnet build` at test time: reference the Cli project from IntegrationTests so the solution
   build produces it, then run the built `sfs` assembly with `dotnet <path>`.
8. Determinism across OS: generated PDFs and eval results must be byte/score-identical on Windows and Linux. Verify on
   Linux (Docker `mcr.microsoft.com/dotnet/sdk:10.0`, if Docker is available) before writing `baseline.json`; if not
   available, say so in the report.
9. CLI integration tests for `eval` and `bench`: exit codes, `--json` schema smoke check, `--baseline` delta output.

## SUGG (do these)
- `baseline.json` stores per-query first-relevant rank in addition to class aggregates; the report lists queries whose
  rank worsened (informational).
- Report a "grade-0 distractor ranked above the best relevant hit" count per class.

## Done when
`dotnet build SmartFileSearch.slnx -c Release -warnaserror` = 0 warnings; all tests pass; new `baseline.json` is the
first honest measurement on the new corpus. Final report: same structure as before (metrics overall and per class vs
§10 thresholds incl. P@5 ceiling and Success@5, no-answer, bench, failing queries with rank and cause), plus the
fragment count per corpus document and the Linux determinism result.
