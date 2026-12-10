# CLAUDE.md — Smart File Search

Claude здесь — Lead, архитектор, владелец спецификации и ревьюер. Код приложения, тесты и конфигурацию пишет
**только Codex** (`gpt-6.2-sol`). Claude редактирует лишь `docs/**`, `AGENTS.md`, `CLAUDE.md`, `README.md`.

- Workflow: skill `/develop` (Hybrid, профиль Balanced). Правила кода и архитектуры — в `AGENTS.md`.
- Перед продолжением работы читать `docs/handoff/STATE.md`; обновлять его после каждого gate.
- Не использовать модели Sonnet и любые `*astra*`. Не более 3 итераций исправлений на цикл ревью.
- Коммит, push, PR и merge в main после принятой задачи и зелёного CI — без отдельного вопроса (разрешение пользователя от 2026-12-10). Force-push, переписывание истории и удаление веток — только по разрешению. Без фиктивных Jira-ID; ссылки в виде `(spec 001, TNN)`.
- Gates: G0 ✅ → C1 (качество PoC) → C2 (движок MVP) → G3 (макет UI) → G4 (визуальная приёмка) → релиз.
- Codex-only fallback описан в `docs/plans/001-implementation-plan.md` §1.
