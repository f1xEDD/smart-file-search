# T05 — Index + Library (spec 001, T05)

Риск H. AC-03, AC-11, AC-15, AC-19, AC-26, AC-27. Нормативно: spec §3 (DocumentRecord, IndexState, жизненный
цикл, хранилище), §4.1, §5.1 (поля индекса, атомарность, отмена), §7 (edge cases ниже), NFR-2, NFR-3;
ADR 0001 §6 (Lucene-статистика внутренняя для Search), §8 (IIndexVersionProvider), §11 (Prev/Next).

## Разрешённые пути

- `src/SmartFileSearch.Search/Indexing/**` (Lucene writer/reader, схема полей, внутренний доступ к статистике).
- `src/SmartFileSearch.Infrastructure/**` (SQLite-реестр, пути хранилища, версии).
- `src/SmartFileSearch.Application/Library/**` (реализация `IDocumentLibrary`, если ей нужны Search и
  DocumentProcessing — слои: Infrastructure не ссылается на Search).
- csproj этих проектов (только существующие разрешённые пакеты; `Microsoft.Data.Sqlite` уже в allowlist).
- `tests/SmartFileSearch.UnitTests/**`, `tests/SmartFileSearch.IntegrationTests/**` (новые файлы по теме).
- Контракты Core **не менять**; если не хватает — остановиться и описать. Не коммитить. Без сети и AI/ML.

## Требования

1. **Схема Lucene** (`IndexSchemaVersion = 1`): поля §5.1 — `exact`, `stem`, `lemma`, `ngram`, `heading`,
   `heading_lemma` через `SearchAnalyzer` (T2) с позициями и офсетами; хранимые `fragment_id`, `original_text`,
   `location` (компактная сериализация `SourceLocation`, включая Regions), `section_path`, `heading_text`,
   `prev`/`next`, `word_count`. Similarity BM25(k1 = 1.2, b = 0.75). Без term vectors (ADR §3).
2. **`IDocumentIndexWriter.BuildAsync`:** пишет в `indexes/{id}.building/`, потоково (без накопления фрагментов),
   прогресс через `IndexingProgress`, отмена на каждом фрагменте. Успех: `Commit` → закрытие → атомарная замена
   `indexes/{id}/` (старый индекс заменяется только после успешной сборки; на Windows учесть открытые читатели —
   закрыть кэш читателя перед заменой). Отмена/ошибка: `.building` удаляется, прежний Ready-индекс сохраняется.
   Возвращает `IndexStats` по существующему контракту Core (число термов не требуется).
3. **`IDocumentIndexReader`:** кэш `DirectoryReader`/`IndexSearcher` на документ (потокобезопасно, с
   инвалидацией после пересборки/удаления). `GetFragmentAsync` восстанавливает `Fragment` полностью.
   `FindCandidatesAsync` в T5 — **базовая** реализация (SHOULD по оригиналам и раскрытиям понятий в
   `exact`/`lemma`, MUST_NOT для исключений, top-N по BM25), полную сборку запроса делает T7. Внутренний (internal +
   InternalsVisibleTo для тестов/Search) доступ: `docFreq`, `totalTermFreq`, `numDocs`, выполнение произвольного
   Lucene `Query` — для T7/T8. Ошибка чтения индекса → понятное исключение, по которому Library помечает `Stale`.
4. **SQLite-реестр** (`app.db`, Microsoft.Data.Sqlite): таблица документов со всеми полями `DocumentRecord`
   (metadata и stats — JSON), индексы по `FilePath` и `ContentSha256`; миграции через `PRAGMA user_version`;
   WAL; параметризованные запросы. Повреждённая БД → переименование в `app.db.corrupt-{UTC ts}` и новая БД.
   История запросов — не в T5 (это T11).
5. **Пути хранилища:** корень = `LocalApplicationData/SmartFileSearch`, переопределяемый (для тестов и CLI
   `--data-dir`, если появится) — тесты только во временных папках.
6. **`IDocumentLibrary`:**
   - `OpenAsync(path)`: нормализует путь; известный путь → быстрая проверка size+mtime; при расхождении SHA-256
     (потоково) → тот же хеш: обновить mtime, без переиндексации (AC-03); другой хеш → `Stale` (AC-26). Неизвестный
     путь → поиск по SHA-256 (AC-19: перемещённый файл переиспользует индекс, путь обновляется) → иначе новая запись
     `None`. Несовпадение `IndexSchemaVersion`/`AnalyzerVersion` с `IIndexVersionProvider` → `Stale`. Формат —
     через `IDocumentFormatDetector`. Индексацию OpenAsync **не запускает** (это `IIndexingService`, T11), но
     для интеграционных тестов допустим тестовый хелпер «extract → fragment → BuildAsync».
   - `RecoverInterruptedBuildsAsync`: удаляет `*.building`, `Building` → `Failed` (AC-27).
   - `DeleteAsync`: закрывает читатель, удаляет папку индекса и строку (AC-15 — часть «удалить индекс»).
   - Папка индекса есть, а записи `Ready` нет (или наоборот) → согласовать: запись без папки → `Stale`; папка без
     записи → удаляется при Recover.
7. **Конкурентность:** второй писатель того же документа (в т.ч. другой процесс) → Lucene write lock →
   доменное исключение «документ уже индексируется» (код ошибки Core, если есть; иначе — сообщить).
8. **Файл изменён во время индексации** — сверка size+mtime после сборки → `Stale` (это проверка в хелпере/
   сервисе: дать метод Library, который T11 вызовет).

## Тесты (AC-трейты, `Method_Scenario_Expected`)

- Запись/чтение: фрагменты восстанавливаются побайтно (Text, Location с Regions, SectionPath, Prev/Next).
- Атомарность: отмена в середине → `.building` удалён, старый индекс читается; ошибка в потоке фрагментов → то же.
- Пересборка при открытом читателе (Windows) не падает, читатель видит новый индекс после инвалидации.
- AC-03 (повторное открытие без переиндексации; touch без изменения содержимого → только mtime), AC-26, AC-19,
  AC-27, версия анализатора → Stale, повреждённый app.db, повреждённый индекс → Stale, удаление, write lock.
- Интеграционный: TXT/PDF-фикстура → extract (T3) → fragment (T4) → index → `FindCandidatesAsync` находит
  фрагмент по слову и по другой словоформе (lemma).
- Бенчмарк (integration, без жёсткого порога в CI): 1500-страничный PDF из фикстуры T3 → время индексации, peak
  working set, размер индекса / размер текста (NFR-2: ≤ 3 мин, ≤ 1 ГБ; NFR-3: ≤ 3×). Привести числа.

## Проверка

`dotnet build SmartFileSearch.slnx -c Release` без предупреждений; `dotnet test SmartFileSearch.slnx -c Release`
зелёный. Отчёт: файлы, решения в спорных местах, число тестов, числа бенчмарка.
