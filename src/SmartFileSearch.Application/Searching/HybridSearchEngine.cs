using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics.Tensors;
using SmartFileSearch.Answers;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Indexing;
using SmartFileSearch.Search.Query;

namespace SmartFileSearch.Application.Searching;

internal sealed class HybridSearchEngine(ISearchEngine lexical, SemanticIndex semantic, IEmbeddingGenerator generator,
    LuceneDocumentIndex index, IThesaurusProvider thesaurus, LlamaReranker? reranker = null) : ISearchEngine
{
    private const int Depth = 50;
    private const double RankConstant = 4;
    private const double SemanticWeight = 1;
    private const double KeywordSemanticWeight = 0.002;
    private const double GenericHitWeight = 0.12;
    private const float QuestionSimilarity = 0.33f;
    private const float QuestionMargin = 0.12f;
    private const float KeywordSimilarity = 0.55f;
    private const int SnippetLength = 240;
    private readonly QueryParser _parser = new();

    public async Task<SearchResponse> SearchAsync(Guid documentId, SearchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        long start = Stopwatch.GetTimestamp();
        if (query.Mode != SearchMode.Smart || string.IsNullOrWhiteSpace(query.Text) ||
            await semantic.GetReadyAsync(documentId, cancellationToken).ConfigureAwait(false) is not { } ready)
        {
            return await lexical.SearchAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }

        var parsed = _parser.Parse(query, await thesaurus.GetSnapshotAsync(cancellationToken).ConfigureAwait(false), cancellationToken);
        // Literal syntax and negation are hard search constraints that cosine similarity cannot enforce.
        if (parsed.Concepts.IsEmpty || !parsed.Exclusions.IsEmpty ||
            parsed.Concepts.Any(concept => concept.IsNegated || concept.Kind is not ConceptKind.Term))
        {
            return await lexical.SearchAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }

        bool isQuestion = IsQuestion(query.Text);
        float minimum = isQuestion ? QuestionSimilarity : KeywordSimilarity;
        var embedding = await generator.EmbedQueryAsync(ready.ModelId, query.Text, cancellationToken).ConfigureAwait(false);
        var neighbors = embedding is null ? [] : ready.File.Top(embedding, Depth, minimum, cancellationToken);
        if (neighbors.Length == 0)
        {
            return await lexical.SearchAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }

        var baseline = await lexical.SearchAsync(documentId, query with { MaxResults = Math.Max(Depth, query.MaxResults) },
            cancellationToken).ConfigureAwait(false);
        double weight = isQuestion ? SemanticWeight : KeywordSemanticWeight;
        if (isQuestion)
        {
            // When many partial matches omit the subject, give the remaining original
            // concepts their own weight in the query vector. Never generate new terms.
            string? focus = UnmatchedTerms(parsed.Concepts, baseline.Results);
            if (focus is not null && await generator.EmbedQueryAsync(ready.ModelId, focus, cancellationToken)
                .ConfigureAwait(false) is { } subject && subject.Length == embedding!.Length)
            {
                var combined = new float[subject.Length];
                TensorPrimitives.MultiplyAdd(embedding, 0.25f, subject, combined);
                float norm = TensorPrimitives.Norm(combined);
                if (norm > 0)
                {
                    TensorPrimitives.Divide(combined, norm, combined);
                    var focused = ready.File.Top(combined, Depth, minimum, cancellationToken);
                    if (focused.Length > 0)
                    {
                        neighbors = focused;
                        // Prefer the subject over an equally ranked partial lexical match.
                        weight = 1.05;
                    }
                }
            }

            neighbors = WithinQuestionMargin(neighbors);
        }

        Fragment[]? fragments;
        try
        {
            fragments = await index.ReadFragmentsAsync(documentId, ready.Generation,
                [.. neighbors.Select(neighbor => neighbor.Ordinal)], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SemanticIndex.IsVectorFailure(exception))
        {
            fragments = null;
        }

        if (fragments is null || generator.Inspect().ModelId != ready.ModelId)
        {
            return await lexical.SearchAsync(documentId, query, cancellationToken).ConfigureAwait(false);
        }

        // Keyword queries retain their lexical order when a match is available. Natural questions
        // give semantic evidence more influence over the ranking.
        var fused = Fuse(baseline.Results, fragments, [.. neighbors.Select(neighbor => neighbor.Similarity)], int.MaxValue,
            weight, conceptCount: parsed.Concepts.Length);
        if (isQuestion && reranker is not null && fused.Length > 1)
        {
            var candidates = fused.Take(Depth).ToArray();
            string[] passages = [.. candidates.Select(hit => string.Join('\n', hit.SectionPath.Headings.Append(hit.Text)))];
            if (await reranker.ScoreAsync(query.Text, passages, cancellationToken).ConfigureAwait(false) is { } scores)
            {
                // Stable ties retain fused order. Only the candidate prefix is reordered.
                fused = [.. candidates.Select((hit, i) => hit with { Score = scores[i] })
                    .OrderByDescending(hit => hit.Score), .. fused.Skip(candidates.Length)];
            }
        }

        fused = SelectResults(fused, query.MaxResults, query.ReservedSemanticResults);
        return baseline with
        {
            Results = fused, NoRelevantResults = fused.IsEmpty,
            Diagnostics = baseline.Diagnostics with { Total = Stopwatch.GetElapsedTime(start) }
        };
    }

    internal static (int Ordinal, float Similarity)[] WithinQuestionMargin((int Ordinal, float Similarity)[] sorted) =>
        sorted.Length == 0 ? [] : [.. sorted.TakeWhile(hit =>
            hit.Similarity >= Math.Max(QuestionSimilarity, sorted[0].Similarity - QuestionMargin))];

    internal async Task<SearchResponse?> SemanticOnlyAsync(Guid documentId, SearchQuery query,
        CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        if (await semantic.GetReadyAsync(documentId, cancellationToken).ConfigureAwait(false) is not { } ready ||
            await generator.EmbedQueryAsync(ready.ModelId, query.Text, cancellationToken).ConfigureAwait(false) is not { } vector)
        {
            return null;
        }

        var neighbors = ready.File.Top(vector, Math.Min(query.MaxResults, ready.File.Count), -1f, cancellationToken);
        var fragments = await index.ReadFragmentsAsync(documentId, ready.Generation,
            [.. neighbors.Select(hit => hit.Ordinal)], cancellationToken).ConfigureAwait(false);
        if (fragments is null || generator.Inspect().ModelId != ready.ModelId)
        {
            return null;
        }

        var results = fragments.Select((fragment, i) => SemanticResult(fragment, i + 1,
            neighbors[i].Similarity, neighbors[i].Similarity)).ToImmutableArray();
        return new(results, results.IsEmpty, new(default, default, default, default, Stopwatch.GetElapsedTime(start)));
    }

    internal static string? UnmatchedTerms(ImmutableArray<Concept> concepts, ImmutableArray<SearchResult> results)
    {
        if (results.Length < 10)
        {
            return null;
        }

        var matched = results.SelectMany(hit => hit.Explanation.ConceptMatches)
            .Select(match => match.ConceptIndex).ToHashSet();
        if (matched.Count < 2 || matched.Count >= concepts.Length)
        {
            return null;
        }

        return string.Join(' ', concepts.Where((_, i) => !matched.Contains(i)).Select(concept => concept.Original));
    }

    internal static bool IsQuestion(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.EndsWith("?", StringComparison.Ordinal))
        {
            return true;
        }

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 3 && words[0].ToLowerInvariant() is "how" or "what" or "where" or "when" or "who" or "why" or
            "which" or "can" or "could" or "should" or "как" or "что" or "где" or "когда" or "кто" or "почему" or
            "чем" or "куда" or "откуда" or "зачем" or "отчего" or "какой" or "какая" or "какие";
    }

    internal static ImmutableArray<SearchResult> Fuse(ImmutableArray<SearchResult> lexical,
        IReadOnlyList<Fragment> semantic, IReadOnlyList<float> similarities, int limit, double semanticWeight = SemanticWeight,
        int reservedSemantic = 0, int conceptCount = int.MaxValue)
    {
        var entries = new List<RankedHit>(lexical.Length + semantic.Count);
        var fragmentToEntry = new Dictionary<int, int>();
        for (int i = 0; i < lexical.Length; i++)
        {
            var evidence = lexical[i].Explanation with { LexicalRank = i + 1 };
            bool generic = semanticWeight > KeywordSemanticWeight && !evidence.ConceptMatches.IsEmpty &&
                evidence.ConceptMatches.Length < conceptCount &&
                evidence.ConceptMatches.All(match => match.AtIdfFloor);
            entries.Add(new(lexical[i] with { Explanation = evidence }, (generic ? GenericHitWeight : 1) / (RankConstant + i + 1), i));
            foreach (int ordinal in lexical[i].FragmentIds)
            {
                fragmentToEntry.TryAdd(ordinal, i);
            }
        }

        var ranked = new HashSet<int>();
        for (int i = 0; i < semantic.Count; i++)
        {
            var fragment = semantic[i];
            double score = semanticWeight / (RankConstant + i + 1);
            if (fragmentToEntry.TryGetValue(fragment.FragmentId, out int position))
            {
                // A merged lexical excerpt gets one contribution at its highest semantic rank.
                if (ranked.Add(position))
                {
                    var hit = entries[position];
                    entries[position] = hit with
                    {
                        Score = hit.Score + score,
                        Result = hit.Result with
                        {
                            Explanation = hit.Result.Explanation with { SemanticRank = i + 1, SemanticSimilarity = similarities[i] }
                        }
                    };
                }

                continue;
            }

            entries.Add(new(SemanticResult(fragment, i + 1, similarities[i], score), score, lexical.Length + i));
        }

        var ordered = entries.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Order)
            .Select(hit => hit.Result with { Score = hit.Score }).ToImmutableArray();
        return SelectResults(ordered, limit, reservedSemantic);
    }

    private static ImmutableArray<SearchResult> SelectResults(ImmutableArray<SearchResult> ordered, int limit, int reservedSemantic)
    {
        if (reservedSemantic > 0 && ordered.Length > limit)
        {
            int prefix = Math.Max(0, limit - reservedSemantic);
            var remaining = ordered.Skip(prefix).ToArray();
            var reserved = remaining.Where(hit => hit.Explanation.SemanticRank.HasValue)
                .OrderBy(hit => hit.Explanation.SemanticRank).Take(reservedSemantic).ToArray();
            var selected = reserved.ToHashSet();
            ordered = [.. ordered.Take(prefix), .. reserved, .. remaining.Where(hit => !selected.Contains(hit))];
        }

        return ordered.Length <= limit ? ordered : ordered[..limit];
    }

    private static SearchResult SemanticResult(Fragment fragment, int rank, float similarity, double score)
    {
        var explanation = new MatchExplanation([], 0, 0, 0, 0, 0, 0, false, 0)
        {
            SemanticRank = rank, SemanticSimilarity = similarity
        };
        int end = Math.Min(fragment.Text.Length, SnippetLength);
        if (end < fragment.Text.Length && end > 0 && char.IsHighSurrogate(fragment.Text[end - 1]))
        {
            end--;
        }

        return new SearchResult([fragment.FragmentId], fragment.Text, new TextRange(0, end), [],
            fragment.Location, fragment.SectionPath, score, similarity switch
            {
                >= 0.65f => RelevanceTier.High,
                >= 0.45f => RelevanceTier.Medium,
                _ => RelevanceTier.Low
            }, explanation) { SemanticOnly = true };
    }

    private sealed record RankedHit(SearchResult Result, double Score, int Order);
}
