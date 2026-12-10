# T07 — Query pipeline (spec 001, T07)

Риск H. AC-04, AC-05, AC-06 (часть запроса), AC-07, AC-22, AC-23, AC-24 (на уровне запроса). Нормативно: spec §5.1
(идентификаторы с пробелом), §5.2, §5.4, §5.5 (только флаги для T8), plan §3 (веса и лимиты), ADR 0001 §4–§7, §10.
Ранжирование, дедупликация, сниппеты и `RelevanceTier` — T8; здесь только парсер, понятия, расширения и Lucene-запрос
кандидатов.

## Разрешённые пути

- `src/SmartFileSearch.Search/Query/**` (новое): парсер, стадии расширения, построитель Lucene-запроса.
- `src/SmartFileSearch.Search/Indexing/CandidateQuery.cs` и точка вызова в `LuceneDocumentIndex*.cs` — заменить базовый
  `FindCandidatesAsync` на полный построитель (без изменения схемы индекса v2).
- `src/SmartFileSearch.Search/Thesaurus/**` — только кэш `ThesaurusIndex` по экземпляру снимка, если удобнее там.
- `dictionaries/stopwords/**` и `src/SmartFileSearch.Search/Analysis/StopWords.cs` — только добавить вопросительные
  слова, если их нет (что, как, если, происходит, почему, когда, где, what, how, why, when, where, if, happens…).
  Частицы отрицания (не, нет, без, not, no, without) **не** стоп-слова для запроса.
- `tests/SmartFileSearch.UnitTests/Search/Query/**`, `tests/SmartFileSearch.IntegrationTests/Query/**`.
- Контракты Core не менять (если не хватает — стоп и описание). Не коммитить. Без сети и AI/ML.

## Требования (решения Lead)

1. **Парсер** (`IQueryParser`, синхронный): тот же токенизатор T2; `"фраза"` → понятие Kind Phrase; `-слово` и
   `NOT слово` → `Exclusions`; незакрытая кавычка → фраза до конца + notice; стоп-слова удаляются, частица
   отрицания помечает **следующее** понятие `IsNegated = true` и сама понятием не становится. Запрос «≥ 2 заглавных
   букв + пробел + число» (`ISO 9001`, `ГОСТ 34`) → одно понятие `Identifier` (фраза slop 0, без опечаток).
   Многословные термины тезауруса — жадно, самое длинное совпадение (`ThesaurusIndex.MaxTermTokens`,
   `HasTermStartingWith`). Пустой результат после стоп-слов → notice, без исключения.
2. **Стадии расширения** (`IQueryExpansionStage`, порядок: Morphology → Typo → Thesaurus → Partial):
   - Morphology 0.9: stem + все леммы (exact сам — 1.0).
   - Typo 0.6: только если df = 0 во **всех** полях exact/stem/lemma (через снимок индекса T5); длина ≤ 4 — нет,
     5–7 — ≤ 1 правка, ≥ 8 — ≤ 2; ≤ 3 кандидата по (расстояние, df desc, ordinal); `DirectSpellChecker` по полю
     `exact`; не для Identifier, чисел, фраз. Notice о применённом исправлении.
   - Thesaurus: только прямые связи исходного понятия и его морфологических форм (ADR §7, без транзитивности);
     вес = вес связи; MatchKind по типу связи. `ThesaurusIndex` кэшируется по экземпляру `ThesaurusSnapshot`.
   - Partial 0.3: n-граммы токенов ≥ 6 символов по полю `ngram`.
   - Pipeline после всех стадий: сортировка (вес desc, MatchKind, термин ordinal), ≤ 8 на понятие, ≤ 64 на запрос
     (лимиты из `SearchOptions`).
   - **Exact-режим:** только exact + morph; Typo/Thesaurus/Partial не выполняются (AC-23).
3. **Lucene-запрос кандидатов:**
   - Smart: на каждое понятие — `DisjunctionMaxQuery` (tie 0.1) по его вариантам с весом MatchKind × вес связи;
     однословный вариант — TermQuery в exact (1.0) / stem, lemma (0.9); многословный — PhraseQuery slop 0 по lemma;
     partial — по ngram. Понятия — SHOULD. Поля heading/heading_lemma — дополнительный SHOULD с boost 0.5 к варианту.
   - Exact: каждое понятие MUST (dismax exact|stem|lemma), фразы — PhraseQuery slop 0 по exact.
   - Исключения: MUST_NOT по exact, stem и lemma (AC-22). Если в запросе только исключения — notice, пусто.
   - top-N = `SearchOptions` (200). Результат — `IndexCandidates` Core с BM25-оценками.
4. **Маркеры отрицания** сравнивать **по лемме** (передача из T6): нормализовать маркеры анализатором и выдать
   для T8 набор лемм маркеров в `RankingContext`/`ExpansionContext`, как предусмотрено контрактом.
5. **Производительность:** разбор + расширение + построение запроса p95 ≤ 50 мс на демо-словаре и индексе 1500 стр.
   (тёплый); привести числа.

## Тесты (`[Trait("AC", …)]`, `Method_Scenario_Expected`)

- Парсер: фразы, незакрытая кавычка, `-x`, `NOT x`, отрицание помечает следующее понятие, стоп-слова и вопросительные
  слова, `ISO 9001` → Identifier, жадный многословный термин, пустой запрос.
- AC-04: индекс с «платежа» находит по «платёж», «платежами» (Morphological) и «payments» (через тезаурус).
- AC-05: «эквайрнг» → кандидат с Typo; «эквайринг» с df > 0 опечатки не порождает; короткие слова не исправляются.
- AC-06: запрос из AC-06 даёт понятия оплата/прошла/товар/выдан (negated), расширения из демо-словаря, и фрагмент AC-06
  попадает в кандидаты (top-3 — проверит T8).
- AC-07: перестановка слов находит фрагмент.
- AC-22: «оплата -эквайринг» — ни один кандидат не содержит «эквайринг» в exact/stem/lemma.
- AC-23: Exact-режим не даёт Typo/Synonym/Related/Partial.
- AC-24: цепочка A→B→C — C не в расширениях.
- Лимиты 8/64 и детерминизм порядка расширений; кэш ThesaurusIndex по снимку (тот же экземпляр → тот же индекс).

## Проверка

`dotnet build SmartFileSearch.slnx -c Release` без предупреждений; `dotnet test SmartFileSearch.slnx -c Release`
зелёный. Отчёт: файлы, решения, число тестов, числа производительности.
