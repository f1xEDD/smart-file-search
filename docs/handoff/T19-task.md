# T19 — Optimization, security/privacy audit, final quality check (spec 001, T19)

Risk H (touches DocumentProcessing and Search). Spec NFR-1…NFR-7, NFR-9, §7 (edge cases), §10 (quality thresholds),
§12 (deferred). Decisions: ADR §85–§89 (read first); earlier decisions stay in force. Branch
`feature/t19-hardening` (created from main). Do not edit `docs/**`, do not commit. Offline, no AI/ML, no new packages
(if a package seems necessary, stop and report). Never open or reference `local-corpus/` or files outside the
repository. Synthetic test data only (generate files in tests or under `artifacts/`, not committed).

## Allowed paths

- All `src/**` and `tests/**`. Core: only the additive `ConceptMatch` heading flag (§86). Do not change ranking
  weights, features or scoring (§87). Public CLI options and JSON stay backward compatible (additive fields only).
- Reports go to `artifacts/t19/` (not committed).

## 1. Performance check (§85)

Generate a synthetic PDF ≥ 1500 pages (~750k words) with the existing tooling (`PdfBenchmark` or test generators).
Measure and report: indexing time and peak working set (NFR-2), index size vs extracted text (NFR-3), reopen of an
unchanged document (NFR-4), warm Smart search p95 over ≥ 50 queries (NFR-1), determinism of order and scores
(NFR-7). Profile indexing and search (e.g. `dotnet-counters`/`Stopwatch` sections — no new packages). Optimize only
NFR violations or clear hotspots; every optimization keeps eval metrics identical and has a test. Report a table
"NFR → target → measured → status" with machine info.

## 2. Heading-only match (§86)

Add the flag to `ConceptMatch` (default `false`), set it in Search for heading matches, expose it in CLI JSON
(additive). Desktop: "in heading" marker in the explanation row; for a result with zero highlights a line "Query words
found in the section heading" / «Слова запроса найдены в заголовке раздела» above the snippet. Tests: Search unit test
on a synthetic fragment where the term occurs only in the heading; Desktop presentation tests RU/EN; contrast unchanged.

## 3. Concept weights research (§87) — report only

Reproduce on synthetic text the pattern "frequent key term gets lower contribution than a rarer generic term"
(e.g. a document where «нарушение» is frequent and «создание» rare). Report current per-concept contributions,
2–3 candidate adjustments with their eval metrics (all classes) computed on a throwaway local branch of the code or
via a test-only switch that is NOT left in the final code. Final code: no ranking change.

## 4. Security and privacy audit (§88)

Audit and fix with tests (synthetic files):
- No network: no HTTP/socket/telemetry APIs in `src/**` (static test scanning referenced assemblies/types if not
  already covered); dependency allowlist test stays green.
- Writes only to the data directory and temp files; temp files cleaned on success, failure and cancellation.
- Logs, exceptions surfaced to UI/CLI and crash paths contain no document text or query text (paths allowed).
- DOCX: zip bomb (ratio and absolute size), huge parts, external relationships/attached templates not loaded, XML
  with DTD/external entities rejected, malformed packages → localized error, no crash.
- PDF: encrypted, corrupted xref, extremely large/nested objects, huge pages count with tiny content, image-only
  pages; bounded memory/time or clean failure.
- TXT/MD: very long lines, binary content, mixed/unknown encodings, BOMs, NUL bytes.
- Paths: long paths, Unicode, symlinks/junctions to the data directory, read-only/missing files.
Report each item: status (ok / fixed / deferred), evidence (test name or file:line).

## 5. Verification

- `dotnet build SmartFileSearch.slnx -warnaserror -c Release` 0 warnings; test projects sequentially (ADR §71) with
  per-project counts; Desktop.Tests ≤ 90 s.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json`: all numeric metrics identical to
  `main` (show a diff of numbers); byte differences allowed only from the additive field (§89).
- Report: files changed; ADR §85–§89 mapping (file:line + test names); performance table; weights research summary;
  audit table; deviations; commands with exit codes; artifact paths.
