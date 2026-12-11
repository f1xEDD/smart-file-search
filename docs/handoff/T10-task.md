# T10 — DOCX / TXT / MD extractors (spec 001, T10)

Risk M. AC-01, AC-09, AC-10 for every format; spec §2 (formats), §5.1 (indexing), §7 (failure modes), NFR-1..3.
Branch `feature/t10-extractors`. Do not edit `docs/**`, do not commit. Offline, no AI/ML, no new packages
(`DocumentFormat.OpenXml` and `Markdig` are already allowed and pinned). Synthetic test data only: never open
or reference files outside the repository.

Binding decisions: ADR 0001 §1 (canonical text: block texts joined by one `\n`, UTF-16 offsets, block text length
equals its range), §2 (single-pass `IAsyncDisposable`), §8 (format by signature, `IDocumentFormatDetector` already
exists), §12 (a heading block's `SectionPath` excludes the heading itself), §15 (TXT/MD line numbers are recounted by
`\n` inside a split block), §24 (TOC is not indexed). New decisions for this task are marked **[D]**; the Lead
records them in ADR §30–§34.

## Allowed paths

- `src/SmartFileSearch.DocumentProcessing/{Docx,Text,Markdown}/**` (new), `FormatDetection/**` (only if needed).
- `src/SmartFileSearch.Application/Library/**`: generalize `PdfIndexingService` into a format-dispatching
  indexing service (pick the extractor by the detected format). Keep the public surface minimal; the full
  `IIndexingService` is T11.
- `src/SmartFileSearch.DocumentProcessing/SmartFileSearch.DocumentProcessing.csproj`: add references to the
  already pinned `DocumentFormat.OpenXml` and `Markdig` (no new packages).
- `src/SmartFileSearch.Application/Evaluation/**`: index DOCX/TXT/MD corpus sources natively instead of converting
  every non-PDF source to PDF. Existing PDF corpus documents (generated from `.txt` sources) must keep the
  PDF path, so make the target format explicit in `corpus.json` (e.g. a `format` field, default `pdf`).
- `src/SmartFileSearch.Cli/**`: only what is needed for `sfs index/search` to accept all four formats.
- Tests: `tests/SmartFileSearch.{UnitTests,IntegrationTests,SearchQualityTests}/**`, `tests/fixtures/**`,
  `tests/quality/**`.
- Core contracts: do not change. If a contract gap blocks you, stop and report it.

## 1. Common rules

- Every extractor implements `IDocumentExtractor` and streams blocks. Cancellation is checked on every block.
- Empty after extraction → the existing "document has no text" error. Unreadable structure for a file whose
  signature or extension says DOCX → `CorruptedDocument`, never "unsupported format" (§7).
- Normalization done by the extractor: CRLF/CR → `\n`; tab → space; other C0/C1 control characters removed;
  soft hyphen (U+00AD) removed; no-break hyphen (U+2011) → `-`. The canonical-text invariant (AC-09) must hold
  exactly: for every block, `canonical[CharStart..CharEnd] == block.Text`.
- **[D] §30. TXT/MD do not glue line-end hyphenation.** Lines keep their `\n`, so line numbers stay exact. The §5
  hyphen rule applies only to PDF.
- The index version stays unchanged unless shared analysis or PDF output changes. If it does change, bump it
  and say why.

## 2. TXT

- Encoding: a BOM selects UTF-8, UTF-16 LE/BE, or UTF-32 LE/BE. Without a BOM, use **strict** UTF-8; if decoding
  fails anywhere, fall back to Windows-1251 (`CodePagesEncodingProvider`, which ships with .NET; no package).
  The decision may need a full pre-scan (two passes are fine). Report the encoding in a log or verbose output, not
  in the index.
- Blocks: a paragraph is a run of non-blank lines that ends at a blank line. **[D] §31:** a paragraph block also ends
  at a line boundary once it reaches about 4000 characters, so logs and unwrapped files stream. A single line
  longer than that is split into several blocks at the last space before the limit (else at a char boundary,
  never inside a surrogate pair); every part has `LineStart = LineEnd = that source line`. Kind = `Paragraph`, empty `SectionPath`,
  `LineStart`/`LineEnd` 1-based source lines, no page, no paragraph index.
- Memory must not grow with file size beyond a bounded buffer. Test: a generated ~50 MB TXT indexes with a
  bounded managed-heap delta (same style as the PDF 300-page test).

## 3. Markdown

- Same encoding detection as TXT. Markdig with pipe tables and YAML front matter. Front matter is not indexed.
  Loading the whole file into Markdig is acceptable (no size limit in MVP); report peak memory for a ~20 MB MD in
  the task report.
- Mapping:
  - ATX/Setext headings → `Heading` with level; `SectionPath` per ADR §12.
  - Paragraphs → `Paragraph`. Block quotes → their inner blocks.
  - List items → `ListItem`, nested lists flattened in document order.
  - Fenced/indented code → `CodeBlock` with raw text.
  - Pipe tables → one `TableRow` per row (header row included), cells joined with ` | `.
  - HTML blocks → text with tags stripped; skip if nothing remains.
  - Thematic breaks → skipped.
- Inline: drop emphasis markup, keep link text (drop URL), keep inline code text, image → alt text, autolink
  → its text. Soft line breaks stay `\n`, so the §15 line recount matches source lines. Hard breaks → `\n`.
