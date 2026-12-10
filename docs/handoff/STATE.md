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

## Задачи

| Task | Status | Branch | Notes |
|---|---|---|---|
| T0 | done (b9fc7ed, CI green ×3 OS) | main | Bootstrap + CI. Backlog для T19: allowlist проверяет только прямые пакеты |
| T1 | done (1 correction round; independent review 15 findings → all fixed) | feature/t01-core-models → PR | Core models + contracts, 124 tests |
| T2–T20 | not started | — | см. план |

## Правила, которые нельзя терять

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge после принятой задачи — без отдельного вопроса (разрешено 2026-12-10). Force-push — только по разрешению. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте. Реальные документы пользователя — только в `local-corpus/` (вне git).
