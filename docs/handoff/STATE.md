# Handoff State — Smart File Search

**Updated:** 2026-12-10 · **Lead:** Claude (Opus 5.5) · **Mode:** Hybrid / Balanced

## Текущее состояние

- **Phase:** 1 — Search Engine PoC. **Gate G0 пройден** (2026-12-10: Spec 001 и Plan 001 утверждены пользователем).
- **Spec:** `docs/specs/001-smart-file-search-mvp.md` — Approved (2026-12-10).
- **Plan:** `docs/plans/001-implementation-plan.md` — Approved (2026-12-10).
- **Research:** `docs/research/000-phase0-analysis.md`.
- **Git:** `git init -b main` выполнен; remote `origin` = https://github.com/f1xEDD/smart-file-search (private). `main` = b9fc7ed (T0), CI run 48551362378 зелёный на windows/ubuntu/macos.
  Дальше — ветки `feature/tNN-*`.
- **Код:** T0 и T1 приняты. Контракты Core заморожены — решения в `docs/adr/0001-core-contract-decisions.md`.

## Текущее (после перезапуска T3 Code)

- worktree-изоляция и PR-watch работают. `pull_request_merge` не видит remote — merge через `gh pr merge`.
- main = 4c8fd3f (T0, T1, T2, T3 слиты).

## Задачи

| Task | Status | Branch | Notes |
|---|---|---|---|
| T0 | done (b9fc7ed, CI green ×3 OS) | main | Bootstrap + CI. Backlog для T19: allowlist проверяет только прямые пакеты |
| T1 | done (1 correction round; independent review 15 findings → all fixed) | feature/t01-core-models → PR | Core models + contracts, 124 tests |
| T1 PR | merged (#1 → main 9925f2a) | — | |
| T3 | review done (0 BLOCKER/5 MAJOR/7 MINOR) → done, PR #2 merged (67c0394) | main | 199 tests; 1500 pages 14.5 s |
| T2 | done, PR #3 merged (main 4c8fd3f; 249 tests, AnalyzerVersion 2); backlog: вызвать AnalysisDictionaries.Preload() при старте CLI/Desktop (T9/T16) | feature/t02-text-analysis | 147 tests; spec §5.1 уточнён (ISO 9001) |
| T4 | correction round 1 done (fa55dc8 + merge main 504a4c9; 360 tests) → PR #4, merge после CI. Известное: документ только из заголовков даёт 0 фрагментов | feature/t04-fragmenter (worktree C:/Users/Arthas/.t3/worktrees/scratch/t3-8dd2fda2-048f128ef0fd4546/...) | |
| T6 | implementation in progress (Codex medium, shared checkout; packet docs/handoff/T06-task.md, демо-словарь задан Lead) | feature/t06-thesaurus | |
| T5, T7–T20 | not started | — | T5 ждёт T4 |

## Правила, которые нельзя терять

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge после принятой задачи — без отдельного вопроса (разрешено 2026-12-10). Force-push — только по разрешению. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте. Реальные документы пользователя — только в `local-corpus/` (вне git).
