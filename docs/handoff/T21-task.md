# T21–T23 — Local answers: engine, answer service, UI (spec 002)

Risk H (new native dependency, new project, UI). Read first: `docs/specs/002-local-answers.md`, ADR §90–§104 in
`docs/adr/0001-core-contract-decisions.md`, `AGENTS.md`. Earlier decisions stay in force. Branch
`feature/t21-local-answers` (already checked out). Do not edit `docs/**`, do not commit.

One package by user decision: implement T21+T22+T23 together, then run the build and all tests **once at the end**
(iterate only on failures). Do not run the full suite after each part.

## Privacy and file access (must keep)

You MAY read your own agent skill/instruction files, the .NET SDK, NuGet caches and temp directories. You must NOT
open `local-corpus/`, the user's Desktop/Documents/Downloads, or any user document files. Synthetic data only.
No document text, query or answer text in logs or error messages (ADR §104).

## Allowed paths

`src/**`, `tests/**`, `Directory.Packages.props`, `SmartFileSearch.slnx`, `.gitignore`, `THIRD-PARTY-NOTICES*`.
Reports → `artifacts/t21/` (not committed). Do not change search ranking, weights or eval output.

## T21 — Engine (`src/SmartFileSearch.Answers`, new project, depends only on Core)

- Packages: `LLamaSharp` + `LLamaSharp.Backend.Cpu` + `LLamaSharp.Backend.Vulkan` (latest stable, same version for
  all, central package management). Add notices (MIT) to `THIRD-PARTY-NOTICES`; add Qwen3 Apache-2.0 notice for the
  model. Only these new packages are allowed; if something else seems necessary, stop and report.
- `IAnswerGenerator` (streaming `IAsyncEnumerable<string>` of text chunks, `CancellationToken`), `LlamaAnswerGenerator`
  implementing ADR §99–§100: lazy load, GPU offload via Vulkan with fallback to CPU, `threads = max(1, physical/2)`
  (configurable), greedy decoding + fixed seed, chat template from GGUF metadata, one generation at a time (new
  request cancels the previous), unload after 10 min idle (use `TimeProvider` for testability).
- Model discovery: `models/<configured file name>` next to the app (configurable path for tests/CLI); validate
  existence, GGUF magic header and size bounds; report `ModelStatus` (Ready / Missing / Invalid / LoadFailed).
- Redirect llama.cpp native logging to our logger with filtering: never log prompt or generated text (§104).
- `models/` in `.gitignore`. Never download models in product code.

## T22 — Answer service (Application public API)

- `IAnswerService.AskAsync(documentId, question, ct)` → stream of `AnswerUpdate` (text chunks, then final
  `AnswerResult`: text, validated citations → fragment ids, flags NoAnswer / Unverified, model status, timings).
- Uses the existing Smart search (top-N = 6) and fragment API; builds the prompt per ADR §98–§99 (numbered fragments
  with "section · location", token budget, trim at sentence boundary, answer language = question language).
- No search results → NoAnswer without calling the model (A-4). `NO_ANSWER` marker → NoAnswer. Citation validation
  per A-5 (drop invalid `[n]`, Unverified if none valid).
- Settings: answers enabled (default on), max threads; persisted with existing JSON settings (additive, backward
  compatible).
- CLI: `sfs ask <file> "<question>" [--model <path>] [--json]` and `sfs answer-eval <set.json> --model <path>`
  (spec 002 §5) producing a report (metrics + p50/p95 timings, peak working set). Create the synthetic set
  `tests/quality/answers.json` (≥ 20 questions RU+EN over the existing synthetic corpus, ≥ 5 no-answer) with expected
  supporting fragment/document references.
- Update the dependency allowlist test to AC-13' and extend the static network-API test to the new project (§103).

## T23 — Desktop UI

- "Answer" block above the results list (follow existing styles/tokens, Light/Dark, RU/EN resx): streaming text,
  clickable `[n]` citations that select the result and open the preview (T18 mechanism), states: generating
  (with Cancel), done, no answer («В документе ответа не найдено» / "No answer found in the document"), unverified
  warning (A-5), error. Hidden when model status ≠ Ready or setting off (A-7, A-8).
