# T24 — Continuation + Correction 1 (Lead diagnosis after the user's manual test)

The first T24 run stopped on the usage limit before finishing (answer model comparison, performance table, report).
Finish those items from `T24-task.md` AND apply the fixes below. Same rules as `T24-task.md` (no docs edits, no
commit, file-access/privacy rules, no new packages, lexical eval hash without models unchanged:
`84a4245b76b94c4745dd05d95228c1fb44f7d0128bdb6a79a32f5232795b5163`). Build + all four test projects once at the end.

## Manual test result (real document, not available to you)

Question «Как создать карточку нарушения?» in Smart mode with vectors built: the list is identical to lexical — no
«Найдено по смыслу» result in the top 20; the answer is «ответа нет». The target section shares no content words with
the question ("completing a monitoring task with recording a violation"), while ~20 other sections share the generic
words «создать»/«карточка».

## Root causes (Lead analysis of `HybridSearchEngine.cs`)

- **Fusion weight.** `RankConstant = 8`, `SemanticWeight = 0.35`: a semantic-only rank-1 hit scores 0.35/9 ≈ 0.039, below
  lexical rank ~16 (1/25 = 0.04). With ≥ 20 lexical hits on generic words, semantic results can never enter the top 10.
  The synthetic paraphrase set passed only because paraphrase queries had few lexical hits — it has no lexical
  distractors.
- **Absolute similarity threshold** 0.45 for questions is close to the observed true-positive cosine (≈ 0.47): real
  documents may fall below it.
- **Prefill speed.** a04: 6098-token prompt took ~51 s to the first token on an RX 6800 (Vulkan). That is 10–30× too slow
  for a 4B model; the T21 review noted prompt processing in 64-token batches. Check `BatchSize`/`UBatchSize`
  (context and executor), flash attention, and that all layers are offloaded.

## Fixes

1. **Hard paraphrase class with lexical distractors.** Extend the synthetic paraphrase set (≥ 8 RU+EN queries) where
   ≥ 10 distractor sections share the question's generic words (e.g. "create", "card") and the target shares none
   (synthetic analogue: «Как создать карточку <X>?» vs target «Завершение задачи с фиксацией <X>»). Target in top 5 for
   ≥ 80 % of these; this class drives the calibration.
2. **Fusion for questions.** Recalibrate for natural questions: semantic weight comparable to lexical (e.g. RRF with
   equal weights and k ≈ 60, or a normalized score mix), possibly down-weighting lexical hits that match only
   generic/low-IDF query words. Keyword queries keep the strong lexical preference. Acceptance: hard paraphrase ≥ 80 %
   top 5, other classes not below the lexical baseline by more than 0.01 (exact, typo, technical-id: no drop).
3. **Threshold.** Replace the absolute cosine threshold for questions by a relative rule (e.g. top-K plus a margin from
   the best score, with a low absolute floor ≈ 0.30), calibrated on no-answer queries (keep ≥ 7/8 correct no-answer).
4. **Answer context mix.** For answers, guarantee semantic coverage: build the top-10 context from the fused list but
   reserve at least 4 slots for the best semantic hits not already included.
5. **Prefill speed.** Find and fix the slow prompt processing (batch sizes, offload, flash attention). Target on Vulkan:
   a 6000-token prompt reaches the first token in ≤ 3 s; warm p95 ≤ 10 s. Report before/after for a02/a04.
6. **Diagnostic CLI for the Lead.** `sfs search <file> <query> --semantic-only --json` (top-N by cosine with similarity
   values) and `--explain` showing lexical rank, semantic rank and similarity per result. No text in logs.
7. **Finish T24 leftovers.** Answer model comparison Qwen3-4B vs Qwen3.5-4B on the new hybrid retrieval (switch default to
   Qwen3.5-4B if not worse, ADR §110); performance table (1500-page vector build GPU/strict CPU, memory, Smart p95);
   complete `artifacts/t24/report.md`.
