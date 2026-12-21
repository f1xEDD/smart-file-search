using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Evaluation;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Search;

using IndexingRequest = SmartFileSearch.Application.Indexing.IndexingRequest;
using IIndexVolumeSpace = SmartFileSearch.Application.Indexing.IIndexVolumeSpace;

namespace SmartFileSearch.Cli;

public static class SfsCli
{
    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken) =>
        RunAsync(args, output, error, null, cancellationToken);

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        IIndexVolumeSpace? indexVolumeSpace, CancellationToken cancellationToken)
    {
        var root = new RootCommand("Smart File Search. Exit codes: 0 success, 1 input, 2 document/index/storage, 3 empty on request, 130 cancelled.");
        var dataDir = new Option<string?>("--data-dir")
        {
            Recursive = true,
            Description = "Local library directory (default: LocalApplicationData)."
        };
        root.Options.Add(dataDir);
        var embeddingModel = new Option<string?>("--embedding-model")
        {
            Recursive = true,
            Description = "Path to a local GGUF embedding model. Opts evaluation into hybrid retrieval."
        };
        root.Options.Add(embeddingModel);
        var rerankModel = new Option<string?>("--rerank-model")
        {
            Recursive = true,
            Description = "Optional local rank-pooling GGUF for Smart questions. Missing models retain fusion order."
        };
        root.Options.Add(rerankModel);
        var verbose = new Option<bool>("--verbose") { Recursive = true, Description = "Include exception type and stack frames on errors." };
        root.Options.Add(verbose);
        string? sourcePath = null;

        var indexPath = new Argument<string>("file");
        var force = new Option<bool>("--force") { Description = "Rebuild even if the index is current." };
        var index = new Command("index", "Index a PDF, DOCX, TXT or Markdown document, or reuse its current index.") { indexPath, force };
        Add(index, async (parse, token) =>
        {
            sourcePath = parse.GetValue(indexPath)!;
            string path = RequireFile(sourcePath);
            using var library = await OpenLibraryAsync(parse, token).ConfigureAwait(false);
            var indexed = await library.Indexing.IndexAsync(path,
                new IndexingRequest(parse.GetValue(force)) { RawProgress = new CliProgress(error) }, null, token)
                .ConfigureAwait(false);
            var result = indexed.ToResult();
            await output.WriteLineAsync($"{result.Document.DocumentId:D}\t{(result.Reused ? "reused" : "indexed")}\t{result.Document.FilePath}")
                .ConfigureAwait(false);
            if (indexed.SemanticIndex is { } semantic)
            {
                await semantic.WaitAsync(token).ConfigureAwait(false);
            }

            return 0;
        });

        var target = new Argument<string>("file-or-doc-id");
        var query = new Argument<string>("query");
        var exact = new Option<bool>("--exact");
        var top = new Option<int>("--top") { DefaultValueFactory = _ => new SearchQuery("").MaxResults };
        top.Validators.Add(result =>
        {
            if (result.GetValue(top) < 1)
            {
                result.AddError("--top must be a positive integer.");
            }
        });
        var sensitivity = new Option<string>("--sensitivity") { DefaultValueFactory = _ => "medium" };
        sensitivity.AcceptOnlyFromAmong("low", "medium", "high");
        var lang = new Option<string?>("--lang") { Description = "Explanation language (default: OS culture)." };
        lang.AcceptOnlyFromAmong("ru", "en");
        var explain = new Option<bool>("--explain");
        var semanticOnly = new Option<bool>("--semantic-only")
        {
            Description = "Rank fragments by raw cosine similarity, without lexical fusion or a similarity cutoff."
        };
        var failOnEmpty = new Option<bool>("--fail-on-empty");
        var searchJson = JsonOption();
        var search = new Command("search", "Search a local document or indexed document ID.")
            { target, query, exact, top, sensitivity, explain, semanticOnly, searchJson, failOnEmpty, lang };
        Add(search, async (parse, token) =>
        {
            string value = parse.GetValue(target)!;
            string text = parse.GetValue(query)!;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new CliUsageException("Enter a query.");
            }

            bool cosineOnly = parse.GetValue(semanticOnly);
            if (cosineOnly && parse.GetValue(exact))
            {
                throw new CliUsageException("--semantic-only and --exact cannot be combined.");
            }

            Guid? documentId = Guid.TryParse(value, out Guid id) && !File.Exists(value) ? id : null;
            if (documentId is null)
            {
                sourcePath = value;
                sourcePath = RequireFile(sourcePath);
            }

            using var library = await OpenLibraryAsync(parse, token).ConfigureAwait(false);
            DocumentRecord document;
            if (documentId is { } indexedId)
            {
                document = await library.DocumentService.GetAsync(indexedId, token).ConfigureAwait(false) ??
                    throw new CliUsageException($"Unknown document ID: {indexedId:D}");
                if (document.IndexState != IndexState.Ready)
                {
                    throw new IOException($"The document index is {document.IndexState}. Run sfs index with the source document.");
                }
            }
            else
            {
                var indexed = await library.Indexing.IndexAsync(sourcePath!,
                    new IndexingRequest { RawProgress = new CliProgress(error), BuildSemanticIndex = !parse.GetValue(exact) &&
                        (cosineOnly || parse.GetValue(explain) || parse.GetValue(embeddingModel) is not null) }, null, token)
                    .ConfigureAwait(false);
                document = indexed.ToResult().Document;
                if (cosineOnly)
                {
                    await CorpusEvaluation.RequireVectorsAsync(indexed, document, token).ConfigureAwait(false);
                }
                else if (indexed.SemanticIndex is { } build)
                {
                    await build.WaitAsync(token).ConfigureAwait(false);
                }
            }

            var request = new SearchQuery(text, parse.GetValue(exact) ? SearchMode.Exact : SearchMode.Smart,
                Enum.Parse<SearchSensitivity>(parse.GetValue(sensitivity)!, ignoreCase: true), parse.GetValue(top));
            foreach (var issue in await library.GetDictionaryDiagnosticsAsync(token).ConfigureAwait(false))
            {
                string entry = issue.EntryIndex is int position ? $" [{position}]" : "";
                string term = issue.Term is { Length: > 0 } ? $" '{issue.Term}'" : "";
                await error.WriteLineAsync($"Dictionary warning: {issue.FilePath}{entry}{term}: {issue.Code}").ConfigureAwait(false);
            }
            SearchResponse response = cosineOnly
                ? await library.SemanticOnlyAsync(document.DocumentId, request, token).ConfigureAwait(false)
                    ?? throw new CliUsageException("Semantic search requires a working embedding model and a ready vector index.")
                : await library.Search.SearchAsync(document.DocumentId, request, token).ConfigureAwait(false);
            string language = parse.GetValue(lang) ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var result = SearchOutput.Create(document.DocumentId, response, parse.GetValue(explain), language == "ru");
            await output.WriteLineAsync(parse.GetValue(searchJson) ? Serialize(result) : result.Format(language == "ru"))
                .ConfigureAwait(false);
            return response.NoRelevantResults && parse.GetValue(failOnEmpty) ? 3 : 0;
        });

        Add(new Command("list", "List documents in the local library."), async (parse, token) =>
        {
            using var library = await OpenLibraryAsync(parse, token).ConfigureAwait(false);
            foreach (var item in await library.DocumentService.ListAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var document = item.Document;
                await output.WriteLineAsync($"{document.DocumentId:D}\t{document.IndexState}\t{document.FilePath}")
                    .ConfigureAwait(false);
            }
            return 0;
        }, preload: false);

        var deleteId = new Argument<Guid>("doc-id");
        Add(new Command("delete", "Delete a document index and its library record.") { deleteId }, async (parse, token) =>
        {
            using var library = await OpenLibraryAsync(parse, token).ConfigureAwait(false);
            Guid id = parse.GetValue(deleteId);
            if (await library.DocumentService.GetAsync(id, token).ConfigureAwait(false) is null)
            {
                throw new CliUsageException($"Unknown document ID: {id:D}");
            }
            await library.DocumentService.DeleteAsync(id, token).ConfigureAwait(false);
            return 0;
        }, preload: false);

        var clearHistory = new Option<bool>("--clear") { Description = "Permanently clear query history." };
        var historyJson = JsonOption();
        Add(new Command("history", "List or clear local query history.") { clearHistory, historyJson }, async (parse, token) =>
        {
            using var library = await OpenLibraryAsync(parse, token).ConfigureAwait(false);
            bool clear = parse.GetValue(clearHistory);
            if (clear)
            {
                await library.History.ClearAsync(token).ConfigureAwait(false);
            }

            var entries = clear ? [] : await library.History.ListAsync(token).ConfigureAwait(false);
            if (parse.GetValue(historyJson))
            {
                await output.WriteLineAsync(Serialize(new
                {
                    SchemaVersion = 1,
                    Entries = entries.Select(entry => new
                    {
                        entry.Query, Mode = entry.Mode.ToString().ToLowerInvariant(), entry.DocumentId, entry.TimestampUtc
                    })
                })).ConfigureAwait(false);
            }
            else if (clear)
            {
                await output.WriteLineAsync("History cleared.").ConfigureAwait(false);
            }
            else
            {
                foreach (var entry in entries)
                {
                    await output.WriteLineAsync(FormattableString.Invariant(
                        $"{entry.TimestampUtc:O}\t{entry.Mode}\t{entry.DocumentId:D}\t{entry.Query}")).ConfigureAwait(false);
                }
            }

            return 0;
        }, preload: false);

        var corpus = new Argument<string>("corpus.json");
        var baseline = new Option<string?>("--baseline") { Description = "Compare with the saved evaluation baseline." };
        var writeHybridBaseline = new Option<string?>("--write-hybrid-baseline")
        {
            Description = "Save this hybrid evaluation as a separate baseline."
        };
        var embeddingBackend = new Option<string?>("--embedding-backend") { Description = "Embedding backend: cpu or vulkan." };
        embeddingBackend.AcceptOnlyFromAmong("cpu", "vulkan");
        var heldOut = new Option<string?>("--held-out") { Description = "Check off-topic questions against every hybrid document." };
        var evalJson = JsonOption();
        Add(new Command("eval", "Evaluate a corpus in temporary storage using the demo dictionary.")
            { corpus, baseline, writeHybridBaseline, embeddingBackend, heldOut, evalJson }, async (parse, token) =>
        {
            string? baselinePath = parse.GetValue(baseline);
            string? model = ResolveEmbeddingModel(parse);
            string? hybridBaseline = parse.GetValue(writeHybridBaseline);
            if (parse.GetValue(heldOut) is not null && model is null)
                throw new CliUsageException("--held-out requires an embedding model.");
            if (hybridBaseline is not null && model is null)
            {
                throw new CliUsageException("--write-hybrid-baseline requires --embedding-model.");
            }

            EvaluationBaseline? previous = baselinePath is null ? null :
                await EvaluationFiles.ReadAsync<EvaluationBaseline>(baselinePath, token).ConfigureAwait(false);
            EvaluationReport report = await CorpusEvaluation.EvaluateAsync(parse.GetValue(corpus)!,
                FixtureFont, model, parse.GetValue(embeddingBackend) == "cpu", parse.GetValue(rerankModel), parse.GetValue(heldOut), new LineProgress(error), token).ConfigureAwait(false);
            if (hybridBaseline is not null)
            {
                await File.WriteAllTextAsync(DocumentLibrary.ResolveSourcePath(hybridBaseline), Serialize(report.ToBaseline()) + "\n",
                    token).ConfigureAwait(false);
            }

            var eval = new EvalOutput(1, report, previous, previous is null ? null : report.ToBaseline().CompareTo(previous));
            // JSON uses a fixed line ending for byte-for-byte comparisons across platforms.
            await (parse.GetValue(evalJson) ? output.WriteAsync(Serialize(eval) + "\n") : output.WriteLineAsync(eval.Format()))
                .ConfigureAwait(false);
            return 0;
        });

        var answerLength = new Option<string?>("--answer-length") { Recursive = true, Description = "Answer length (brief or detailed)." };
        answerLength.AcceptOnlyFromAmong("brief", "detailed");
        root.Options.Add(answerLength);
        var askFile = new Argument<string>("file");
        var question = new Argument<string>("question");
        var answerModel = new Option<string?>("--model") { Description = "Path to a local GGUF model." };
        var askJson = JsonOption();
        var ask = new Command("ask", "Answer a question about a local document.") { askFile, question, answerModel, askJson };
        Add(ask, async (parse, token) =>
        {
            string text = parse.GetValue(question)!;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new CliUsageException("Enter a question.");
            }

            sourcePath = RequireFile(parse.GetValue(askFile)!);
            using var library = await OpenLibraryAsync(parse, token, parse.GetValue(answerModel)).ConfigureAwait(false);
            var indexed = await library.Indexing.IndexAsync(sourcePath,
                new IndexingRequest { RawProgress = new CliProgress(error), BuildSemanticIndex = parse.GetValue(embeddingModel) is not null }, null, token).ConfigureAwait(false);
            if (parse.GetValue(embeddingModel) is not null)
            {
                await CorpusEvaluation.RequireVectorsAsync(indexed, indexed.ToResult().Document, token).ConfigureAwait(false);
            }
            bool json = parse.GetValue(askJson);

            Guid id = indexed.ToResult().Document.DocumentId;
            var updates = parse.GetValue(answerLength) is { } length
                ? library.Answers.AskAsync(id, text, (await library.Settings.LoadAsync(token).ConfigureAwait(false)).DefaultSensitivity,
                    length == "brief" ? AnswerLength.Brief : AnswerLength.Detailed, token)
                : library.Answers.AskAsync(id, text, token);
            return await WriteAnswerAsync(updates, json, output, error, token).ConfigureAwait(false);
        });

        var answerSet = new Argument<string>("set.json");
        var evaluationModel = new Option<string>("--model") { Required = true, Description = "Path to a local GGUF model." };
        var comparisonModel = new Option<string?>("--compare-model")
        {
            Description = "Measure another local answer model on the same indexed corpus."
        };
        var evaluationBackend = new Option<string?>("--backend") { Description = "Measure one backend (cpu or vulkan)." };
        evaluationBackend.AcceptOnlyFromAmong("cpu", "vulkan");
        var answerEval = new Command("answer-eval", "Measure answer quality and resource usage on a local corpus.")
            { answerSet, evaluationModel, evaluationBackend, comparisonModel };
        Add(answerEval, async (parse, token) =>
        {
            var report = await AnswerEvaluation.RunAsync(parse.GetValue(answerSet)!, parse.GetValue(evaluationModel)!,
                FixtureFont, ResolveEmbeddingModel(parse),
                parse.GetValue(comparisonModel) is { } second ? Path.GetFullPath(RequireFile(second)) : null,
                parse.GetValue(evaluationBackend) switch
                {
                    "cpu" => AnswerBackend.Cpu,
                    "vulkan" => AnswerBackend.Vulkan,
                    _ => null
                }, parse.GetValue(answerLength) == "brief" ? AnswerLength.Brief : AnswerLength.Detailed,
                new LineProgress(error), token).ConfigureAwait(false);
            await output.WriteAsync(Serialize(report) + "\n").ConfigureAwait(false);
            return 0;
        });

        var benchPath = new Argument<string?>("file")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "PDF file or a JSON workload recipe with pages and seed."
        };
        var generate = new Option<bool>("--generate") { Description = "Generate a deterministic 1500-page PDF." };
        var queries = new Option<string?>("--queries") { Description = "UTF-8 file with one Smart query per line." };
        var benchJson = JsonOption();
        var benchEmbeddingBackend = new Option<string?>("--embedding-backend") { Description = "Embedding backend: cpu or vulkan." };
        benchEmbeddingBackend.AcceptOnlyFromAmong("cpu", "vulkan");
        Add(new Command("bench", "Measure PDF indexing and warm search in temporary storage.")
            { benchPath, generate, queries, benchEmbeddingBackend, benchJson }, async (parse, token) =>
        {
            string? path = parse.GetValue(benchPath);
            if (parse.GetValue(generate) == (path is not null))
            {
                throw new CliUsageException("Supply a PDF file, a JSON workload recipe, or --generate.");
            }

            string? queryPath = parse.GetValue(queries);
            string? embedding = ResolveEmbeddingModel(parse);
            string[] inputs = queryPath is null ? PdfBenchmark.DefaultQueries(embedding is not null) :
                [.. (await File.ReadAllLinesAsync(RequireFile(queryPath), token).ConfigureAwait(false))
                    .Where(line => !string.IsNullOrWhiteSpace(line))];
            if (inputs.Length == 0)
            {
                throw new CliUsageException("Supply at least one nonempty benchmark query.");
            }

            await LocalSearchLibrary.PreloadDictionariesAsync().WaitAsync(token).ConfigureAwait(false);
            var report = await PdfBenchmark.RunAsync(path is null ? null : RequireFile(path), inputs, FixtureFont,
                embedding, parse.GetValue(benchEmbeddingBackend) == "cpu", new CliProgress(error), token).ConfigureAwait(false);
            await output.WriteLineAsync(parse.GetValue(benchJson)
                ? Serialize(new BenchmarkOutput(1, report)) : BenchmarkOutput.Format(report)).ConfigureAwait(false);
            return 0;
        });

        var parsed = root.Parse(args);
        if (parsed.Errors.Count > 0)
        {
            if (parsed.CommandResult.Command == search || parsed.CommandResult.Command == ask ||
                parsed.CommandResult.Command == answerEval || args.FirstOrDefault() is "ask" or "answer-eval")
            {
                string name = parsed.CommandResult.Command == search ? "search" :
                    parsed.CommandResult.Command == answerEval || args.FirstOrDefault() == "answer-eval" ? "answer-eval" : "ask";
                await error.WriteLineAsync($"Invalid {name} arguments. Run sfs {name} --help for usage.").ConfigureAwait(false);
                return 1;
            }

            foreach (var diagnostic in parsed.Errors)
            {
                await error.WriteLineAsync(diagnostic.Message).ConfigureAwait(false);
            }

            return 1;
        }

        try
        {
            return await parsed.InvokeAsync(new InvocationConfiguration
            {
                Output = output,
                Error = error,
                EnableDefaultExceptionHandler = false,
                ProcessTerminationTimeout = TimeSpan.FromSeconds(15)
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Cancelled.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception exception)
        {
            // Invalid arguments and evaluation metadata are usage errors (1).
            // Document, index, storage and unexpected execution failures use 2.
            int exitCode = exception is CliUsageException or EvaluationDataException ? 1 : 2;
            string message = exception switch
            {
                DocumentProcessingException { Code: DocumentErrorCode.SourceUnavailable } =>
                    DocumentMessage(DocumentErrorCode.SourceUnavailable, $"The source file is missing, locked, or unreadable: '{sourcePath}'.",
                        $"Исходный файл отсутствует, заблокирован или недоступен для чтения: '{sourcePath}'."),
                DocumentProcessingException { Code: DocumentErrorCode.IndexStorageFailed } =>
                    DocumentMessage(DocumentErrorCode.IndexStorageFailed, "Could not write or publish the index in local storage.",
                        "Не удалось записать или опубликовать индекс в локальном хранилище."),
                DocumentProcessingException
                    { Code: DocumentErrorCode.InsufficientDiskSpace, RequiredBytes: long requiredBytes } =>
                    DiskSpaceMessage(requiredBytes),
                DocumentProcessingException { Code: DocumentErrorCode.CorruptedDocument } =>
                    DocumentMessage(DocumentErrorCode.CorruptedDocument, "The document is damaged or could not be read.",
                        "Документ повреждён или не удалось его прочитать."),
                DocumentProcessingException documentError => $"{documentError.Code}: {documentError.Message}",
                _ when LocalSearchLibrary.IsDatabaseInUse(exception) => "Storage busy.",
                CliUsageException => exception.Message,
                EvaluationDataException or CliStorageException => exception.Message,
                _ => "The operation failed."
            };
            bool debug = parsed.GetValue(verbose) || Environment.GetEnvironmentVariable("SFS_DEBUG") == "1";
            Exception trace = exception is CliStorageException { InnerException: { } cause } ? cause : exception;
            await error.WriteLineAsync(debug ? $"{message}{Environment.NewLine}{trace.GetType().FullName}{Environment.NewLine}{trace.StackTrace}" : message)
                .ConfigureAwait(false);
            return exitCode;
        }

        async Task<LocalSearchLibrary> OpenLibraryAsync(ParseResult parse, CancellationToken token, string? modelPath = null)
        {
            LocalSearchLibrary library;
            try
            {
                library = new LocalSearchLibrary(parse.GetValue(dataDir), indexVolumeSpace, modelPath,
                    embeddingModelPath: ResolveEmbeddingModel(parse), rerankModelPath: parse.GetValue(rerankModel), repairVectors: false);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Construction validates the storage paths before opening the library or reading its contents.
                throw new CliStorageException(exception);
            }
            try
            {
                await library.Documents.RecoverInterruptedBuildsAsync(token).ConfigureAwait(false);
                return library;
            }
            catch
            {
                library.Dispose();
                throw;
            }
        }

        string? ResolveEmbeddingModel(ParseResult parse) => parse.GetValue(embeddingModel) is { } model
            ? Path.GetFullPath(RequireFile(model)) : null;

        void Add(Command command, Func<ParseResult, CancellationToken, Task<int>> action, bool preload = true)
        {
            command.SetAction(async (parse, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (preload)
                {
                    _ = LocalSearchLibrary.PreloadDictionariesAsync();
                }
                return await action(parse, token).ConfigureAwait(false);
            });
            root.Subcommands.Add(command);
        }

        string DocumentMessage(DocumentErrorCode code, string english, string russian) =>
            $"{code}: {(parsed.GetValue(lang) ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) switch
            {
                "ru" => russian,
                _ => english
            }}";

        string DiskSpaceMessage(long requiredBytes)
        {
            const long bytesPerMiB = 1024 * 1024;
            long mebibytes = requiredBytes / bytesPerMiB + (requiredBytes % bytesPerMiB == 0 ? 0 : 1);
            return DocumentMessage(DocumentErrorCode.InsufficientDiskSpace,
                FormattableString.Invariant($"Insufficient disk space. Required: {mebibytes} MiB."),
                FormattableString.Invariant($"Недостаточно места на диске. Требуется {mebibytes} МиБ."));
        }
    }

    internal static async Task<int> WriteAnswerAsync(IAsyncEnumerable<AnswerUpdate> updates, bool json,
        TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        AnswerResult? result = null;
        await foreach (var update in updates.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (update.Result is { } final)
            {
                result = final;
            }
        }

        if (result is null)
        {
            await error.WriteLineAsync("The answer could not be generated.").ConfigureAwait(false);
            return 2;
        }

        bool ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        if (json)
        {
            await output.WriteLineAsync(Serialize(new
            {
                SchemaVersion = 1, result.Text, Outcome = result.Outcome.ToString(),
                Partial = result.Outcome == AnswerOutcome.Partial,
                result.NoAnswer, result.Unverified, ModelStatus = result.ModelStatus.ToString(),
                Backend = result.Backend?.ToString(), result.InvalidCitationCount, result.Timings,
                Citations = result.Citations.Select(citation => new { citation.Number, citation.FragmentIds })
            })).ConfigureAwait(false);
        }
        else if (result.Outcome is AnswerOutcome.Completed or AnswerOutcome.Partial)
        {
            await output.WriteLineAsync(result.Text).ConfigureAwait(false);
            if (result.Outcome == AnswerOutcome.Partial)
            {
                await output.WriteLineAsync(ru ? "Точного ответа нет — ближайшее в документе"
                    : "No exact answer — closest in the document").ConfigureAwait(false);
            }
            if (result.Unverified)
            {
                await error.WriteLineAsync("The answer has no verified citations.").ConfigureAwait(false);
            }
        }
        else if (result.NoAnswer)
        {
            await output.WriteLineAsync(ru ? "В документе ответа не найдено" : "No answer found in the document")
                .ConfigureAwait(false);
        }
        else
        {
            await error.WriteLineAsync($"Answer status: {result.Outcome} ({result.ModelStatus}).").ConfigureAwait(false);
        }

        return result.Outcome is AnswerOutcome.Completed or AnswerOutcome.Partial or AnswerOutcome.NoAnswer ? 0 : 2;
    }

    private static string FixtureFont => Path.Combine(AppContext.BaseDirectory, "fixtures", "fonts", "DejaVuSans.ttf");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, NewLine = "\n" };

    private static Option<bool> JsonOption() => new("--json") { Description = "Write schema-versioned JSON." };

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static string RequireFile(string path)
    {
        string local = DocumentLibrary.ResolveSourcePath(path);
        return File.Exists(local) ? path : throw new CliUsageException($"File not found: '{path}'.");
    }

    private sealed class CliUsageException(string message) : Exception(message);

    private sealed class CliStorageException(Exception innerException) : Exception(innerException.Message, innerException);

    private sealed class LineProgress(TextWriter writer) : IProgress<string>
    {
        public void Report(string value) => writer.WriteLine(value);
    }

    private sealed class CliProgress(TextWriter writer) : IProgress<IndexingProgress>
    {
        private readonly Dictionary<IndexingStage, (long Units, int Updates)> _observed = [];

        public void Report(IndexingProgress value)
        {
            if (value.Message is { } message)
            {
                writer.WriteLine(message);
            }

            var (previous, updates) = _observed.GetValueOrDefault(value.Stage);
            int budget = value.Stage == IndexingStage.Extracting ? 72 : 8;
            long minimumInterval = value.Stage == IndexingStage.Hashing ? 16 * 1024 * 1024 : 100;
            long interval = value.TotalUnits is { } size
                ? Math.Max(minimumInterval, (size - 1) / budget + 1)
                : minimumInterval << Math.Max(0, updates - 1);
            if (updates == 0 || (value.ProcessedUnits > previous &&
                (value.ProcessedUnits == value.TotalUnits || (updates < budget && value.ProcessedUnits - previous >= interval))))
            {
                _observed[value.Stage] = (value.ProcessedUnits, updates + 1);
                writer.WriteLine(value.TotalUnits is { } total
                    ? $"{value.Stage}: {value.ProcessedUnits}/{total}"
                    : $"{value.Stage}: {value.ProcessedUnits}");
            }
        }
    }
}

