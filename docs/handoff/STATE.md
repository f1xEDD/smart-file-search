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

- **ПАУЗА (2026-12-11, лимит Codex 78% used, окно обновится 14:19):** C1 калибровка — итерация 1 из 3 принята и закоммичена на `feature/c1-calibration` (UnmatchedConceptWeight 1.0→0.83, P@5norm; R@10 0.856, P@5norm 0.839, no-answer 5/5; классы exact/synonym .917, morph/typo .944 < .95; negation R@10 .444, natural-question .595). Следующий шаг по команде пользователя: итерация 2 (пороги coverage / отрицание / демо-тезаурус) + исправление дефектов из локального прогона (колонтитулы индексируются вопреки spec §5, оглавление в выдаче, корень SectionPath «Список сокращений», кодировка консоли CLI). baseline.json не обновлён до финальной итерации.


- worktree-изоляция и PR-watch работают. `pull_request_merge` не видит remote — merge через `gh pr merge`.
- main = fe21e5e (T0–T8 слиты). Shared checkout на feature/t09-cli-quality.

## Задачи

| Task | Status | Branch | Notes |
|---|---|---|---|
| T0 | done (b9fc7ed, CI green ×3 OS) | main | Bootstrap + CI. Backlog для T19: allowlist проверяет только прямые пакеты |
| T1 | done (1 correction round; independent review 15 findings → all fixed) | feature/t01-core-models → PR | Core models + contracts, 124 tests |
| T1 PR | merged (#1 → main 9925f2a) | — | |
| T3 | review done (0 BLOCKER/5 MAJOR/7 MINOR) → done, PR #2 merged (67c0394) | main | 199 tests; 1500 pages 14.5 s |
| T2 | done, PR #3 merged (main 4c8fd3f; 249 tests, AnalyzerVersion 2); backlog: вызвать AnalysisDictionaries.Preload() при старте CLI/Desktop (T9/T16) | feature/t02-text-analysis | 147 tests; spec §5.1 уточнён (ISO 9001) |
| T4 | done, PR #4 merged (main 0888685; 360 tests). Известное: документ только из заголовков даёт 0 фрагментов | feature/t04-fragmenter (worktree C:/Users/Arthas/.t3/worktrees/scratch/t3-8dd2fda2-048f128ef0fd4546/...) | |
| T6 | review d0a8ae0: 0 BLOCKER/3 MAJOR/6 MINOR → done, PR #5 merged (main f6a2fc9; демо без диагностик). Handoff T7/T8: маркеры отрицания сравнивать по лемме; кэшировать ThesaurusIndex по снимку | feature/t06-thesaurus | |
| T5 | implemented c7d13cb (379 tests; 1500 pages 20.8 s, 277 MiB, index 2.6×); review 0 BLOCKER/2 MAJOR/9 MINOR → rounds 1+2 done (7cf0b7b; 446 tests; schema v2; RU 0.86×, EN 0.61×; 1500 pages 27.8 s) → PR #6: ubuntu CI упал на 2 межпроцессных тестах (дочерний процесс через xUnit-сборку) → done, PR #6 merged (main c2890aa). Round 3 нашёл shared lock Lucene.NET на Unix → исправлено | feature/t05-index (worktree t3-8dd2fda2...) | |
| T7 | implemented 2680d67 (496 tests; p95 подготовки 4.2 мс); review 0 BLOCKER/4 MAJOR/7 MINOR/5 SUGG → done, PR #7 merged (main 77b2c2d; 525 tests; 24 опечатки p95 48 мс — следить в T9 bench) | feature/t07-query (shared checkout) | |
| T8 | implemented d0261f4 (576 tests; search p95 96 мс); review 0 BLOCKER/3 MAJOR/4 MINOR → round 1 done (p95 158 мс); жёсткий AC-06 (8 отвлекающих) — ранг 9, перефразировка «деньги списали…» — пусто → перенесено в калибровку T9/C1 (round 2 done: Ac06CalibrationTests; 595 tests) → PR #8 merged (main fe21e5e). Для C1: бонус отрицания 0.05 слишком слаб, чтобы отличать «выдан» от «не выдан» | feature/t08-ranking | |
| T9 | merged (PR #9, main 4564613) | — | |
| C1 | in progress: решения пользователя 2026-12-11 — калибровка ≤ 3 итераций (`C1-calibration.md`, ветка feature/c1-calibration), P@5 → P@5norm ≥ 0.50 (spec §10 обновлена), локальный корпус: C:\Users\Arthas\Desktop\sfs (только DOCX — прогон после T10) | feature/c1-calibration | |
| T10–T20 | not started — каждый этап только по отдельному разрешению пользователя | — | |

## Правила, которые нельзя терять

- **Начиная с T10 каждый этап (задача) запускать только после явного разрешения пользователя на этот этап** (2026-12-11). Разрешение на один этап не распространяется на следующий.
- **Пауза при 20% остатка лимита Codex** (5h-окно used ≥ 80%; см. `~/.codex/sessions/**/rollout-*.jsonl` → rate_limits.primary) — 2026-12-11.

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge после принятой задачи — без отдельного вопроса (разрешено 2026-12-10). Force-push — только по разрешению. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте. Реальные документы пользователя — только в `local-corpus/` (вне git).
