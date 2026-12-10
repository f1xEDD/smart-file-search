# AGENTS.md — Smart File Search

Инструкции для агентов-исполнителей (Codex). Архитектура, спецификация и приёмка — за Lead (Claude).

## Источники истины
- Спецификация (Approved): `docs/specs/001-smart-file-search-mvp.md`
- План и задачи T0…T20: `docs/plans/001-implementation-plan.md`
- Текущее состояние: `docs/handoff/STATE.md`
- Исследование и обоснование библиотек: `docs/research/000-phase0-analysis.md`
Если задача противоречит спецификации, остановитесь и сообщите. Не отклоняйтесь от спецификации молча.

## Жёсткие запреты продукта
- Никаких LLM, нейросетей, embeddings, ML-моделей, AI API и облачной обработки.
- Никаких сетевых вызовов в продукте: без HTTP-клиентов, телеметрии и автообновлений. Тест allowlist зависимостей
  обязан проходить.
- Реальные документы пользователя кладутся только в `local-corpus/` (в `.gitignore`) и никогда не коммитятся.
- FluentAssertions запрещён (лицензия). Используйте AwesomeAssertions.

## Стек
.NET 10 (`net10.0`), C# latest, nullable enable, warnings as errors, Central Package Management
(`Directory.Packages.props`, версии зафиксированы). Avalonia 12 + CommunityToolkit.Mvvm (Desktop), Lucene.NET
4.8.0-beta00018, PdfPig, DocumentFormat.OpenXml, Markdig, Microsoft.Data.Sqlite, xUnit v3, AwesomeAssertions,
BenchmarkDotNet. Новые зависимости — только с одобрения Lead.

## Архитектура (зависимости только вниз)
```
Desktop, Cli → Application → Search, DocumentProcessing, Infrastructure → Core
```
- `Core` — модели и контракты, без внешних пакетов.
- `DocumentProcessing` — экстракторы (`IDocumentExtractor`) и фрагментатор. Lucene не знает.
- `Search` — анализ текста, индекс Lucene, запрос, ранжирование, объяснение.
- `Infrastructure` — SQLite-реестр, пути хранилища, настройки, загрузка словарей.
- `Application` — сценарии с прогрессом и отменой. UI-логики нет.
- Без избыточных абстракций: без репозиториев над Lucene, MediatR и т. п.

## Код
- Async до конца; `CancellationToken` — последний параметр всех асинхронных операций ввода-вывода и долгих операций.
- Без `async void` (кроме обработчиков событий UI), без `.Result` и `.Wait()`.
- `sealed` по умолчанию, records для неизменяемых моделей, file-scoped namespaces.
- Детерминизм ранжирования: никаких неупорядоченных итераций по `Dictionary`/`HashSet` в коде, влияющем на порядок.
- Большие документы обрабатываются потоково. Не загружайте документ целиком в память.

## Тесты
- `tests/SmartFileSearch.UnitTests`, `IntegrationTests`, `SearchQualityTests`, `Benchmarks`.
- Имена тестов: `Method_Scenario_Expected`. Для AC указывайте `[Trait("AC", "AC-XX")]`.
- Каждая задача добавляет тесты на свои критерии приёмки.

## Команды
```
dotnet build SmartFileSearch.slnx -warnaserror
dotnet test SmartFileSearch.slnx
```

## Процесс
- Работайте строго в рамках пакета задачи. Не делайте несвязанных рефакторингов.
- Не коммитьте, не пушьте, не переключайте ветки, не выполняйте деструктивных git-команд.
- Не редактируйте `docs/specs/*` и `docs/plans/*`.
- Отчёт: изменённые файлы, закрытые критерии, команды с exit code, краткие ошибки, блокеры, отклонения. Если проверка
  не запускалась, пишите `NOT RUN` с причиной.