- Trigger: Enter in the search box or a «Получить ответ» button; live search must not trigger generation (ADR §101).
  New query or Esc cancels (AC-A4, ≤ 1 s).
- Settings page: toggle «Ответы на вопросы», threads limit, model status line («Модель ответов не установлена» etc.).
- Desktop uses only the Application public API + Core DTOs (dependency test must stay green).

## Tests (fake generator unless stated)

- Prompt building, budget trimming, language selection, citation parsing/validation, NO_ANSWER handling,
  no-results short-circuit, cancellation, single-generation policy, idle unload (fake `TimeProvider`), model status
  (missing / invalid header).
- Desktop headless tests: block states RU/EN, citation click opens preview, Enter triggers / live search does not,
  Esc cancels, hidden without model, UI thread not blocked by a slow fake generator.
- Real-model tests only when env `SFS_ANSWER_MODEL` is set (otherwise `Assert.Skip`).
- T19 test follow-ups: (1) stored-UNC tests in `DocumentInputTests.cs` (~138) and `SearchResultsTests.Preview.cs`
  must fail without the fix (e.g. assert the network-rejection path of `LocalPath` directly); (2) remove or make
  meaningful the dead assertions in `DocumentInputTests.cs:84,87`; (3) replace the downcasts
  `DocumentIndexingService.cs:~318` / `DocumentLibrary.cs:~491` by passing the resolved local path through the
  internal interfaces; (4) cap total `.rels` bytes in DOCX validation (~64 MiB) with a test; (5) accept
  `\\.\Volume{GUID}\` like `\\?\Volume{GUID}\` with a test.

## Optional smoke test with the real model

If network access is available, you may download `Qwen3-4B-Instruct-2507` Q4_K_M GGUF (public, Apache 2.0) into the
gitignored `models/` folder and run `sfs answer-eval` once; put the report in `artifacts/t21/`. If not possible, say so.

## Done criteria and report

`dotnet build SmartFileSearch.slnx -warnaserror -c Release` → 0 warnings; Unit, Integration, Desktop, SearchQuality
tests pass (report skipped counts); `sfs eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json`
output unchanged. Report in `artifacts/t21/report.md`: files changed, package versions, design notes, test counts,
answer-eval results (or why not run), open questions.

## Lead decision (2026-12-20, after the first run)

LLamaSharp 1.1.2 (with matching `Backend.Cpu` / `Backend.Vulkan` 1.1.2) is approved together with its required
transitive packages: CommunityToolkit.HighPerformance, Microsoft.Bcl.AsyncInterfaces, Microsoft.Bcl.Memory,
Microsoft.Extensions.AI.Abstractions, Microsoft.Extensions.Logging.Abstractions (raise to the required version via
central package management), System.Linq.Async, System.Linq.AsyncEnumerable, System.Numerics.Tensors (ADR §103
clarification). List them explicitly in the allowlist test; the test must fail on any other new package, in particular
any `Microsoft.Extensions.AI.*` implementation, OpenAI/Ollama clients or HTTP clients. Do not use
Microsoft.Extensions.AI chat-client implementations; use LLamaSharp's own executor API.

## Lead decision 2 (2026-12-20, after the second run)

The whole required transitive closure of LLamaSharp / Backend.Cpu / Backend.Vulkan 1.1.2 is approved (including
LLamaSharp.Backend.Vulkan.Windows/Linux, System.Interactive.Async, System.Diagnostics.DiagnosticSource and raising
Microsoft.Extensions.*.Abstractions to the required versions via CPM). Do NOT stop again for transitive packages of
these three packages. The allowlist test pins the actual resolved closure and fails by pattern on: Microsoft.Extensions.AI
implementations (anything except `.Abstractions`), `*OpenAI*`, `*Ollama*`, HTTP clients (`Microsoft.Extensions.Http*`,
`*Http*` client packages), `*Telemetry*`, `*ApplicationInsights*`, `OpenTelemetry*`, `Polly*`, `*Grpc*`.
Stop and report only if you need a new top-level package other than the three approved ones.
