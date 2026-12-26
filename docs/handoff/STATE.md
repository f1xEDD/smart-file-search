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

- **2026-12-11: C1 ЗАКРЫТ** (PR #10 слит, main 4bc7750). СТОП: T10 и далее — только по явному разрешению пользователя на каждый этап.
- **2026-12-12: T10 ЗАКРЫТ** (PR #11 слит, main 7ad573d). СТОП: T11 и далее — только по отдельному разрешению.
- **2026-12-12: T11 запущен по разрешению пользователя** (ветка feature/t11-application, пакет `T11-task.md`, ADR §39–43). T12+ — только по отдельному разрешению.
- **2026-12-13: T11 ЗАКРЫТ** (PR #12 слит, main 6391fe3). СТОП: T12 и далее — только по отдельному разрешению.
- **2026-12-13: T12 запущен по разрешению пользователя** (ветка feature/t12-edge-cases, пакет `T12-task.md`, ADR §49–52). T13+ — только по отдельному разрешению.
- **2026-12-13: T12 ЗАКРЫТ** (PR #13 слит, main 08eb7bf). СТОП: T13 и далее — только по отдельному разрешению.
- **2026-12-13: T14 (макет UI) начат по разрешению пользователя** до T13 (T13 ждёт лимита Codex; T14 без Codex). T15+ — после T13, G3 и отдельного разрешения.
- **2026-12-13: Gate G3 пройден** — пользователь согласовал макет UI. Следующее: T13 (после сброса лимита Codex), затем T15 — только по отдельному разрешению.
- **2026-12-13: T15 (оболочка Desktop) начат по разрешению пользователя** до T13 (порядок выбран пользователем). ADR §54–§60, пакет `docs/handoff/T15-task.md`, ветка `feature/t15-desktop-shell`.
- **2026-12-13: T15 ЗАКРЫТ** — PR #14 слит. Следующее: T16 или T13 — только по разрешению пользователя.
- **2026-12-13: T16 (загрузка документа в UI) начат по разрешению пользователя.** ADR §63–§69, пакет `docs/handoff/T16-task.md`, ветка `feature/t16-document-loading`.
- **2026-12-13: T16 ЗАКРЫТ** — PR #15 слит. CI: UI-тесты и замеры скорости — отдельными шагами (ADR §71). Пауза Codex на 80 % снята пользователем. Черновик T17 (ADR §72–77 после перенумерации) — в scratchpad сессии; T17 — только по разрешению.
- **2026-12-17: T17 (поиск и результаты в UI) начат по разрешению пользователя.** ADR §72–§77, пакет `docs/handoff/T17-task.md`, ветка `feature/t17-search-results`; исполнитель Codex, ревью opus.
- **2026-12-20: T17 ЗАКРЫТ** — принят после correction 1; STATE обновлён в ветке до слияния, чтобы не тратить отдельный CI-прогон на main (лимит GitHub Actions на исходе). Следующее: T13, T18–T20 — только по разрешению пользователя. Открытые вопросы: подсветка совпадения в заголовке, веса понятий (T19), словарь предметной области.
- **2026-12-20: T18 (предпросмотр, соседи, копирование, исходник, материалы G4) начат по разрешению пользователя.** Приоритет пользователя: сначала закончить фронт, T13 — последним. ADR §78–§84, пакет `docs/handoff/T18-task.md`, ветка `feature/t18-preview`. Ночной CI отключён (экономия минут Actions).
- **2026-12-20: T18 ЗАКРЫТ** — фронт MVP завершён. Следующее: Gate G4 — визуальная приёмка (Lead по скриншотам, пользователь — живое приложение `dotnet run --project src/SmartFileSearch.Desktop -c Release`); замечания пользователя — отдельной правкой. Затем T19, T20, T13 последним (приоритет пользователя). Не проверено: ручной запуск на macOS.
- **2026-12-20: PR #17 слит без CI по решению пользователя** — минуты GitHub Actions закончились (задания не стартовали, billing). Проверка только локальная на Windows (931 тест, eval совпадает). Долг: когда минуты вернутся — один ручной прогон CI (`workflow_dispatch`/rerun) на main для Ubuntu и macOS.
- **2026-12-20: Gate G4 ПРОЙДЕН** — Lead проверил скриншоты G4 (обе темы, RU/EN, 1280/960), пользователь проверил живое приложение на своём документе: «Все ок, замечаний нет». Следующее: T19 (оптимизация, аудит безопасности, финальный прогон качества), T20 (релиз), T13 — последним; каждый этап только по разрешению пользователя.
- **2026-12-20: T19 (проверка NFR, совпадение в заголовке, исследование весов, аудит безопасности, финальное качество) начат по разрешению пользователя.** ADR §85–§89, пакет `docs/handoff/T19-task.md`, ветка `feature/t19-hardening`. Изменение весов ранжирования — только после отчёта и отдельного решения.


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
| C1 | closed (PR #10, main 4bc7750) 2026-12-11: R@10 .911, MRR .946, nDCG .902, P@5norm .896, no-answer 5/5; классы exact/morph/synonym 1.0, typo .944 (исключение). Итерации: 1 UnmatchedConceptWeight .83; 2 колонтитулы/оглавление/закладки/UTF-8 + Bm25 .20, Unmatched .50; 3 аббревиатуры в обе стороны, тезаурус после опечатки (ADR §24–29) → финализация baseline | feature/c1-calibration | |
| T10 | implemented + 3 corrections (716 tests; R@10 .928, MRR .956, nDCG .921, P@5norm .916, no-answer 8/8; DOCX/TXT/MD 1.0; index schema 4; ADR §30–38); проверено на реальном DOCX → merged (PR #11, main 7ad573d) | feature/t10-extractors | |
| T11 | принят ревью (ACCEPT WITH MINOR FIXES) после correction 1–2 (ADR §44–48); 773 tests, Release 0 warnings, eval байт-в-байт с main; PR #12 слит (main 6391fe3). Хвост (follow-up): PDF/DOCX, переписанный во время чтения, отмечается `CorruptedDocument` вместо `FileChangedDuringIndexing` (`DocumentIndexingService.cs:315-327`, проверить `SourceMatches`) | merged | |
| T12 | принят (ACCEPT WITH MINOR FIXES, correction 1 применена, ADR §49–53); 812 tests, Release 0 warnings, eval байт-в-байт с main; PR #13 слит (main 08eb7bf); CI-фикс Linux (ce7c681). Для T15: публичный доступ UI к предупреждениям словаря (`GetDictionaryDiagnosticsAsync` сейчас internal) | merged | |
| T13 | not started — отложена до сброса лимита Codex (окно до 04:41 13.12); только по разрешению | — | |
| T14 | ✅ Gate G3 пройден 2026-12-13: макет согласован (стиль Telegram/macOS), VIS-01…12 в spec §11; `docs/design/T14-ui-mockup.md` | main | |
| T15 | принят (ACCEPT WITH MINOR FIXES, correction 2 применена, ADR §54–62); 835 tests (Desktop 21), Release 0 warnings, eval байт-в-байт с main; PR #14 слит (main ab70770). Стекло проверено только на Windows 11 (Mica); macOS/Linux — при G4 | merged | |
| T16 | принят (ACCEPT WITH MINOR FIXES, correction 1 применена, ADR §63–71); 858 tests (Desktop 41), Release 0 warnings, eval байт-в-байт с main; CI разделён на шаги (Unit+Integration → Desktop → SearchQuality, ADR §71); PR #15 слит | merged | |
| T17 | принят (ACCEPT WITH MINOR FIXES, correction 1 применена, ADR §72–§77); 892 tests (Desktop 73), Release 0 warnings, eval байт-в-байт с main; подсветка при совпадении только в заголовке — открытый вопрос (Search, вне T17) | feature/t17-search-results | ADR §72–§77 |
| T18 | принят (ACCEPT WITH MINOR FIXES, correction 1 применена, ADR §78–§84); 931 tests (Desktop 108), Release 0 warnings, eval байт-в-байт с main; 72 PNG для G4 в artifacts/g4-screenshots (не коммитятся) | feature/t18-preview | ADR §78–§84 |
| T19 | слит (PR #18, main 280181a); принят (ACCEPT WITH MINOR FIXES, correction 1 применена, повторная проверка Opus — ACCEPT WITH MINOR FIXES); 976 tests (Unit 607, Integration 242, Desktop 114, Quality 13, 0 skipped), Release 0 warnings, eval байт-в-байт с эталоном; NFR: p95 поиска 107 мс, индексация 1500 стр. 17 с / 274 МиБ. Слит без CI (минуты Actions исчерпаны). Хвосты → в пакет T21: тесты сохранённых UNC-путей проходят и без исправления; две мёртвые проверки в `DocumentInputTests.cs:84,87`; приведение к `LuceneDocumentIndex`/`DocumentFormatDetector` в Application (`DocumentIndexingService.cs:318`, `DocumentLibrary.cs:491`) — передавать разрешённый путь через внутренний интерфейс; лимит суммарного объёма `.rels` (≈64 МиБ); `\\.\Volume{GUID}\` отвергается как сетевой | feature/t19-hardening | ADR §85–§89 |
| T21–T23 | слит (PR #19, main e9df4b8); «Локальные ответы» (spec 002, ADR §90–§108): ревью Opus ACCEPT WITH MINOR FIXES → correction 1 (15 пунктов, вкл. ранжирование §106: нижняя граница веса + бонус близости; метрики eval не изменились, новый SHA-256 eval `84a4245b76b94c4745dd05d95228c1fb44f7d0128bdb6a79a32f5232795b5163`). Слит без CI. Хвосты → T24: выбросы времени ответа (a02 11 с, a04 53 с на Vulkan; CLI `ask` ~53 с с холодным стартом), строгий CPU 11/15 и NFR-A2 не выполнен | feature/t21-local-answers | spec 002 |
| T24 | слит без CI (решение пользователя: минуты Actions исчерпаны); гибридный смысловой поиск + Qwen3.5-4B + длина ответа (spec 003, ADR §109–§114). Correction 2 (Astra) → ревью Opus ACCEPT WITH MINOR FIXES; Lead: тесты 658+2/266/132/14, eval SHA-256 `84a4245b…` без изменений; приватная проверка пройдена. Reranker отклонён (§111), §110 — исключение до расширенного набора; хвосты → `T24-followups.md` (в составе T20) | feature/t24-hybrid-search | spec 003 |
| T26 | слит (PR #21, main 6514551); принят (ADR §115–§116): частичный ответ, грамматика ANSWER/PARTIAL_ANSWER/NO_ANSWER; 4 итерации (4-я по разрешению пользователя); Opus ACCEPT WITH MINOR FIXES; тесты 725+2/297/136/14, eval SHA-256 без изменений; «Кратко» 13/15 — исключение; хвосты → `T26-followups.md` (в составе T20). Слияние — после ручной проверки пользователем | feature/t26-partial-answers | spec 002/003 |
| T25 | слит без CI (минуты Actions исчерпаны); просмотр исходного документа (spec 004, ADR §117–§118): PDF страницами через PDFium, DOCX форматированным рендером, весь документ, три вида подсветки. 1 итерация правок; повторное ревью Opus ACCEPT WITH MINOR FIXES; тесты 726+2/297/158/14, eval SHA-256 без изменений; пользователь проверил приложение. Хвосты → `T25-followups.md` (в составе T20) | feature/t25-document-preview | spec 004 |
| T20 (заметка) | Установщик: модели скачиваются один раз отдельной утилитой `ModelSetup` (закреплённые URL + SHA-256; офлайн-установки нет), приложение без сетевого кода — ADR §113 | — | ADR §113 |
| T20a | слит без CI (минуты Actions исчерпаны); хвосты T24/T25/T26 + наборы оценки + уровни уверенности (ADR §119–§121). 3 итерации; Opus ACCEPT WITH MINOR FIXES; тесты 738+2/304/164/14, eval SHA-256 без изменений; исключение AC-S7 (набор 2 — 2,36 % пар Medium). Хвосты → `T20a-followups.md` (после 1.0) | feature/t20a-followups | ADR §121 |
| T20b | слит без CI; поставка win-x64: ModelSetup, Inno Setup, подсказка без моделей, CHANGELOG, notices, README «Установка», `docs/dictionaries.md` (ADR §119, §122). Opus ACCEPT WITH MINOR FIXES → correction 1; реальная загрузка проверена Lead. Открыто: AC-12 офлайн (ручной), публикация релиза GitHub — по решению пользователя | feature/t20b-release | ADR §122 |
| T13, T20 | порядок: T20a → T20b → T13; каждый этап только по отдельному разрешению пользователя | — | |
| Релиз 1.0.0 | опубликован на GitHub 2026-12-21 по решению пользователя: https://github.com/f1xEDD/smart-file-search/releases/tag/v1.0.0 (`SmartFileSearch-1.0.0-win-x64.exe`, SHA-256 из ADR §122); README переведён на английский, русская версия — `README.ru.md` (PR #25). Открыто: AC-12 офлайн (ручной) | — | ADR §122 |
| T27 | слит без CI; копирование текста (#28) и высота ответа (#26), ADR §123–§124. 1 итерация; Opus ACCEPT WITH MINOR FIXES; тесты 739+2/304/173/14/12, eval SHA-256 без изменений. #27 (несколько документов) — отдельной задачей после дополнения spec 001, по разрешению пользователя | feature/t27-copy-resize | ADR §124 |
| Релиз 1.0.1 | по решению пользователя 2026-12-24: T27 (#26, #28); `SmartFileSearch-1.0.1-win-x64.exe` 93 500 909 байт, SHA-256 `794d6b73a9294d0da91c5be422c7c234f68154c09aca950924ef4174974d5489` (локальная сборка); ответы в issues #26, #28 | release/1.0.1 | CHANGELOG |
| T28 | слит без CI; добавление нескольких файлов (#27), spec 001 уточнение, ADR §125–§126. 1 итерация; Opus ACCEPT WITH MINOR FIXES; тесты 739+2/304/186/14/12, eval SHA-256 без изменений. Ответ в issue #27 и релиз — по решению пользователя | feature/t28-multi-add | ADR §126 |
| Релиз 1.0.2 | по решению пользователя 2026-12-26: T28 (#27); `SmartFileSearch-1.0.2-win-x64.exe` 93 528 040 байт, SHA-256 `e3b01cbfd55d5eb2d17d412e2d174cbd8c97cef2c04a407504b54914fb990a2d` (локальная сборка); ответ в issue #27 | release/1.0.2 | CHANGELOG |

## Правила, которые нельзя терять

- **Начиная с T10 каждый этап (задача) запускать только после явного разрешения пользователя на этот этап** (2026-12-11). Разрешение на один этап не распространяется на следующий.
- **Пауза при 20% остатка лимита Codex** (5h-окно used ≥ 80%; см. `~/.codex/{sessions,archived_sessions}/**/rollout-*.jsonl` → rate_limits.primary) — 2026-12-11.

- Код пишет только Codex (`gpt-6.2-sol`); Claude — спецификации, планы, ревью.
- Запрещены модели Sonnet и `*astra*`, кроме `gpt-6.3-astra` (разрешена пользователем 2026-12-21 для следующих агентов). Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge после принятой задачи — без отдельного вопроса (разрешено 2026-12-10). Force-push — только по разрешению. Jira-ID нет.
- Никаких сетевых вызовов и AI/ML в продукте, кроме локальной модели для ответов по найденным фрагментам (ADR §90, 2026-12-20). Реальные документы пользователя — только в `local-corpus/` (вне git).
- C1 бэклог: (1) typo-05 — кросс-языковая опечатка+перевод даёт покрытие 0.11 < Medium; (2) оглавление без точек-отточий (номер страницы отдельно) не распознаётся правилом ADR §24 — нужен признак «строка = заголовок закладки + номер страницы до первой цели закладок»; (3) локальный PDF после итерации 2: «банкротство залогодателя» ответ с 1-го на 2-е место, «залогодатель признан банкротом» — подобный фрагмент про заёмщика; проверить влияние Bm25Weight .20 vs изменения извлечения; (4) natural-question R@10 .643 и negation .639 — слабые классы; (5) «признан»↔«признание» (глагол↔существительное) не связаны морфологией.
