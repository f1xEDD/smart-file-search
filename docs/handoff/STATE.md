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

## Пауза (2026-12-10) — все агенты завершены, можно перезапускать T3 Code

Порядок продолжения:
1. Проверить worktree-изоляцию (`delegate_task isolation:worktree`) и `watch_pull_request` (gh в окружении T3).
2. T3: дельта-ревью коммита 2c9a0e3 (Lead) → PR feature/t03-pdf-extractor → merge после зелёного CI.
   Ветка T3 также содержит docs-коммит e37fbf2 (уточнения spec §5.1/§7, пакеты T02/T03, STATE).
3. T2: после merge T3 влить main в feature/t02-text-analysis (нужен docs/handoff/T02-correction-1.md и spec) →
   отправить пакет T02-correction-1 в Codex → дельта-ревью → PR → merge.
4. T4 (fragmenter) — пакет в истории сессии; переписать из плана T4 + ADR 0001 (items 1, 11).

## Задачи

| Task | Status | Branch | Notes |
|---|---|---|---|
| T0 | done (b9fc7ed, CI green ×3 OS) | main | Bootstrap + CI. Backlog для T19: allowlist проверяет только прямые пакеты |
| T1 | done (1 correction round; independent review 15 findings → all fixed) | feature/t01-core-models → PR | Core models + contracts, 124 tests |
| T1 PR | merged (#1 → main 9925f2a) | — | |
| T3 | review done (0 BLOCKER/5 MAJOR/7 MINOR) → correction round 1 DONE (2c9a0e3, 199 tests, 1500 pages 14.5 s) → нужен дельта-ревью Lead | feature/t03-pdf-extractor (pushed, no PR) | |
| T2 | 9c404d1 (pushed, no PR); review done (4 MAJOR/10 MINOR) → correction round 1 READY TO SEND: docs/handoff/T02-correction-1.md (needs checkout on feature/t02-text-analysis) | feature/t02-text-analysis | 147 tests; spec §5.1 уточнён (ISO 9001) |
| T4 | queued | — | worktree-изоляция T3 не работает: PermissionDenied на symlink (Windows). Параллельная работа — после включения Developer Mode |
| T5–T20 | not started | — | см. план |

## Правила, которые нельзя терять

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge после принятой задачи — без отдельного вопроса (разрешено 2026-12-10). Force-push — только по разрешению. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте. Реальные документы пользователя — только в `local-corpus/` (вне git).
