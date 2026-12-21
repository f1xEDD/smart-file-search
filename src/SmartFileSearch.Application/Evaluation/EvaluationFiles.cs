using System.Text.Json;
using System.Text.Json.Serialization;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.Search.Evaluation;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Application.Evaluation;

public sealed class EvaluationDataException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public enum CorpusLayout { Plain, Columns, Tables }
public enum CorpusTextEncoding { Windows1251, Utf16Le }

public sealed record CorpusDocument(string Id, string Source, string Language, CorpusLayout Layout,
    FileFormat Format = FileFormat.Pdf, CorpusTextEncoding? Encoding = null);
public sealed record CorpusManifest(CorpusDocument[] Documents, string? Paraphrases = null);
internal sealed record ParaphraseSupplement(CorpusDocument[] Documents, EvaluationQuery[] Queries);
public sealed record EvaluationQuery(string Id, string Class, string Text, string Doc, SearchMode Mode,
    SearchSensitivity Sensitivity, Judgment[] Judgments);

/// <summary>Loads a corpus manifest and its sibling queries.json. Judgment anchors are whitespace-normalized ordinal substrings
/// unique to the specified document. Grade 3 is a direct answer, 2 substantially relevant,
/// 1 partially relevant and 0 explicitly irrelevant. An empty judgment list denotes a no-answer query.</summary>
public sealed record EvaluationFiles(string Directory, CorpusDocument[] Documents, EvaluationQuery[] Queries)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static Task<EvaluationFiles> LoadAsync(string manifestPath, CancellationToken cancellationToken) =>
        LoadAsync(manifestPath, includeParaphrases: false, cancellationToken);

    internal static async Task<EvaluationFiles> LoadAsync(string manifestPath, bool includeParaphrases,
        CancellationToken cancellationToken)
    {
        var manifest = await ReadAsync<CorpusManifest>(manifestPath, cancellationToken).ConfigureAwait(false);
        string directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var queries = await ReadAsync<EvaluationQuery[]>(Path.Combine(directory, "queries.json"), cancellationToken)
            .ConfigureAwait(false);
        if (includeParaphrases && manifest.Paraphrases is { } supplementPath)
        {
            var supplement = await ReadAsync<ParaphraseSupplement>(Path.GetFullPath(supplementPath, directory), cancellationToken)
                .ConfigureAwait(false);
            manifest = manifest with { Documents = [.. manifest.Documents, .. supplement.Documents] };
            queries = [.. queries, .. supplement.Queries];
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (manifest.Documents is not { Length: > 0 } || manifest.Documents.Any(doc => doc is null ||
                string.IsNullOrWhiteSpace(doc.Id) || string.IsNullOrWhiteSpace(doc.Source) ||
                string.IsNullOrWhiteSpace(doc.Language) || !ids.Add(doc.Id) ||
                (doc.Encoding.HasValue && doc.Format is not (FileFormat.Txt or FileFormat.Markdown))))
        {
            throw new EvaluationDataException("Corpus documents must have unique IDs, a source and a language.");
        }

        var queryIds = new HashSet<string>(StringComparer.Ordinal);
        if (queries.Length == 0)
        {
            throw new EvaluationDataException("The corpus must include queries.");
        }

        foreach (EvaluationQuery query in queries)
        {
            var anchors = new HashSet<(string, string)>();
            if (query is not null && !string.IsNullOrWhiteSpace(query.Id) && !queryIds.Add(query.Id))
            {
                throw new EvaluationDataException($"Duplicate query ID: '{query.Id}'.");
            }
            if (query is null || string.IsNullOrWhiteSpace(query.Id) ||
                string.IsNullOrWhiteSpace(query.Class) || string.IsNullOrWhiteSpace(query.Text) ||
                !ids.Contains(query.Doc) || query.Judgments is null || query.Judgments.Any(item => item is null || item.Doc != query.Doc ||
                    string.IsNullOrWhiteSpace(item.Anchor) || item.Grade is < 0 or > 3 || !anchors.Add((item.Doc, AnchorScoring.NormalizeAnchor(item.Anchor)))) ||
                (query.Judgments.Length > 0 && !query.Judgments.Any(item => item.Grade > 0)))
            {
                throw new EvaluationDataException($"Invalid query or judgments: '{query?.Id}'.");
            }
        }

        return new EvaluationFiles(directory, manifest.Documents, queries);
    }

    public static async Task<T> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        path = RequireLocalInputFile(path);
        await using var stream = File.OpenRead(path);
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken).ConfigureAwait(false) ??
                throw new EvaluationDataException($"Expected JSON data in '{path}'.");
        }
        catch (JsonException exception)
        {
            throw new EvaluationDataException($"Invalid JSON in '{path}'.", exception);
        }
    }

    internal static string RequireLocalInputFile(string path, string? baseDirectory = null)
    {
        string local;
        try
        {
            local = LocalPath.Resolve(baseDirectory is null ? path : Path.GetFullPath(path, baseDirectory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new EvaluationDataException($"Invalid evaluation input path '{path}': {exception.Message}", exception);
        }

        return File.Exists(local) ? local : throw new EvaluationDataException($"Evaluation input file not found: '{local}'.");
    }
}
