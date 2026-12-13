# T16 — correction 1: review fixes (spec 001, T16)

Independent review: ACCEPT WITH MINOR FIXES. Fix the items below in the current working tree (branch
`feature/t16-document-loading`); `T16-task.md` scope and allowed paths stay in force. Decision: ADR §70.

1. **Large-file dialog for unchanged documents (§70 b).** Add `LastWriteUtc` to the public pre-check result
   (Application). Skip the dialog when not forcing and the selected/registry record is `Ready`, source exists, and
   size and last-write time match. Keep the dialog for "Reindex". Tests for both paths.
2. **Failed without known reason (§70 a).** Replace "Indexing was interrupted" for persisted `Failed` records with
   neutral text: RU «Индексация не завершена», EN "Indexing did not finish", keep "Reindex". Update tests.
3. **Dispatcher-latency test robustness.** Warm up Settings and Document views before the probe; measure latency
   while the test only streams fake progress; check typing/navigation in a separate phase without the latency bound.
   Keep the 100 ms bound on the measured phase.
4. **Busy vs indexing.** When the file picker is open or a delete is running (no indexing), a second open request is
   ignored silently (no "already indexing" text); the "already indexing" message only when indexing runs.
5. **Dropped folder / non-local item** → the "Drop one file" notice (not SourceUnavailable).
6. **`IndexLocked` from another process** → its own text: RU «Документ индексируется другим процессом. Повторите
   позже.», EN "The document is being indexed by another process. Try again later." (no cancel suggestion).
7. **Error attribution.** A failed list refresh after a successful indexing keeps the success outcome (log/ignore,
   list stays stale); a failed delete gets its own text (RU «Не удалось удалить индекс.», EN "Couldn't delete the
   index."). Tests.
8. Mention the fragment-counter behaviour (§70 c) in the report.

Verification as in `T16-task.md` §3 (Release build 0 warnings, full `dotnet test` with counts, eval SHA, Desktop.Tests
≤ 60 s). Regenerate only the affected screenshots if any changed. Report per item: file:line + test name.
