# T11 — Application layer (spec 001, T11)

Risk M. AC-14 (basis: non-blocking service API), AC-15, AC-19, AC-27; spec §3 (index lifecycle, storage), §4.1
(`IIndexingService` in Application), §6, §7, NFR-4, NFR-5. Branch `feature/t11-application`. Do not edit
`docs/**`, do not commit. Offline, no AI/ML, no new packages (`Microsoft.Extensions.DependencyInjection`,
`Microsoft.Extensions.Options`, `Microsoft.Data.Sqlite` are already pinned). Synthetic test data only; never
open or reference files outside the repository. New decisions are marked **[D]**; the Lead records them in ADR §39–§43.

The UI (T15+) will consume only this layer. Design the public surface for a view model: async, cancellable,
progress-reporting, no UI types and no synchronous blocking.

## Allowed paths

- `src/SmartFileSearch.Application/**`, `src/SmartFileSearch.Infrastructure/**`, `src/SmartFileSearch.Cli/**`.
- Tests: `tests/SmartFileSearch.{UnitTests,IntegrationTests}/**`, `tests/fixtures/**`.
- Core: do not change existing contracts. Adding nothing to Core is preferred. If a new Core type is unavoidable,
  stop and report it.

## 1. Composition

- `IServiceCollection AddSmartFileSearch(this IServiceCollection, SmartFileSearchOptions)`, an extension in
  Application. The options hold the data directory, which defaults to the §3 LocalApplicationData path. It registers
  every extractor, the detector, fragmenter, index, search engine, thesaurus, library, history, settings and the
  services below.
- The CLI builds its services through it. `LocalSearchLibrary` is removed or becomes a thin wrapper over the
  container; avoid two composition paths.
- Startup: `IAppInitializer.InitializeAsync(ct)`. It recovers interrupted builds (AC-27), loads settings and starts
  the dictionary preload in the background. Idempotent.

## 2. `IIndexingService`

- `Task<IndexingOutcome> IndexAsync(string path, IndexingRequest request, IProgress<IndexingProgress>? progress,
  CancellationToken ct)`. The request carries `Force`. The outcome holds a status (Indexed, Reused, Failed,
  Cancelled), the `DocumentRecord`, warnings, and a `DocumentErrorCode` on failure. **Expected failures are outcomes,
  not exceptions**: corrupted, protected, no text layer, unsupported, already indexing. Exceptions are reserved for
  bugs and argument errors.
- **Non-blocking (AC-14 basis, NFR-5):** the returned task must be handed back to the caller quickly. All CPU work
  (detection, hashing, extraction, fragmentation, indexing) runs off the caller's thread. Test: called from a
  single-threaded synchronization context, `IndexAsync` returns a not-yet-completed task within 50 ms for a
  1500-page PDF, and that context stays free while indexing runs.
- **Progress:** stage plus fraction 0..1, monotonic within a run. Throttled to at most 10 reports per second, plus
  the first and the final report. The service does no thread marshalling; `Progress<T>` handles it.
- **Reuse (AC-19, NFR-4):** an unchanged document is reused without extraction, and `IndexedAtUtc` stays the same.
  A test counts extractor calls. Same content at a new path (SHA-256) reuses the index and updates the path (§7).
- **[D] §39 Cancellation (AC-15):**
  - Cancellation stops the run within 2 s of the request, including during hashing and Lucene commit.
  - The `.building` directory is deleted.
  - If a previous `Ready` index existed, the record stays `Ready` with its old stats and the old index is untouched
    and searchable. Otherwise the record becomes `Cancelled`.
  - The outcome is `Cancelled`; `OperationCanceledException` does not escape.
- **[D] §40 Single flight:** at most one build per document per process. A second `IndexAsync` for the same document
  while a build runs joins it: it gets the same outcome and its own progress subscription. Its cancellation token
  cancels only its own wait, not the shared build. The build is cancelled when the token of the caller that started
  it is cancelled. Another process holding the Lucene write lock → outcome `AlreadyIndexing`, as today. Different
  documents may index in parallel.

## 3. Search facade `ISearchService`

- `Task<SearchOutcome> SearchAsync(Guid documentId, SearchQuery query, CancellationToken ct)`. It runs off the
  caller's thread and returns `SearchResponse` or a failure outcome: document not found, index not Ready, index
  corrupted → `Stale` per §7, with no crash.
