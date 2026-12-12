using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using SmartFileSearch.Application.Evaluation;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Cli;

public static class SfsCli
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        var root = new RootCommand("Smart File Search. Exit codes: 0 success, 1 input, 2 document/index/storage, 3 empty on request, 130 cancelled.");
        var dataDir = new Option<string?>("--data-dir")
        {
            Recursive = true,
            Description = "Local library directory (default: LocalApplicationData)."
        };
        root.Options.Add(dataDir);
        var verbose = new Option<bool>("--verbose") { Recursive = true, Description = "Include exception details on errors." };
        root.Options.Add(verbose);

        var indexPath = new Argument<string>("file");
        var force = new Option<bool>("--force") { Description = "Rebuild even if the index is current." };
        var index = new Command("index", "Index a PDF, DOCX, TXT or Markdown document, or reuse its current index.") { indexPath, force };
        Add(index, async (parse, token) =>
        {
            string path = RequireFile(parse.GetValue(indexPath)!);
            using var library = OpenLibrary(parse);
            var indexed = await library.Indexer.IndexAsync(path, parse.GetValue(force), new CliProgress(error), token)
                .ConfigureAwait(false);
            await output.WriteLineAsync($"{indexed.Document.DocumentId:D}\t{(indexed.Reused ? "reused" : "indexed")}\t{indexed.Document.FilePath}")
                .ConfigureAwait(false);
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
        var failOnEmpty = new Option<bool>("--fail-on-empty");
        var searchJson = JsonOption();
        var search = new Command("search", "Search a local document or indexed document ID.")
            { target, query, exact, top, sensitivity, explain, searchJson, failOnEmpty, lang };
        Add(search, async (parse, token) =>
        {
            string value = parse.GetValue(target)!;
            string text = parse.GetValue(query)!;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new CliUsageException("Enter a query.");
            }

            using var library = OpenLibrary(parse);
            DocumentRecord document;
            if (!File.Exists(value) && Guid.TryParse(value, out Guid id))
            {
                document = await library.Documents.GetAsync(id, token).ConfigureAwait(false) ??
                    throw new CliUsageException($"Unknown document ID: {id:D}");
                if (document.IndexState != IndexState.Ready)
                {
                    throw new IOException($"The document index is {document.IndexState}. Run sfs index with the source document.");
                }
            }
            else
            {
                var indexed = await library.Indexer.IndexAsync(RequireFile(value), false, new CliProgress(error), token)
                    .ConfigureAwait(false);
                document = indexed.Document;
            }

            var request = new SearchQuery(text, parse.GetValue(exact) ? SearchMode.Exact : SearchMode.Smart,
                Enum.Parse<SearchSensitivity>(parse.GetValue(sensitivity)!, ignoreCase: true), parse.GetValue(top));
            SearchResponse response = await library.Search.SearchAsync(document.DocumentId, request, token)
                .ConfigureAwait(false);
            string language = parse.GetValue(lang) ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var result = SearchOutput.Create(document.DocumentId, response, parse.GetValue(explain), language == "ru");
            await output.WriteLineAsync(parse.GetValue(searchJson) ? Serialize(result) : result.Format(language == "ru"))
                .ConfigureAwait(false);
            return response.NoRelevantResults && parse.GetValue(failOnEmpty) ? 3 : 0;
        });

        Add(new Command("list", "List documents in the local library."), async (parse, token) =>
        {
            using var library = OpenLibrary(parse);
            foreach (var document in await library.Documents.ListAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                await output.WriteLineAsync($"{document.DocumentId:D}\t{document.IndexState}\t{document.FilePath}")
                    .ConfigureAwait(false);
            }
            return 0;
        }, preload: false);

        var deleteId = new Argument<Guid>("doc-id");
        Add(new Command("delete", "Delete a document index and its library record.") { deleteId }, async (parse, token) =>
        {
            using var library = OpenLibrary(parse);
            Guid id = parse.GetValue(deleteId);
            if (await library.Documents.GetAsync(id, token).ConfigureAwait(false) is null)
            {
                throw new CliUsageException($"Unknown document ID: {id:D}");
            }
            await library.Documents.DeleteAsync(id, token).ConfigureAwait(false);
            return 0;
        }, preload: false);

        var corpus = new Argument<string>("corpus.json");
        var baseline = new Option<string?>("--baseline") { Description = "Compare with the saved evaluation baseline." };
        var evalJson = JsonOption();
        Add(new Command("eval", "Evaluate a corpus in temporary storage using the demo dictionary.")
            { corpus, baseline, evalJson }, async (parse, token) =>
        {
            string? baselinePath = parse.GetValue(baseline);
            EvaluationBaseline? previous = baselinePath is null ? null :
                await EvaluationFiles.ReadAsync<EvaluationBaseline>(RequireFile(baselinePath), token).ConfigureAwait(false);
            EvaluationReport report = await CorpusEvaluation.EvaluateAsync(RequireFile(parse.GetValue(corpus)!),
                FixtureFont, new LineProgress(error), token).ConfigureAwait(false);
            var eval = new EvalOutput(1, report, previous, previous is null ? null : report.ToBaseline().CompareTo(previous));
            // JSON uses a fixed line ending for byte-for-byte comparisons across platforms.
            await (parse.GetValue(evalJson) ? output.WriteAsync(Serialize(eval) + "\n") : output.WriteLineAsync(eval.Format()))
                .ConfigureAwait(false);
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
        Add(new Command("bench", "Measure PDF indexing and warm search in temporary storage.")
            { benchPath, generate, queries, benchJson }, async (parse, token) =>
        {
            string? path = parse.GetValue(benchPath);
            if (parse.GetValue(generate) == (path is not null))
            {
                throw new CliUsageException("Supply a PDF file, a JSON workload recipe, or --generate.");
            }

            string? queryPath = parse.GetValue(queries);
            string[] inputs = queryPath is null ? PdfBenchmark.DefaultQueries() :
                [.. (await File.ReadAllLinesAsync(RequireFile(queryPath), token).ConfigureAwait(false))
                    .Where(line => !string.IsNullOrWhiteSpace(line))];
            if (inputs.Length == 0)
            {
                throw new CliUsageException("Supply at least one nonempty benchmark query.");
            }

            await LocalSearchLibrary.PreloadDictionariesAsync().WaitAsync(token).ConfigureAwait(false);
            var report = await PdfBenchmark.RunAsync(path is null ? null : RequireFile(path), inputs, FixtureFont,
                new CliProgress(error), token).ConfigureAwait(false);
            await output.WriteLineAsync(parse.GetValue(benchJson)
                ? Serialize(new BenchmarkOutput(1, report)) : BenchmarkOutput.Format(report)).ConfigureAwait(false);
            return 0;
        });

        var parsed = root.Parse(args);
        if (parsed.Errors.Count > 0)
        {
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
                DocumentProcessingException documentError => $"{documentError.Code}: {documentError.Message}",
                _ when LocalSearchLibrary.IsDatabaseInUse(exception) => $"Storage busy: {exception.Message}",
                _ => exception.Message
            };
            bool debug = parsed.GetValue(verbose) || Environment.GetEnvironmentVariable("SFS_DEBUG") == "1";
            await error.WriteLineAsync(debug ? $"{message}{Environment.NewLine}{exception}" : message).ConfigureAwait(false);
            return exitCode;
        }

        LocalSearchLibrary OpenLibrary(ParseResult parse) => new(parse.GetValue(dataDir));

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
    }

    private static string FixtureFont => Path.Combine(AppContext.BaseDirectory, "fixtures", "fonts", "DejaVuSans.ttf");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, NewLine = "\n" };

    private static Option<bool> JsonOption() => new("--json") { Description = "Write schema-versioned JSON." };

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static string RequireFile(string path) => File.Exists(path) ? path :
        throw new CliUsageException($"File not found: '{path}'.");

    private sealed class CliUsageException(string message) : Exception(message);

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

