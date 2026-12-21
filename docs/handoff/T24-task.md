# T24 — Hybrid semantic search + answer model switch (spec 003)

Risk H. Read first: `docs/specs/003-hybrid-semantic-search.md`, ADR §106–§110 (and §90–§105 for the answer engine),
`AGENTS.md`. Branch `feature/t24-hybrid-search` (checked out). Do not edit `docs/**`, do not commit. One package:
run the Release build and all four test projects once at the end (iterate only on failures).

## Rules

- File access: you MAY read your own agent skill/instruction files, the .NET SDK, NuGet caches and temp dirs. You must
  NOT open `local-corpus/`, the user's Desktop/Documents/Downloads, or any user document files. Synthetic data only.
- No document/query/answer text in logs or errors. Product code never downloads models.
- No new NuGet packages (allowlist unchanged — LLamaSharp already supports embeddings). If something is missing in
  LLamaSharp 1.1.2 (e.g. an architecture is unsupported), stop and report; do not vendor native code.
- For evaluation only you may download into gitignored `models/`: Qwen3-Embedding-0.6B GGUF (Q8_0 or best available),
  bge-m3 GGUF (Q8_0 or F16), Qwen3.5-4B GGUF Q4_K_M (public, Apache 2.0/MIT). Prefer official or well-known quantizers;
  record source URLs and SHA-256 in the report.

## 1. Embeddings (Answers project or a sibling `Embeddings` area; depends only on Core)

- `IEmbeddingGenerator`: batch embed fragments (heading path + text, truncated to the model limit), embed query
  (Qwen3-Embedding query instruction prefix; documents without prefix), L2-normalized float vectors. Same resource
  policy as the answer engine: GPU (Vulkan) with strict CPU fallback, thread limit, lazy load, idle unload; one
  model loaded at a time is not required, but memory must be reported.
- Model discovery like the answer model (`models/<configured name>`, status Ready/Missing/Invalid/LoadFailed).

## 2. Vector store and background indexing

- Per-document vector file next to the index (versioned header: schema, model id, dimension, fragment count,
  checksum); store float16 or int8 with scale; load into memory for search; brute-force cosine with SIMD
  (`System.Numerics.Tensors` is already in the closure — `TensorPrimitives`).
- Build in the background after the lexical index; progress reported through the existing indexing progress API
  (additive); cancellable; resume/rebuild on model or schema change; document deletion removes the file.
- Lexical search must not wait for vectors.

## 3. Hybrid search (Smart mode only)

- Lexical results + semantic top-50 → Reciprocal Rank Fusion (k and weights calibrated on `eval`). Exact mode
  unchanged. Semantic-only results: flag in the result DTO (additive), no highlights, explanation line
  «Найдено по смыслу» / "Found by meaning"; Desktop marker in the row (RU/EN, Light/Dark).
- Determinism per machine/backend; ties broken by existing order.
- Without the embedding model or with vectors not ready, output is identical to today (the `eval` hash
  `84a4245b76b94c4745dd05d95228c1fb44f7d0128bdb6a79a32f5232795b5163` must hold when run without the model).

## 4. Quality evaluation

- Add a paraphrase class to the synthetic corpus/eval (≥ 15 RU+EN queries sharing no content words with the target
  fragment, including a synthetic analogue of "how to create a <X> card" where the document only describes
  "completing a task with recording a <X>"). Eval with the embedding model is an opt-in mode (`--embedding-model`)
  producing a separate baseline file (`baseline.hybrid.json`); the default eval stays lexical (hash above).
- Targets (spec 003 §4): paraphrase R@10 ≥ 0.8; other metrics/classes not lower than the lexical baseline by more
  than 0.01 (exact, typo, codes: no drop). Compare Qwen3-Embedding-0.6B vs bge-m3 and pick the default by these
  metrics + speed + memory; report the table.

## 5. Answer model switch and latency

- Default answer model → Qwen3.5-4B Q4_K_M with thinking disabled (chat template flag or `/no_think` equivalent;
  verify no `<think>` content reaches the user). Compare with Qwen3-4B on `answer-eval` (hybrid retrieval, top-10):
  supported ≥ 0.85, no-answer ≥ 0.8, invalid citations 0. If Qwen3.5-4B is worse than Qwen3-4B, keep Qwen3-4B as
  default and report.
- Investigate and fix the T21 latency outliers (`answer-eval` cases a02 ≈ 11 s and a04 ≈ 53 s on Vulkan with first
  text after ~51 s; CLI `ask` ≈ 53 s cold). Report root cause. Target: warm p95 on GPU ≤ 10 s; report cold start
  separately.

## 6. Performance

Synthetic 1500-page PDF: vector build time GPU and strict CPU (targets ≤ 3 min / ≤ 20 min), vector memory per document
(≤ 200 MB), Smart search p95 with vectors (≤ 500 ms), UI responsive during the build.

## Tests

Unit/integration with a fake `IEmbeddingGenerator` (deterministic vectors): RRF fusion, semantic-only flag,
vector file format/versioning/corruption, background build + cancellation + rebuild on model change, deletion,
lexical-only fallback, Desktop marker and progress RU/EN. Real-model tests only with env vars
(`SFS_ANSWER_MODEL`, `SFS_EMBEDDING_MODEL`), otherwise Skip.

## Report

`artifacts/t24/report.md`: files changed, design notes, model sources + SHA-256, embedding comparison table, eval
(lexical hash unchanged; hybrid metrics per class), answer-eval comparison (Qwen3-4B vs Qwen3.5-4B), latency root
cause, performance table, test counts incl. skipped, open questions.
