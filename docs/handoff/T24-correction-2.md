# T24 — Correction 2 (Opus review: REJECT, narrow) + Lead private check

Same rules as `T24-task.md` / `T24-correction-1.md` (no docs edits, no commit, privacy/file-access rules, no new
packages, lexical eval hash without models unchanged `84a4245b76b94c4745dd05d95228c1fb44f7d0128bdb6a79a32f5232795b5163`).
Build + all four test projects once at the end. This is the last allowed fix iteration for T24 (max 3 per review cycle).

## Lead private check on the real document (content not available to you)

Question of the form «Как создать карточку <X>?», target section «Завершение задачи … с фиксацией <X>»:
raw cosine rank (`--semantic-only`) of the target = 36; hybrid rank = 39; the semantic top-10 is dominated by
"<object> card description" sections (the embedding model latches onto «карточка»). The answer is still acceptable
thanks to neighbouring sections, but retrieval of the true target failed. Rephrasing «Как зафиксировать <X>?» → target
at cosine rank 9. Answer latency ~10 s cold in CLI (was 53 s).

## Fixes

1. **M1 — generic penalty.** `HybridSearchEngine.cs:137-146,182`: apply the penalty to the lexical contribution only;
   decide "generic/low-IDF" from index document frequency (consistent with the §106 IDF floor), not from the share of
   the result list. Add hard fixtures with mixed generic-word distributions (50–70 %, not 100 %) and a target that
   shares one common concept with the question (e.g. the X term itself is frequent). Targets: hard-paraphrase ≥ 80 %
   top 5 on the extended set.
2. **Reranker (ADR §111).** For question queries only, evaluate a cross-encoder reranker (Qwen3-Reranker-0.6B GGUF;
   you may download it into gitignored `models/` for evaluation) over fused top-30…50 candidates via LLamaSharp
   (rank pooling). Adopt only if hard-paraphrase and paraphrase improve and no other class drops (> 0.01; exact, typo,
   technical-id: no drop); GPU latency ≤ 1.5 s for 30 candidates, CPU reported. Same resource policy (lazy load, idle
   unload, strict CPU, single inference at a time). Missing reranker model → fused order. Report with and without.
   Expose `--rerank-model` in CLI eval/search/ask for the Lead's private check.
3. **M2 — CPU vector build.** Benchmark with unique text (generator with unique fragments or reuse disabled for
   `bench`). Tune context/batch/threads (see minor 1). Report GPU and strict-CPU time for 1500 unique pages. If CPU
   cannot reach ≤ 20 min, report the best achievable and the trade-off; do not hide it.
4. **Minor 1 — embedding KV size.** `LlamaEmbeddingGenerator.cs:229,243`: reduce context (e.g. 4 × 512/1024), report
   RAM and VRAM.
5. **Minor 2 — model identity.** `LlamaEmbeddingGenerator.cs:168`: content-based id (size + hash of GGUF header/
   metadata), not the absolute path. Same for the answer/reranker models if applicable.
6. **Minor 3 — no-answer floor.** Re-check the 0.33 floor with a held-out synthetic no-answer set (not the calibration
   set); report margin.
7. **Minor 4 — CLI build abandon.** `SfsCli.cs:125`: start the semantic build only when the command waits for it.
8. **Minor 5 — cold model in search.** Warm up the embedding model when vectors are ready; query embeddings take
   priority over build batches; keystroke cancellation must not cancel the model load itself.
9. **Minor 6 — corrupt vectors.bin.** Negative cache per (generation, model) + trigger rebuild.
10. **Minor 7 — tests.** Distinct vectors in `IndexAsync_RepeatedInputsAcrossBatches…`; `Fuse_*` with real concept
    counts (complete matches never penalised; target sharing a common concept); `PublishVectorFileAsync` false on
    lexical rebuild; truncated/over-length `vectors.bin`; search concurrent with publish; unclosed `<think>`.
11. **Nits.** Escape `<think>`/`</think>` and other special tokens from document text in prompts; strip non-think
    special tokens from output; `TensorPrimitives.ConvertToSingle`/`Dot` in `VectorIndexFile`; clean stale
    `.vectors-*.tmp`; note Flash Attention off is Vulkan-only (keep, document in report); `IsQuestion` — only `?` or
    question word followed by ≥ 2 more words; semantic-only tier from similarity, not fixed Medium.

Update `artifacts/t24/report.md` (with/without reranker tables, CPU unique-text benchmark, memory incl. VRAM).

## User request added 2026-12-21

12. **Longer answers + setting.** Today: prompt «не более 120 слов» (`AnswerPromptBuilder.cs:31,35`), `AnswerTokens = 400`
    (`NativeAnswerModel.cs:16`). Add setting «Длина ответа»: «Кратко» (≤ 120 words, 400 tokens) / «Подробно»
    (≤ 300 words, structured steps/lists allowed, 1000 tokens); default «Подробно». Context budget stays within the
    8192 window (reduce fragment budget accordingly if needed, keep ≥ 8 fragments). RU/EN resx, persisted additively,
    passed through `IAnswerService`. Report `answer-eval` for both lengths (accuracy, invalid citations, p95).