- **History:** a successful search with non-empty query text is recorded when history is enabled (setting).
- **Latest wins:** the facade does not queue searches. A caller that cancels the previous token gets
  `Cancelled` promptly (test: cancelling a running search returns within 100 ms).
- Document operations for the UI: list, get, delete (index folder + record), and open-or-index by path, which
  combines `IDocumentLibrary.OpenAsync` with `IIndexingService`. Keep them in one `IDocumentService` or on the
  facade; choose the simpler option.

## 4. Query history — Infrastructure, `IQueryHistory` over `app.db`

- Table in `app.db`. Schema migration is versioned and idempotent; existing databases upgrade in place.
- **[D] §41:**
  - Consecutive identical entries (same normalized query text, mode and document) are not duplicated; the timestamp
    is refreshed instead.
  - At most 500 entries; the oldest are pruned on insert.
  - `ListAsync` returns entries newest first.
  - `ClearAsync` deletes all entries and runs `VACUUM`, so cleared queries do not remain in the file.
  - Disabling history stops new writes but keeps existing entries; clearing is a separate action.
  - Deleting a document keeps its history entries; their `DocumentId` then points to a missing record, and the UI
    handles that.

## 5. Settings — `settings.json` in the data directory

- **[D] §42:** one JSON file, `settings.json`, for app and UI settings: `schemaVersion: 1`, `language`
  (`system|ru|en`), `theme` (`system|light|dark`), `defaultMode` (`smart|exact`), `defaultSensitivity`,
  `maxResults` (1–100, default 20), `historyEnabled` (default true).
- `ISettingsStore`: `Task<AppSettings> LoadAsync`, `Task SaveAsync(AppSettings)`, and a change notification
  (event or `IObservable`, no new packages).
  - Writes are atomic: temp file + replace.
  - Unknown fields are ignored and preserved on the next save.
  - Out-of-range values fall back to the default per field, with a diagnostic.
  - A malformed file is renamed to `settings.json.corrupt-{utc ts}` and defaults are used, the same pattern as
    `app.db` in §7.
  - Concurrent saves within one process are serialized.
- **[D] §43:** the search engine options (`search.json` weights) stay out of `settings.json`; they are not user
  settings in MVP.

## 6. CLI

- `sfs history [--clear] [--json]` lists or clears history. CLI `search` does **not** record history, so scripts and
  eval never touch it. Only the facade's UI path records, through a `recordHistory` flag or a separate method.
- `sfs index` uses `IIndexingService`. Ctrl+C maps to the §39 cancellation, exit code 130, with no `.building` left.
  Existing exit codes, `--json` schemas and outputs stay unchanged.

## 7. Tests (minimum)

- AC-15: on a generated 1500-page PDF, cancel when progress reaches ≥ 10%. The run ends ≤ 2 s after the request,
  there is no `.building` directory, and the record is `Cancelled`. Repeat with a previous `Ready` index: it stays
  `Ready`, and a fixed query returns identical results before and after. Also cancel during hashing and during commit
  (inject delays through test seams, not sleeps in production code).
- AC-14 basis: the non-blocking test from §2, plus a search on another document completing while an indexing run
  is in progress.
- Single flight: two concurrent calls for the same document produce one extraction (counter) and the same outcome.
  Cancelling the joiner does not cancel the build; cancelling the starter cancels both.
- AC-19 / reuse by hash / AC-27 through the facade.
- History: dedupe, the 500 cap, order, clear plus VACUUM (the cleared text no longer appears in the `app.db` bytes),
  disabled → no writes, migration from a T10-era `app.db`.
- Settings: defaults, round-trip, unknown field preserved, out-of-range values, corrupt file renamed, atomic write
  (a simulated crash between temp write and replace leaves the old file valid), change notification.
- CLI: `history` list/clear/json; the Ctrl+C path (existing cancellation test adapted); all existing CLI tests green.

## Report

Changed files, the public API surface (type and member list), the decisions applied (§39–§43) and any deviations,
test counts (Release build with 0 warnings, full suite), eval unchanged vs baseline (byte-identical JSON), and
3 sequential PDF bench runs (p95 and indexing time must not regress beyond noise).
