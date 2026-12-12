# T12 — correction 1 (spec 001, T12)

Branch `feature/t12-edge-cases`, uncommitted T12 work in the tree. Same rules and allowed paths as `T12-task.md`
(no `docs/**` edits, no commit, no new packages, offline, synthetic data only, never open files outside the
repository). Review verdict: ACCEPT WITH MINOR FIXES; items 1–2 are required. Decisions: ADR §51 (amended), §53.

## Required

1. **Remove the history recovery copy (ADR §41, §51).** Delete `QueryHistoryRecoveryCopy.cs`, `HistoryRecoveryPath`,
   the hooks in `SqliteDocumentRegistry.cs:400-419` and `SqliteQueryHistory.cs:59/98` (restore the previous
   `ClearAsync` without `ATTACH`), and the `.history` check in `HistorySettingsTests`. Reason: a damaged copy makes
   clear and add fail (history cannot be cleared), cross-file transactions are not atomic in WAL, deleting `app.db`
   by hand resurrects history, and every search does extra I/O. In `InitializeAsync_OverwrittenDatabase_…` assert
   that history is **empty** after recovery and settings are kept. Make sure no `app.db.history*` file is created.
2. **§53 Free space unknown.** `IIndexVolumeSpace.cs:21` (`DriveIndexVolumeSpace`): `new DriveInfo(@"\\server\share\")`
   throws `ArgumentException`, which escapes `IndexAsync`. Catch `ArgumentException`, `IOException`,
   `UnauthorizedAccessException` (and any other documented `DriveInfo` failure) and return "unknown" so the
   pre-check is skipped. Unit test with a UNC-style path.

## Fix in the same pass (cheap)

3. **§51 `.previous` promotion.** `LuceneDocumentIndex.cs:184` deletes `.previous` before the main directory is
   validated. If the main directory's metadata is unreadable and `.previous` is readable, promote `.previous`
   instead. Test.
4. **§53 Source deleted mid-read.** `DocumentIndexingService.cs:334`: when the source no longer exists (or the
   `CorruptedDocument` has an I/O cause), the outcome is `SourceUnavailable`, not `FileChangedDuringIndexing`.
   Test.
5. **§53 Quota.** `IsDiskFull` also maps Windows `0x80070718` (`ERROR_DISK_QUOTA_EXCEEDED`) and Unix `EDQUOT`
   (122 on Linux, 69 on macOS). Unit test for the mapping.
6. Move `InternalsVisibleTo` from `SfsCli.cs:13` to the `.csproj`, as in the other projects.
7. EdgeCases README: the "corrupted file / wrong extension" row status → "covered"; add one line that a restored
   record's `IndexedAtUtc` comes from the index commit.

## Verification and report

As in `T12-task.md` §3 (build 0 warnings; full `dotnet test` ×2 parallel + ×1 sequential with per-project counts;
eval byte-identical, SHA-256 `eaf99ca88a05492096ffdf74a4fa7a9da7845707acfa951dd428f8da528880da`). Report per item
with file:line and test names.