- `LineStart`/`LineEnd` from Markdig source spans (1-based). Tests must cover: line numbers of a paragraph after
  front matter, after a fenced block, inside a list and a table, and on a split long paragraph.

## 4. DOCX

- Stream `word/document.xml` with `OpenXmlReader` (SAX), not the DOM, so memory is bounded on large documents.
  Styles and numbering parts may be loaded fully.
- **Headings:** a paragraph is a heading of level N (1–9) if its effective outline level (paragraph `outlineLvl`,
  else style chain via `basedOn`) is N−1, or its style is a built-in heading style (`heading 1…9` by style
  **name**, so localized display names like «Заголовок 1» work). `Title` style → level 1. `SectionPath` per ADR §12.
- **Numbering (headings and list items):** render the list label for `numPr` paragraphs (via the `numbering`
  part, abstractNum levels, `lvlText` such as `%1.%2.`, `start`, restart rules). Support `decimal`; bullets and
  other formats get no prefix. Prefix the label plus a space to the block text, e.g. `1.1 Бизнес-процесс`, so
  DOCX section paths look like PDF ones. Numbered non-heading paragraphs → `ListItem`.
- **Tables:** one `TableRow` per row, cell texts joined with ` | `; a cell's paragraphs are joined with a space;
  nested tables are flattened into the outer cell text. Merged cells (`vMerge` continuation) → empty cell.
- **Runs:** `w:t` text; `w:tab` → space; `w:br`/`w:cr` → space; `w:noBreakHyphen` → `-`; `w:softHyphen`
  removed. Field codes (`w:instrText`) excluded, field results included. Tracked changes: `w:del`/`w:moveFrom`
  excluded, `w:ins`/`w:moveTo` included. `mc:AlternateContent`: use only `mc:Choice`, never both branches.
  Text boxes (`w:txbxContent`) are emitted as their own paragraphs right after the anchoring paragraph.
- **Not indexed:** headers/footers (§5), comments, footnotes/endnotes (**[D] §32**, MVP limitation), and the
  **table of contents** (**[D] §33**): paragraphs inside a TOC field (`TOC` instruction) or a TOC content
  control (`docPartGallery = Table of Contents`), and paragraphs styled `toc 1…9`.
- **[D] §34 Location:** `ParagraphIndex` = zero-based ordinal of the emitted block in the document (headings,
  paragraphs, list items and table rows all count). No page and no line numbers (AC-10).
- **Errors:** a broken ZIP or missing main part → `CorruptedDocument`. An OLE compound file (`D0 CF 11 E0`) with a
  `.docx` extension is an encrypted package → `PasswordProtected`. A legacy `.doc` → unsupported format.
  Zip-bomb guard: refuse a part whose declared uncompressed size exceeds 1 GiB or a ratio above 100:1 → `CorruptedDocument`.
- Test fixtures: generate DOCX files in tests with the OpenXml SDK (deterministic). No binary DOCX in git unless
  a construct can't be generated; if one is needed, keep it under 50 KB and synthetic.

## 5. Wiring and CLI

- `sfs index`/`search` accept PDF, DOCX, TXT and MD. Remove the "not PDF" error. Exit codes per spec §4.2:
  corrupted/protected → 2, unsupported → 2 with a clear message.
- `--json` output: for DOCX, the location includes `paragraphIndex` and `sectionPath`; for TXT/MD, `lineStart`/
  `lineEnd`; never a page for non-PDF. Human output shows "абзац N" (1-based) or "строки A–B" and the same in EN.
  Keep the schema backward-compatible (only add fields).

## 6. Quality corpus (AC-01, AC-17)

- Add at least one document per new format to `tests/quality` (synthetic, written by you): a DOCX with heading
  styles, auto-numbered headings, a table, a list and a TOC field; a TXT in Windows-1251 and a TXT in UTF-16 LE
  (both generated from UTF-8 sources at test time is fine); an MD with front matter, a table, code and nested
  lists. Keep the corpus generation deterministic.
- At least 15 new queries, ≥ 3 per new format, across the existing classes, including one no-answer per
  format and one TOC-text query that must not return the TOC. AC-01 test: a known phrase per format is rank 1.
- Re-generate `baseline.json`. Existing per-query results must not regress (same gate: drop > 0.02 fails), and the
  overall §10 thresholds must still hold. Report overall and per-class metrics before and after, and per format.
- Win/Linux parity: eval output byte-identical (Docker run as in C1).

## 7. Tests (minimum)

- Unit tests per extractor:
  - canonical-text invariant;
  - locations per AC-10;
  - every mapping rule above (one test per bullet);
  - the encoding matrix (BOM variants, strict UTF-8, 1251 fallback, mixed invalid byte late in the file);
  - cancellation mid-stream;
  - corrupt, protected and empty inputs.
- Integration: CLI index + search + `--json` for each format; detector + dispatch (wrong extension, correct
  signature).
- Performance: a generated DOCX of ~20k paragraphs plus tables indexes within the NFR-2 proportion, with bounded
  memory; report time and peak working set. The existing PDF bench numbers must not regress (report 3 sequential runs).

## Report

Changed files, the decisions you applied (§30–§34) and any deviations, test counts, metrics tables (before/after,
per class, per format), bench numbers, and any open question. Run the full Release build (0 warnings) and the full
test suite before reporting.
