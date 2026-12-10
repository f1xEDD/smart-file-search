# Smart File Search

Smart File Search — локальный поиск по содержимому PDF, DOCX, TXT и Markdown. Приложение будет индексировать документы и искать фрагменты офлайн, без ИИ, облачной обработки и сетевых вызовов.

## Сборка и тесты

Требуется .NET 10 SDK.

```sh
dotnet build SmartFileSearch.slnx -warnaserror
dotnet test SmartFileSearch.slnx
```

[Спецификация MVP](docs/specs/001-smart-file-search-mvp.md)
