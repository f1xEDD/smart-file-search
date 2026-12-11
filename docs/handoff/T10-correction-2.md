# T10 — correction 2 (spec 001, T10)

Same branch and rules as `T10-task.md` / `T10-correction-1.md` (uncommitted T10 work in the tree; no `docs/**`
edits, no commit, no new packages, offline, synthetic data only, never open files outside the repository).
Re-review verdict: ACCEPT WITH MINOR FIXES. Fix all items below. Allowed paths: as in correction 1, plus
`src/SmartFileSearch.DocumentProcessing/Fragmentation/**` (item N2) and `src/SmartFileSearch.DocumentProcessing/Pdf/**`
(only the shared section-number predicate, item N4).

1. **N1 Markdown HTML block line range.** `MarkdownDocumentExtractor.cs:69,76-78`: after `Trim('\n')` the block keeps
   its full source range, so `LineEnd - LineStart` no longer equals the `\n` count and the fragmenter
   (`HierarchicalFragmenter.cs:78`) skips the recount. A 122-line `<div>` block split into 12 fragments reports
   `L1-122` for each. Shift the range by the newlines trimmed at each end. Update the existing test to expect the
   shifted range; add a fragmenter test with a split HTML block.
2. **N2 / ADR §37 Leading heading without body.** MD `# Manual` directly followed by `## 1 Intro`: after §36
   `1 Intro` is a root, §13 no longer applies, and "Manual" disappears from every fragment (text and HeadingText).
   Rule: a heading window with no body followed directly by a deeper heading (by `HeadingLevel`) is attached to the
   next fragment as leading text, as the §13 title rule does. Tests for MD and DOCX; PDF behaviour unchanged unless
   the same rule applies naturally (report it if PDF output or quality ranks change).
3. **N3 TOC field ending inside a heading paragraph.** `DocxBodyReader.cs:135,219`: a paragraph is dropped whole if
   a TOC field is open at its start, and `NextLabel` is skipped. Suppress only the text that is inside the TOC field;
   drop the paragraph only if all of its text was inside it. Always advance the numbering counter. Test: `fldChar end`
   at the start of a numbered `Heading1 "Intro"` → `1 Intro` is emitted and the next heading is `2 …`.
4. **N4 / ADR §26 section-number predicate.** Change the shared predicate to `^(?:\d{1,3}(?:\.\d+)*\.?|\p{L}(?:\.\d+)+)\s`
   so `1.1. Scope`, `2. Scope` and DOCX labels from `%1.` / `%1.%2.` count as numbered, and `2024 highlights`
   does not. It applies to PDF bookmarks, DOCX and MD. Tests for each form. Report any PDF quality rank change.
5. **L3 Double space after the numbering label.** On a real DOCX, heading paragraphs whose text starts with a space
   produced `1.1.38  Title` (two spaces) in the block text and the section path. Join label and text with exactly
   one space; trim leading/trailing whitespace of heading text. Test.
6. **Bench drift check.** PDF p95 was 109 ms at C1 vs 129 ms now; indexing 17.2 s vs 20.0 s. Run `sfs bench --generate`
   alternately for HEAD (build from `git stash`-free worktree or a copy of the HEAD build) and this branch,
   A/B/A/B/A/B on an idle host (no Docker running). Report both p95 and full indexing time per run. If B is
   consistently worse by more than 10%, find the cause and fix it.

## Report

As before: changed files, tests (Release build 0 warnings, full suite), metrics before/after (overall, per class,
per format), Win/Linux eval parity (Docker, byte-identical, after the bench), the A/B bench table, TXT/MD/DOCX bench lines.
