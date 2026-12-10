# T03 correction packet — round 1 of max 3

Source: independent review of commit 6b5dedf (branch feature/t03-pdf-extractor). Lead decisions are binding.
Spec clarifications: docs/specs/001-smart-file-search-mvp.md §5.1 «Уточнение 2026-12-10 (T3)», §7 rows (PDF password, corrupted docx, >500 MB).

Allowed paths: src/SmartFileSearch.DocumentProcessing/{Pdf,FormatDetection}/**, tests/**/Pdf/**, tests/**/FormatDetection/**, tests/fixtures/**, test csproj files.

## MAJOR
1. Headings: document-level body size (running median across pages); heading levels via a stack of open headings (level = 1 + count of open headings with strictly larger size; pop entries with size ≤ new); merge consecutive same-size heading lines of one block into one heading. Tests: 15pt heading alone on page 2 after 22pt chapter on page 1 → level 2, path ["Chapter"]; page of mostly 8pt table text + 11pt prose → no headings; two-line 20pt heading → one Heading block.
2. Tables: require stronger evidence so multi-column prose never becomes TableRow (e.g. ≥3 columns, or at least one short/numeric cell column (≤3 words), and cells narrower than gaps; reject when each "cell" is a full-width line of a layout block). Test: two columns × 12 lines × 4–6 Cyrillic words → only Paragraphs, left column first.
3. Error classification: all per-page work (GetPage, layout, counting, regions) under one classifier — any non-cancellation exception that is not DocumentProcessingException → CorruptedDocument. Drop letters with non-finite coordinates before layout. Outline parsing failure → empty outline (text still extracted). Tests: test seam where layout throws NullReferenceException → CorruptedDocument; PDF with bad /Outlines still extracts text.
4. Owner-password-only PDFs open and extract normally; only user-password-required → PasswordProtected. Update owner-encrypted test to expect success.
5. Format detector: BOM first (EF BB BF → UTF-8 text candidate; FF FE / FE FF → UTF-16 text, skip NUL check). Empty and <8-byte text files → by extension, no exception. Tests: .txt FF FE UTF-16LE "Привет" → Txt; .md FE FF → Markdown; empty .txt and 3-byte file → Txt.

## MINOR
6. De-hyphenation per spec clarification: keep hyphen (no space) when left part is identifier-like (uppercase/digit) or next line starts with uppercase/digit; keep hyphen for -то/-либо/-нибудь/-ка/-таки and кое-/из-/по-; carry pending hyphenated fragment across page breaks (block may span PageStart≠PageEnd). Tests: ERR-⏎1024, Wi-⏎Fi, A-⏎12/3, из-⏎за, кое-⏎что, плате-⏎жа (→платежа), word split across page break.
7. Detector: for text extensions with no NUL, accept %PDF- only at offset 0. `.docx`/`.pdf` extension with matching-but-unreadable structure → return that format (extractor raises CorruptedDocument). Tests: .md containing "%PDF-1.7" → Markdown; truncated ZIP named .docx → Docx.
8. Scan pages: a page counts as scanned when < 20 non-whitespace chars AND it has images (NumberOfImages > 0); pages with no text and no images are blank (ignored, no warning); paths alone are not a scan signal. Tests: scan page with "17" label listed; blank page between text pages → no warning; blank page with rectangle path → EmptyDocument.
9. LargeDocument: keep the warning code but make threshold an internal constructor parameter (default 500 × 2^20); the early user warning will be done in Application (T11). Replace the 500 MB sparse-file unit test with a 1 KB threshold test.
10. Running headers/footers/page numbers: drop top/bottom lines whose normalized text (digits → #) repeats on ≥3 of the last 5 pages within ±5pt vertical band. Test: 5 pages with same header and footer "Page n" → neither in blocks.
11. Memory test: assert slope (growth between 50% and 100% of pages < 10 MB) and contiguous CharStart across all pages; add a 1500-page variant with [Trait("Category","Slow")] that logs peak working set (excluded from default CI via filter is NOT required — just keep it reasonably fast; report its time).
12. Missing tests: threshold boundaries (1 text + 8 scans → PartiallyScanned with 8 pages; 2 text + 18 scans = 90% → NoTextLayer; sparse "Page 7" pages count as < 20); dispose after mid-stream DocumentProcessingException then File.Delete succeeds; numbered bookmark mismatch falls back without crash.

## SUGGESTION (do)
13. Remove the pre-pass: track per-page counts in the main pass and throw NoTextLayer / EmptyDocument at the end (indexer discards the temp index). Report IndexingProgress for every page.
14. Bookmark matching: strip leading section numbering/punctuation and allow matching two consecutive lines concatenated.

Checks: `dotnet build SmartFileSearch.slnx -warnaserror -c Release`; `dotnet test SmartFileSearch.slnx -c Release`.
Report: delta only — one line per item, test counts, commands + exit codes, perf/memory numbers (300 and 1500 pages), failures, blockers.
No: commit/push/branch switch, edits outside allowed paths, new packages, spawning agents.
