# T11 — correction 2 (spec 001, T11)

Branch `feature/t11-application`, uncommitted T11 work in the tree (correction 1 applied). Same rules as
`T11-task.md` (no `docs/**` edits, no commit, no new packages, offline, synthetic data only, never open files outside
the repository). Re-review verdict: CHANGES REQUIRED (1 MAJOR). New decisions: ADR §46–§48.

Allowed paths: as in `T11-task.md` and `T11-correction-1.md`, plus:
- `src/SmartFileSearch.DocumentProcessing/**` — only the places that open the source file (item 1b);
- the `SearchStatus` enum wherever it is defined (item 3).

## MAJOR

1. **§47 An unchanged document must be reusable while another app has it open.**
   a. `DocumentLibrary.cs:186-190` opens the source even when size and mtime match; `File.OpenRead` fails against a
      writer that holds `FileShare.Read` (Word with an open .docx) → `Failed/SourceUnavailable` instead of `Reused`.
      Remove that open: when size+mtime match, reuse without touching the file contents.
   b. Hashing and the PDF/DOCX/TXT/MD readers open the source with `FileShare.ReadWrite | FileShare.Delete`. Keep the
      existing size/mtime change check so a file modified during reading is still detected.
   Tests: (i) index a .txt, hold it open with `FileAccess.ReadWrite, FileShare.Read`, `IndexAsync` without Force →
   `Reused`; (ii) same handle, changed content (write via that handle, flush, then index) → indexes successfully;
   (iii) the existing exclusive `FileShare.None` test still gives `SourceUnavailable` with previous `Ready` kept.

## MINOR

2. **§46 CLI missing file → exit 1.** Restore the `RequireFile` check in `SfsCli.cs` for `index` and `search`: a
   path that does not exist gives exit code 1 and a message that contains the path (without `--verbose`). Restore
   the removed test cases (`[InlineData("index","missing.pdf")]`, `Assert.Equal(1, …)`). `SourceUnavailable`
   (exit 2) stays for locked/unreadable sources; its message should also name the path.
3. **§48 Search I/O failures are outcomes.** `ISearchService.cs:72-81`: map `IOException`/
   `UnauthorizedAccessException` from the engine (other than the existing corrupt-index cases) to a new status
   `IndexUnavailable`; the registry record is not changed. Remove the never-returned `SearchStatus.CorruptedIndex`.
   Save the corrupt-index `Stale` record with `CancellationToken.None`. Test with an injected failing engine/reader.
4. **§48 Settings lock.** `JsonSettingsStore.cs:196-218`: `IOException`/`UnauthorizedAccessException` during load →
   log, return defaults, do not rename/archive the file. Test: hold `settings.json` with `FileShare.None`, load →
   defaults, file unchanged after release.

## NIT (fix if cheap)

5. `SqliteQueryHistory.cs:33`: de-duplicate against the newest entry by the same ordering used for listing and
   pruning (timestamp, then id).
6. Progress stage: report `Extracting` until extraction finishes, then `Fragmenting`/`Indexing`; stage changes are
   still forwarded immediately (correction 1 item 3).

## Verification and report

- `dotnet build -c Release` 0 warnings; full-solution `dotnet test` twice in parallel and once sequentially, green,
  counts per project.
- `eval tests/quality/corpus.json --baseline tests/quality/baseline.json --json` byte-identical to `main`
  (SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`).
- Report per item: what changed (file:line), tests added, deviations. Mention the `GetReadableIndexPath` change in
  `LuceneDocumentIndex.cs`/`.Readers.cs` from correction 1 (kept, out of item-5 scope but accepted).
