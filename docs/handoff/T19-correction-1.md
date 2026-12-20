# T19 — correction 1 (spec 001, T19)

Independent review verdict: ACCEPT WITH MINOR FIXES. Lead verification: Release build 0 warnings; Unit 598,
Integration 226, Desktop 111, Quality 13 — all passed; eval SHA-256 unchanged. Fix the items below in the same working
tree (no commit). Rules of `docs/handoff/T19-task.md` still apply, with the file-access clarification of the rerun:
you may read your own skill/instruction files, the SDK, NuGet caches and temp directories; never `local-corpus/` or
user documents. Audit deferrals are now in spec §12 (Lead).

1. **major — DOCX validation amplifies zip bombs** (`DocxDocumentExtractor.cs` ~127–145). The new validation
   decompresses and parses every XML-typed entry, including unreferenced ones, with no total budget; entries < 1 MiB
   skip the ratio check. Add, before any decompression: a cap on the sum of declared uncompressed sizes (2 GiB) and on
   the entry count (e.g. 10 000); validate only parts the SDK actually loads (main document, styles, numbering,
   relationships, content types, core properties, headers/footers/footnotes if read). Test: many small, highly
   compressed orphan entries → rejected quickly as unsafe/corrupted, without parsing them (assert elapsed bound loosely
   and that no part beyond the budget is read).
2. **minor — over-redaction in CLI** (`SfsCli.cs` ~295–296). Keep specific messages for exceptions that carry only
   paths or structural info: `StoragePaths` argument/IO errors (NUL, symlinked entry, network data dir), evaluation input
   errors (file not found, bad JSON, duplicate ids). Redact only messages that can quote document/query text (e.g. the
   eval error quoting a source line in `EvaluationPdf.cs` ~225). Eval UNC rejection must print a useful message and
   keep the eval exit code convention (1 for input errors). Update `CliTests.cs` (~554) and add tests.
3. **minor — NTFS volume mount points treated as network** (`LocalPath.cs` ~12). Accept `\\?\Volume{GUID}\` roots
   (and `\\?\GLOBALROOT\` local device paths) and decide network vs local via the drive/volume type, not only the
   prefix. Test with path-string inputs (no real mount needed) plus the existing UNC rejection.
4. **minor — check/use gap and unchecked stored paths** (`DocumentIndexingService.cs` ~170, `DocumentLibrary.cs` ~28).
   Pass the resolved local path to the extractors (open what was checked). Apply the local-path check before
   `File.Exists` on stored record paths (list, Desktop source-exists) so a stored UNC path is reported unavailable
   without touching the network. Tests.
5. **minor — heading flag after fragment merge** (`ResultAssembler.cs` ~227). On ties prefer the body match
   (`ThenBy(c => c.Match.InHeading)` before `DistinctBy`). Scores must stay identical; eval byte-identical. Test with a
   merged pair where the winner matched only the heading and the neighbour the body.
6. **nit — trailing NUL/SUB padding** (`TextSource.cs` ~94). Ignore a trailing run of `\0`/`0x1A` at end of file
   (legacy padding, zero-filled logs) when deciding "binary"; still reject control runs inside the text. Tests.
7. **nit — over-broad catch** (`DocxDocumentExtractor.cs` ~204). Narrow `InvalidOperationException` handling to the
   specific SDK/packaging failures; let our own bugs surface as unexpected errors. Test still covers malformed packages.
8. **nit — test that cannot fail** (`DocumentInputTests.cs` ~84). Make it meaningful (open the library through the alias
   and assert nothing is written outside) or remove the assertion.
9. **nit — symlinked user dictionaries skipped silently** (`SmartFileSearchServices.cs` ~80). Report them through the
   existing dictionary warning/diagnostics (spec §7), RU/EN. Test.

Verification: Release build `-warnaserror` 0 warnings; test projects sequentially (ADR §71) with per-project counts;
Desktop.Tests ≤ 90 s; eval byte-identical to `main` (SHA-256 `eaf99ca8…80da`). Report: per item — change
(file:line) and test names; commands with exit codes.
