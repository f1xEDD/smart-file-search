# T11 — correction 1 (spec 001, T11)

Branch `feature/t11-application`, uncommitted T11 work in the tree. Same rules as `T11-task.md` (no `docs/**`
edits, no commit, no new packages, offline, synthetic data only, never open files outside the repository). Review
verdict: CHANGES REQUIRED (2 MAJOR). New decisions: ADR §44 and §45.

Allowed paths: as in `T11-task.md`, plus:
- `src/SmartFileSearch.Core/Errors/DocumentErrorCode.cs` — add the two members of §44 only;
- `src/SmartFileSearch.Search/Indexing/**` — item 5 only;
- the CLI message table for the new codes.

## MAJOR

1. **M1 / §45 Cancel restores the pre-build record.** `DocumentIndexingService.cs:150-152, 252-253`: after a changed
   source is opened as `Stale`, cancellation restores the old `Ready` record (old hash/size/mtime) and the facade
   serves outdated results. Restore the record exactly as it was before the build (`opened.Document`); use the
   previous-Ready path only when that record was `Ready`. Tests: (a) changed source, cancel → `Stale`, current
   hash/size, search reports not-Ready/Stale; (b) `Force` on unchanged source, cancel → `Ready`, results identical.
2. **M2 / §44 I/O errors are not "corrupted document".** `DocumentIndexingService.cs:104-107, 229-233` map every
   `IOException`/`UnauthorizedAccessException` to `CorruptedDocument`. Add `SourceUnavailable` and
   `IndexStorageFailed` to `DocumentErrorCode`. Mapping:
   - open/hash/extract I/O failure on the source → `SourceUnavailable`; the record is not set to `Failed`;
   - Lucene write/commit/publish I/O failure → `IndexStorageFailed`; a previous `Ready` index is kept;
   - a structurally invalid file → `CorruptedDocument`, as before.
   
   CLI: exit code 2 for both, with clear RU/EN messages; existing messages for other codes unchanged. Tests for
   each mapping, including a locked source on Windows (exclusive `FileShare.None` handle; skip only where the OS
   cannot lock).

## MINOR (fix all)

3. Progress: always forward a stage change and the final pending value, even inside the 100 ms window (the
   `Committing` step must reach the UI). Throttle test: assert ≤ 11 reports per second instead of a 99 ms gap.
4. Rename the "cancel during commit" test to "commit checkpoint"; add a test that cancels after `writer.Commit()`
   has started (test seam in Search if needed) and asserts `Cancelled` ≤ 2 s and no `.building`.
5. `PublishDirectory` / `RestorePreviousDirectory` (`src/SmartFileSearch.Search/Indexing`): bounded retry of
   `Directory.Move` (10 × 50 ms) on sharing-violation/access-denied, then `IndexStorageFailed`. Unit test with an
   injected failing mover.
6. CLI: `list`, `delete`, `history` do not start the dictionary preload; recovery must not open a reader per index
   (check only records in `Building` state and `*.building` directories).
7. `AppInitializer`: run the shared work with `CancellationToken.None`; each caller waits with its own token.
8. §45: a `Force` request joining a run whose outcome is `Reused` starts a new build; a late joiner receives the
   current progress value immediately.
9. `hasActiveBuild` race (`DocumentLibrary.cs:215`, `DocumentIndexingService.cs:111-128`): if the flight is gone,
   reopen instead of using the stale snapshot.
10. Search facade:
    - cache settings and refresh them on `Changed`;
    - write history after the search result is ready, and log and swallow history failures (a search never fails
      because of history);
    - a corrupted index always returns the same status (`CorruptedIndex` → record `Stale`; later calls return
      `IndexNotReady` with reason `Stale` consistently — pick one and document it in XML docs).
11. `SqliteQueryHistory.ClearAsync`: retry `wal_checkpoint(TRUNCATE)` up to 5 × 50 ms; if it is still busy, return
    successfully (data is deleted) and log.
12. Make the legacy `IndexAsync(string, bool, IProgress<RawProgress>, …)` internal. Keep `InternalsVisibleTo("sfs")`.
    `DeleteAsync` during an in-process build: cancel that build, wait for it, then delete.
13. Settings:
    - a file with a newer `schemaVersion` is read leniently and saved with its original `schemaVersion` and unknown
      fields preserved;
    - if renaming a malformed file fails, use defaults and do not throw.

## Report

Changed files, tests (Release build 0 warnings; full solution `dotnet test` run **in parallel** as CI does, twice,
plus the sequential run), eval byte-identical, bench 3 runs, and any deviations.
