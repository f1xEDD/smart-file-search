# Handoff State — Smart File Search

**Updated:** 2026-12-10 · **Lead:** Claude (Opus 5.5) · **Mode:** Hybrid / Balanced

## Текущее состояние

- **Phase:** 1 — Search Engine PoC. **Gate G0 пройден** (2026-12-10: Spec 001 и Plan 001 утверждены пользователем).
- **Spec:** `docs/specs/001-smart-file-search-mvp.md` — Approved (2026-12-10).
- **Plan:** `docs/plans/001-implementation-plan.md` — Approved (2026-12-10).
- **Research:** `docs/research/000-phase0-analysis.md`.
- **Git:** `git init -b main` выполнен; remote `origin` = https://github.com/f1xEDD/smart-file-search (private). Коммитов и push пока нет.
  T0 формирует первый коммит в `main` (после приёмки и разрешения пользователя); дальше — ветки `feature/tNN-*`.
- **Код:** T0 в работе у Codex.

## Задачи

| Task | Status | Branch | Notes |
|---|---|---|---|
| T0 | in progress (Codex gpt-6.2-sol, medium) | main (unborn) | Bootstrap + CI |
| T1–T20 | not started | — | см. план |

## Правила, которые нельзя терять

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит и push — только с явного разрешения пользователя. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте. Реальные документы пользователя — только в `local-corpus/` (вне git).
