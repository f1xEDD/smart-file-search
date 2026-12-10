# T02 correction packet — round 1 of max 3

Source: independent review of commit 9c404d1 (branch feature/t02-text-analysis). Lead decisions are binding.
Spec: docs/specs/001-smart-file-search-mvp.md §5.1 «Уточнение 2026-12-10 (T2 review)».
Allowed paths: src/SmartFileSearch.Search/Analysis/**, src/SmartFileSearch.Search/*.csproj, dictionaries/**, NOTICE,
tests/SmartFileSearch.UnitTests/Search/**. Bump `AnalyzerVersion` to 2.

## MAJOR
1. `№ ™ ℠ ℡` are separators; an OtherSymbol is a word char only if its NFKC form is a single letter/digit (Ⓐ, ①).
   Test: "Договор №123 и № 5, Word™" exact → договор, 123, и, 5, word with original spans.
2. Max token length 255 UTF-16 chars (longer runs split into consecutive tokens); identifier chains capped at 32 parts
   or 255 chars, beyond that parts become ordinary consecutive tokens without a whole. Test: 40000×'a' and
   "0.1.2…4999" through every field — all terms ≤ 255, and indexing into RAMDirectory with
   DOCS_AND_FREQS_AND_POSITIONS_AND_OFFSETS does not throw.
3. E-mail: `local@domain.tld` (`.`, `-`, `_` join inside local part and domain) → whole + parts at the same position;
   trailing sentence dot excluded. Also treat `_` as connector (MAX_PATH, user_id).
   Test: "Пишите: ivan.petrov@bank.ru." → whole "ivan.petrov@bank.ru" + ivan, petrov, bank, ru at one position.
4. Letter-only hyphenated words of one script are Terms: whole word goes through morphology (Hunspell on whole first,
   else Snowball), parts too; keyword (no morphology) only for chains with digits/numeric separators or all-caps
   acronyms, e-mails, numbers. Test: бизнес-процессов ≈ бизнес-процесс and e-mails ≈ e-mail in lemma/stem whole
   terms; ERR-1024 unchanged.
5. Tests: assert lemma and stem separately per payment form; property test over every field with random strings
   (surrogates incl. lone, combining marks, U+00AD at edges, ZWSP/U+FEFF, ﬁ①²№™, ё/Ё, CRLF, connectors) checking
   0 ≤ start < end ≤ len, non-decreasing start offsets and positions, first increment ≥ 1, non-empty terms ≤ cap,
   repeat-analysis identical; index the same inputs into RAMDirectory with offsets; End() offset == text.Length.

## MINOR
6. MorphologyFilter: create lemmatizers once per filter, don't null/dispose them on stream close; avoid
   SortedSet/LINQ per word (reusable list, ordinal sort, dedupe). Report Analyze(lemma) on a 300-word RU+EN chunk ×200
   before/after.
7. Lemma detection must not depend on HunspellStemFilter's internal buffer writes: use the public Stemmer API if
   available in beta00018, otherwise add a guard test named for its purpose with ≥3 RU words whose lemma ≠ Snowball stem.
8. `AnalysisDictionaries.Preload()` for background warm-up at app/CLI start; missing file → clear exception naming the
   path; don't cache a failed load forever (PublicationOnly or retry). Check whether Hunspell Dictionary writes temp
   files (OfflineSorter) — report; if it does, point it at an app-controlled temp dir and clean up.
9. Cf chars (U+200B/C/D, U+2060, U+FEFF) inside a word behave like soft hyphen (in span, not in term).
   Tests: "пла​тежа" → one token платежа; "﻿word" start offset 1.
10. Strip U+0300/U+0301 in tokens containing Cyrillic (keep й/ё). Latin diacritics untouched.
    Test: плате́жа ≡ платежа in exact/stem/lemma.
11. Numbers: `,` and `:` between digits are numeric separators; digit groups of 3 separated by NBSP/U+202F (or a plain
    space when every group after the first has exactly 3 digits) join into one number (whole + parts).
    Tests: 3,14; 10:30; 1 000 000 → whole token at one position.
12. Deduplicate repeated parts within one identifier (incl. n-grams). Test: 1.1.1.1 → {1.1.1.1, 1}.
13. `AnalyzedToken.Kind` { Word, IdentifierWhole, IdentifierPart } from IKeywordAttribute/tokenizer flags.
    Test: ERR-1024 → Whole, Part, Part.
14. NOTICE: Lucene.NET NOTICE text, Snowball BSD-3 attribution (Martin Porter, Richard Boulton), both Hunspell
    dictionaries marked «без изменений», stop-word lists authored for this project.

## SUGGESTION (do)
15. Cap lemma variants at 8 (ordinal order). Fold Latin look-alike letters (a, e, o, p, c, x, y, k, m, t, h, b) to
    Cyrillic when the word is mostly Cyrillic (not for identifiers). English `n't` contractions: emit `not` at the
    contraction's position (plus the base word: doesn't → does, not).

Checks: `dotnet build SmartFileSearch.slnx -warnaserror -c Release`; `dotnet test SmartFileSearch.slnx -c Release`.
Report: delta only — one line per item, test counts, commands + exit codes, perf numbers (item 6 + throughput per
field), failures, blockers.
No: commit/push/branch switch, edits outside allowed paths, new packages, spawning agents.
