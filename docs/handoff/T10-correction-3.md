# T10 — correction 3 (spec 001, T10) — last iteration

Same branch and rules as before (uncommitted T10 work in the tree; no `docs/**` edits, no commit, no new packages,
offline, synthetic data only, never open files outside the repository). One defect found by the Lead on a real
DOCX (structure only). Decision: ADR §38. Allowed paths: `src/SmartFileSearch.DocumentProcessing/Docx/**` and the
DOCX unit tests.

## Defect: heading numbers lag Word by one

Real-document structure (all decimal, multilevel):
- `heading 2` style (styleId `20`) and `heading 3` style (`30`) carry `numPr` → numId `149` → abstractNum A, whose
  `lvl 1` / `lvl 2` also have `w:pStyle` `20` / `30`. `lvlText` `%1.%2`, `%1.%2.%3`.
- `heading 1` paragraphs before the body have direct `numId 0` (numbering removed).
- First `heading 2` paragraph: direct `numPr` numId `4` (abstractNum B, `ilvl 1`, `%1.%2`). Word shows `1.1`.
- First `heading 3` paragraph: direct `numPr` numId `134` (abstractNum C, `ilvl 2`, `%1.%2.%3`). Word shows `1.1.1`.
- Every later `heading 3` paragraph has no direct `numPr` (numbering comes from the style, list A). Word shows
  the next one as **`1.1.2`**; we emit `1.1.1`, and all later level-3 numbers are one lower than Word's.

Rule (ADR §38): a paragraph with a direct `numPr` whose style is also linked to a list level gets its label from
the direct `numPr` and **also** advances the style list's counter at the style's level, with normal reset of deeper
levels. Paragraphs with direct `numId 0` stay unnumbered and advance nothing.

Tests: reproduce the structure above with the OpenXml SDK and assert labels `1.1`, `1.1.1`, `1.1.2`, `1.1.3`, then a
level-4 heading under it `1.1.3.1`; plus a control where the style is not linked to any list (direct `numPr` only,
behaviour unchanged). Existing numbering tests must stay green.

## Report

Changed files, Release build (0 warnings), full test suite, eval vs baseline (must be unchanged unless the quality
DOCX is affected; explain any change), Win/Linux eval parity.
