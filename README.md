<div align="center">

# Smart File Search

**Smart search and answers over large documents — entirely on your computer.**

PDF · DOCX · TXT · Markdown &nbsp;|&nbsp; Windows · Linux · macOS &nbsp;|&nbsp; .NET 10 · Avalonia

**English** · [Русский](README.ru.md)

</div>

![Smart File Search — search results, answer and document preview](docs/images/results-light.png)

Smart File Search opens regulations, manuals and specifications thousands of pages long and finds the right place in
a fraction of a second — even when you don't remember the exact wording. Ask a question in your own words: the app
finds the relevant fragments and writes a short answer with links to the source. Documents and queries never leave
your computer.

## Features

- **Smart search.** Word forms, synonyms, typos and abbreviations: "payment" finds "pay", "paid" and "paymnet".
  Russian and English.
- **Semantic search.** Finds a section by meaning, even without shared words: "how do I give a customer their money
  back" → "processing a payment refund". Keyword and semantic search work together, so exact codes, clause numbers
  and field names are found just as reliably.
- **Answers to questions.** A local language model answers only from the document fragments it was given; every
  statement carries a `[n]` citation, and clicking it opens the fragment. If the document has no answer, the app says
  so instead of making one up.
- **Exact mode.** Literal phrase matching, quotes and excluded words — when you need exactly this text.
- **"Why it matched".** For every result you can see which words matched, how (exact, word form, synonym, typo,
  by meaning) and how much it counted.
- **Source document view.** The whole document with its formatting (PDF pages, DOCX layout), scrolled to the match,
  with the fragment, query words and answer sources highlighted, and match navigation (F3).
- **Large documents.** 1,500 pages are indexed in ~17 seconds, a search takes about 0.1 seconds; reopening a document
  is instant.
- **Comfort.** Light and dark themes, English and Russian UI, search history, keyboard shortcuts for every action.

## Privacy

| | |
|---|---|
| Documents and queries | Processed locally only, never sent anywhere |
| Models | Run on your computer (GPU or CPU), no cloud and no external APIs |
| Network | The app contains no network code. The only network access is a one-time model download during setup, from pinned addresses with SHA-256 verification |
| Logs | Contain no document, query or answer text |
| Telemetry | None |

The absence of network clients and telemetry is enforced by automated dependency and assembly tests.

## How it works

```mermaid
flowchart LR
    D[Document<br/>PDF · DOCX · TXT · MD] --> E[Text extraction<br/>structure, headings, pages]
    E --> F[Fragments]
    F --> L[Keyword index<br/>Lucene: word forms, synonyms, typos]
    F --> V[Meaning vectors<br/>local embedding model]
    Q[Query or question] --> L
    Q --> V
    L --> R[Fusion and ranking]
    V --> R
    R --> UI[Results · Why it matched · document view]
    R --> A[Local model answer<br/>with fragment citations]
```

### Query analysis

A query goes through several stages before it reaches the index. Each stage is visible to the user in "Why it matched".

```mermaid
flowchart LR
    Q["'paymnet refunds'"] --> T[Tokens and language<br/>RU / EN per word]
    T --> S[Stop words]
    S --> M[Word forms<br/>Hunspell dictionaries]
    M --> Y[Synonyms and abbreviations<br/>thesaurus]
    Y --> O[Typo correction<br/>'paymnet' → 'payment']
    O --> P[Query concepts<br/>with weights]
    P --> I[(Lucene)]
    I --> K[Ranking<br/>BM25 · concept coverage · word proximity · headings]
```

In **Exact** mode the word-form, synonym and typo stages are turned off — the literal text is searched.

### Answering a question

```mermaid
sequenceDiagram
    actor U as User
    participant App as App
    participant S as Search
    participant M as Local model
    U->>App: "How do I issue a refund?" + Enter
    App->>S: hybrid search (words + meaning)
    S-->>App: top 10 fragments
    alt nothing found
        App-->>U: "No answer found in the document"
    else fragments found
        App->>M: question + numbered fragments [1]…[10]
        M-->>App: answer, streamed
        App->>App: citation check: non-existent [n] are removed
        App-->>U: answer with citations → click opens the fragment
    end
```

