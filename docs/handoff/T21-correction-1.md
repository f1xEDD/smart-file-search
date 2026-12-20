# T21–T23 — Correction 1 (review: ACCEPT WITH MINOR FIXES)

Same rules as `T21-task.md` (no docs edits, no commit, privacy/file-access rules, approved packages only, eval hash
unchanged). Run the Release build and all four test projects once at the end. Then re-run `sfs answer-eval` with the
real model (already in `models/`) on Vulkan and on CPU and update `artifacts/t21/report.md` + `answer-eval.json`.
New decision: ADR §105.

1. **major — CPU path uses the GPU.** `NativeAnswerModel.cs:76,170,193-200`: `Devices = []` lets llama.cpp pick GPUs;
   `OpOffload` default offloads prefill. For CPU mode/fallback pass the CPU device explicitly, `OpOffload = false`,
   `NoKqvOffload = true`. Test (unit, on parameters builder) that CPU mode never yields GPU devices/offload.
2. **major — NFR-A2 measurement (ADR §105).** Reuse the context between questions (clear KV cache) instead of a new
   8192-token context per question (`NativeAnswerModel.cs:93`). `answer-eval`: report warm-up (first load) separately;
   p50/p95 over warm questions = search + generation; also report generation-only p95.
3. **minor — grouped citations.** `AnswerText.cs:53`: normalise `[1, 7]`, `[1,7]`, `[2-3]`, `[2–3]` to individual
   `[n]` before validation; invalid ones dropped and counted. Tests.
4. **minor — NO_ANSWER anywhere.** `AnswerText.cs:9`: marker anywhere + no valid citations → NoAnswer; with valid
   citations → strip the marker. Tests.
5. **minor — LoadFailed sticky.** `LlamaAnswerGenerator.cs:56-59,239-247`: retry load after a cooldown (e.g. 60 s, via
   `TimeProvider`) or when Settings is opened. Test.
6. **minor — A-8 unload.** Turning the setting off unloads the model immediately (add an internal/public unload path
   through `IAnswerService`). Test.
7. **minor — layer probing reloads.** `NativeAnswerModel.cs:44-66`: avoid reloading full weights ~6 times; keep the
   successful attempt or estimate layers from device free memory. Test on the decision logic.
8. **minor — sensitivity.** `AnswerService.cs:70`: use the sensitivity currently selected in the toolbar (pass it
   through `AskAsync`, additive). Desktop test.
9. **minor — T19 UNC tests.** `DocumentInputTests.cs:153`, `SearchResultsTests.Preview.cs:543`: use an existing UNC
   target (`\\localhost\<drive>$\<temp file>`, Skip if admin share unavailable) or a fake file probe so the flow test
   fails if the flow stops using `LocalPath`.
10. **minor — internal default members.** `IDocumentIndexWriter.cs:17`, `IDocumentFormatDetector.cs:10`: test (e.g.
    `GetInterfaceMap`) that the real implementations override the members.
11. **minor — test gaps.** New `AskAsync` cancels the previous one (service level); `Dispose` during generation;
    LoadFailed/ModelUnavailable arriving mid-session in Desktop; `<|` escaping in the prompt (`NativeAnswerModel.cs:151`).
12. **nits.** Move new package IDs from `DependencyPolicyTests.cs:29-30` into `config/allowed-packages.txt`; model size
    bounds configurable (ADR §97); align `Microsoft.Extensions.*` pins to one major where possible without breaking
    the build; extend the static network-API scan to `LLamaSharp.dll` and `Microsoft.Extensions.AI.Abstractions.dll`
    (report findings; fail only on actual HTTP/socket usage in our code paths — if LLamaSharp contains such APIs,
    report rather than suppress).

## Additional items after the user's manual test (2026-12-21) — ADR §106–§108

Context: real-document test (not available to you). Question of the form "How to create a <X> card?" where the key
term X is very frequent in the document: Smart search ranked fragments about other cards/creation of other objects
above the section about creating the X card, so the answer was "no answer". Reproduce with SYNTHETIC data only.

13. **Ranking (ADR §106).** (a) concept weight floor `max(IDF, 0.5)`; (b) proximity bonus for adjacent query concepts
    within a ≤ 3-token window in body or heading. Calibrate on `eval`. Acceptance: no `eval` metric (overall and per
    class) below the current `baseline.json`; a new synthetic regression test (RU: frequent term «нарушение» in many
    sections; competing sections «Создание задачи мониторинга», «Карточка запроса»; target section «Создание карточки
    нарушения»; query «Как создать карточку нарушения?») puts the target first. Also an EN analogue. Then update
    `tests/quality/baseline.json`, report the old/new metrics table and the new eval SHA-256. This replaces the
    "eval hash unchanged" rule for this correction only.
14. **Answer context (ADR §107).** Top-10 fragments, fragment budget ≈ 6000 tokens in the 8192 window, answer ≤ 400;
    trim each fragment around its highlights (keep the heading line), not from the start. Tests.
15. **No-answer explanation (ADR §108).** On NoAnswer show which fragments were searched ([1]…[N] links to preview)
    and the hint «Попробуйте переформулировать вопрос» / "Try rephrasing the question". Desktop tests RU/EN.

Re-run `answer-eval` (Vulkan + strict CPU) after all items and report the before/after.
