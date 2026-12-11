# T10 — correction 1 (spec 001, T10)

Branch `feature/t10-extractors`, uncommitted T10 work in the tree. Same rules as `T10-task.md` (no `docs/**` edits,
no commit, no new packages, offline, synthetic data only, never open files outside the repository). Inputs: the
independent review and the Lead's local run on a real 358-page DOCX (described by structure only). New decisions:
ADR §35, §36. Allowed paths: as in `T10-task.md`, plus `src/SmartFileSearch.Search/Ranking/ResultAssembler.cs`
(item L1 only).

## MAJOR

- **M1 Markdown pipe tables without outer pipes.** `MarkdownDocumentExtractor.cs:20`: `TrackTrivia = true` trips a
  Markdig 1.6.0 bug. `x | y\n--|--\n1 | 2\n\npara` yields a stray `Paragraph "2"` before the table and the row `"1 | "`.
  Turn `TrackTrivia` off; for the §15 line recount of multi-line inline code, count `\n` in the source span
  (`source[span]`) instead of `ContentWithTrivia`. Also fixes a fenced block inside a list item keeping the list
  indentation. Tests: table without outer pipes (text, order, lines), fenced code in a list item.
- **M2 / §36 Empty numbered paragraphs.** `DocxBodyReader.cs:230-234` emits the label as the block text when the
  paragraph is empty. Real-document case: an empty paragraph with a heading 3 style that only carries a section
  break (`w:sectPr` in `w:pPr`) and gets its number from the style. It became a heading `"1.1.39"` with no title, and
  dozens of following tables took it as their section. Rule: advance the counter, emit nothing, keep the path.
  Same for empty numbered list paragraphs. Tests: empty heading (style numbering and `numPr`), sectPr-only heading
  paragraph, empty numbered list item; following counters still match Word.
- **L1 Paragraph number lost on merged hits (AC-10).** `ResultAssembler.cs:206-210` keeps `ParagraphIndex` only when
  all merged fragments share it. On the real DOCX 10 of 56 hits had no paragraph number. Use the minimum
  paragraph index (as for `LineStart`). Test: merged DOCX hit spanning two paragraphs reports the first.
- **L2 / §36 Section paths of DOCX (and Markdown).**
  - An empty numbering label must not leave a leading space. Real case: heading 1 paragraphs «Глоссарий» and
    «Список сокращений» have `numPr` whose rendered label is empty, and the path showed `" Список сокращений"`.
  - Apply ADR §26 to headings: a heading whose final text starts with a section number (reuse the PDF predicate
    `^(?:\d+(?:\.\d+)*|\p{L}(?:\.\d+)+)\s` — share it, do not duplicate) is not nested under an unnumbered
    ancestor. Real case: everything from `1.1 …` onward was nested under «Список сокращений», a heading 1 with
    no visible number. Tests for DOCX and MD: numbered heading 2 after an unnumbered heading 1 is a root; under a
    numbered ancestor it nests normally; unnumbered headings nest as before.

## MINOR (fix all)

1. Nested fields: append `w:t` only when every open field is in its result part (`{ IF { MERGEFIELD x } … }`
   must yield `"pre OUTER post"`). Test.
2. A table inside a text box: store the depth in `RowFrame` and attach rows to the innermost container, so the
   rows are emitted as `TableRow`. Test.
3. Numbering counters per `abstractNum`, not per `numId`: two `w:num` that share an `abstractNum` without
   `lvlOverride/startOverride` continue one count (Word behaviour); a `startOverride` restarts. Test.
4. ADR §35: ratio limit only for parts with an uncompressed size ≥ 1 MiB; the 1 GiB declared-size limit always.
   Tests: 8 KiB zero-filled part and a 3,000-empty-row form are accepted; > 1 GiB declared size is rejected.
5. Duplicate `styleId` / `abstractNumId` / `numId`: keep the first (`TryAdd`), no `CorruptedDocument`. Test.
6. TXT progress: report by percent or a byte-based interval so the CLI prints ≤ ~100 progress lines for any size.
   Test on the CLI side (line count bound).
7. Markdown HTML blocks: decode entities (`&amp;` → `&`), trim leading/trailing newlines of the block text (keep the
   line range exact). Test.
8. Quality corpus: in `EvaluationDocx` write the TOC as a complex field (begin/separate/end, as Word does) and make
   the TOC entries copy real heading texts. Add a query on a heading text that must return the section, not the
   TOC entry. Existing per-query results unchanged; regenerate `baseline.json` only for the added/changed queries.
9. Missing tests: the > 1 GiB declared-size limit, a `wps` text box inside `mc:AlternateContent`, nested fields.

## Report

As in `T10-task.md`: changed files, tests (Release build 0 warnings, full suite), metrics before/after (overall,
per class, per format), Win/Linux eval parity (Docker, byte-identical), 3 sequential PDF bench runs, and the
TXT/MD/DOCX bench lines.