The model sees nothing but the retrieved fragments, so it cannot lean on "knowledge from the internet". An answer
without a single verified citation is flagged with a warning.

### Document lifecycle

```mermaid
stateDiagram-v2
    state "Text extraction" as Extract
    state "Indexing" as Index
    state "Search available" as Lexical
    state "Search + meaning + answers" as Semantic
    state "Error" as Failed
    [*] --> Extract: document added
    Extract --> Index: text and structure
    Extract --> Failed: damaged or encrypted
    Index --> Lexical: keyword index ready
    Lexical --> Semantic: vectors built in the background
    Lexical --> Index: file changed
    Semantic --> Index: file changed
    Semantic --> [*]: removed from library
```

Keyword search is available right after indexing; semantic search turns on as soon as the vectors are built in the
background. The index is stored locally and is not rebuilt when an unchanged document is reopened.

## Models

| Purpose | Model | Size | License |
|---|---|---|---|
| Answers | Qwen3.5-4B (Q4_K_M) | ~3 GB | Apache 2.0 |
| Semantic search | Qwen3-Embedding-0.6B (Q8_0) | ~0.6 GB | Apache 2.0 |

Models run through [llama.cpp](https://github.com/ggml-org/llama.cpp) (LLamaSharp): on the GPU (Vulkan, Metal) or the
CPU. The load is capped so it doesn't get in the way of your work: a share of CPU cores, the model loads on the first
question and unloads after idling. Without models the app is still a full keyword search.

## System requirements

- Windows 10/11, a modern Linux or macOS (x64 / arm64).
- 8 GB RAM for search; **16 GB RAM** for answers and semantic search.
- A Vulkan-capable GPU or Apple Silicon is recommended for answers (they are noticeably slower on the CPU).
- At least 4 GB of disk space for the models.

## Installation

### Windows x64

1. Download `SmartFileSearch-1.0.2-win-x64.exe` from the
   [release page](https://github.com/f1xEDD/smart-file-search/releases/latest) and run it. A per-user install needs
   no administrator rights; .NET does not have to be installed separately.
2. On the last step keep "Download models (≈ 3.7 GB)" checked if you want answers and semantic search. The models are
   downloaded **once** by the `SmartFileSearch.ModelSetup` tool from pinned Hugging Face addresses, with resume and
   SHA-256 verification; this needs an internet connection and at least 4 GB of free space. Without models the app
   works as a keyword search.
3. Start Smart File Search from the Start menu. You can install the models later via Start → "Install models", the
   button in Settings or the hint in the results window; restart the app afterwards.

Models are stored in `%LOCALAPPDATA%\SmartFileSearch\models` (per user); the app also looks in the `models` folder
next to itself. Tool options: `--console`, `--verify` (check without downloading), `--target <folder>`. The app itself
never goes online — network code exists only in the model download tool.

Uninstall via Settings → Apps; removing models and indexes is confirmed separately, while dictionaries, settings and
the library database are kept.

> macOS and Linux: build scripts are ready, packages will come in later releases.

### From source

```sh
git clone https://github.com/f1xEDD/smart-file-search.git
cd smart-file-search
dotnet build SmartFileSearch.slnx -c Release
dotnet run --project src/SmartFileSearch.Desktop -c Release
```

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). Get the models with `SmartFileSearch.ModelSetup` or
put them manually into the `models/` folder next to the app (`Qwen3.5-4B-Q4_K_M.gguf`,
`Qwen3-Embedding-0.6B-Q8_0.gguf`). Custom dictionaries: [docs/dictionaries.md](docs/dictionaries.md) (in Russian).

## Command line

Everything the app can do is also available from the console — `sfs`:

```sh
sfs index  "Handbook.pdf"                             # index a document
sfs search "Handbook.pdf" "payment refund" --explain  # find fragments and show why they matched
sfs search "Handbook.pdf" "\"retention period\"" --exact
sfs ask    "Handbook.pdf" "How do I issue a refund?"  # answer with fragment citations
sfs list                                              # documents in the library
sfs history                                           # search history
```

For automation there is `--json` with a versioned schema and exit codes (0 — success, 3 — nothing found, etc.).

## Search quality

Quality is measured on a reference query corpus (`sfs eval`) by class: exact matches, word forms, synonyms, typos,
paraphrases, natural-language questions, codes and numbers, queries with no answer.

| Metric | Value |
|---|---|
| Recall@10 (keyword search) | 0.93 |
| MRR@10 | 0.96 |
| Correct "nothing found" | 100 % |
| Model answers citing the right fragment (synthetic set) | 93 % (14 of 15) |
| Answers citing non-existent fragments | 0 |

Regressions are tracked automatically: metrics cannot drop below the recorded baseline.

## Technologies

[.NET 10](https://dotnet.microsoft.com) · [Avalonia 12](https://avaloniaui.net) ·
[Lucene.NET](https://lucenenet.apache.org) · [PdfPig](https://github.com/UglyToad/PdfPig) ·
[PDFium](https://pdfium.googlesource.com/pdfium/) · [Open XML SDK](https://github.com/dotnet/Open-XML-SDK) ·
[LLamaSharp](https://github.com/SciSharp/LLamaSharp) / llama.cpp · SQLite · CommunityToolkit.Mvvm · xUnit v3

### Architecture

Layers depend only "downwards"; the interfaces (Desktop and CLI) work through the public API of the application
layer. The dependency direction is enforced by tests.

```mermaid
flowchart TB
    subgraph UI[Interfaces]
        Desktop[Desktop<br/>Avalonia]
        Cli[CLI<br/>sfs]
    end
    App[Application<br/>library · search · answers · settings]
    subgraph Engines[Engines]
        DP[DocumentProcessing<br/>PDF · DOCX · TXT · MD]
        Search[Search<br/>Lucene · language analysis · ranking]
        Answers[Answers<br/>llama.cpp: answers and vectors]
        Infra[Infrastructure<br/>SQLite · storage · paths]
    end
    Core[Core<br/>domain model and contracts]
    Desktop --> App
    Cli --> App
    App --> DP & Search & Answers & Infra
    DP & Search & Answers & Infra --> Core
```

```
src/
  SmartFileSearch.Core                 domain model and contracts
  SmartFileSearch.DocumentProcessing   text and structure extraction from PDF/DOCX/TXT/MD
  SmartFileSearch.Search               index, language analysis, ranking
  SmartFileSearch.Answers              local models: answers and vectors
  SmartFileSearch.Infrastructure       storage, paths, SQLite
  SmartFileSearch.Application          use cases: library, search, answers, document view
  SmartFileSearch.Desktop              Avalonia app
  SmartFileSearch.Cli                  sfs console tool
  SmartFileSearch.ModelSetup           one-time model download (the only component with network code)
tests/                                 unit, integration, UI and quality tests (1,200+)
```

## Development

```sh
dotnet build SmartFileSearch.slnx -warnaserror -c Release
dotnet test tests/SmartFileSearch.UnitTests -c Release
dotnet test tests/SmartFileSearch.IntegrationTests -c Release
dotnet test tests/SmartFileSearch.Desktop.Tests -c Release
dotnet test tests/SmartFileSearch.SearchQualityTests -c Release
dotnet test tests/SmartFileSearch.ModelSetup.Tests -c Release
dotnet run --project src/SmartFileSearch.Cli -c Release -- eval tests/quality/corpus.json --baseline tests/quality/baseline.json
```

Tests with real models are enabled with the `SFS_ANSWER_MODEL` and `SFS_EMBEDDING_MODEL` variables.

## Documentation

Project documents are in Russian.

- [MVP specification](docs/specs/001-smart-file-search-mvp.md)
- [Local answers](docs/specs/002-local-answers.md)
- [Hybrid semantic search](docs/specs/003-hybrid-semantic-search.md)
- [Document view](docs/specs/004-document-preview.md)
- [Architecture decisions](docs/adr/0001-core-contract-decisions.md)
- [Changelog](CHANGELOG.md)

## Licenses

Third-party libraries and models are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and [NOTICE](NOTICE).
