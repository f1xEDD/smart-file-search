using System.Collections.Immutable;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Search.Query;

internal abstract class QueryExpansionStage : IQueryExpansionStage
{
    public abstract int Order { get; }
    protected bool IncludesExclusions { get; init; }
    protected bool RunsInExactMode { get; init; }

    public virtual Task<ParsedQuery> ExpandAsync(
        ExpansionContext context, ParsedQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(Apply(context, query, cancellationToken));

    internal ParsedQuery Apply(ExpansionContext context, ParsedQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return context.Mode == SearchMode.Exact && !RunsInExactMode
            ? query
            : Append(query, IncludesExclusions, concept => GetExpansions(context, concept, cancellationToken),
                cancellationToken);
    }

    protected abstract IEnumerable<QueryExpansion> GetExpansions(
        ExpansionContext context, Concept concept, CancellationToken cancellationToken);

    internal static ParsedQuery Append(ParsedQuery query, bool includesExclusions,
        Func<Concept, IEnumerable<QueryExpansion>> expand, CancellationToken cancellationToken) =>
        query with
        {
            Concepts = AppendTo(query.Concepts, expand, cancellationToken),
            Exclusions = includesExclusions ? AppendTo(query.Exclusions, expand, cancellationToken) : query.Exclusions
        };

    // Declared separately so both the snapshot-backed stage and pure stages keep the same append semantics.
    private static ImmutableArray<Concept> AppendTo(ImmutableArray<Concept> concepts,
        Func<Concept, IEnumerable<QueryExpansion>> expand, CancellationToken cancellationToken)
    {
        var result = ImmutableArray.CreateBuilder<Concept>(concepts.Length);
        foreach (var concept in concepts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(concept with { Expansions = concept.Expansions.AddRange(expand(concept)) });
        }

        return result.MoveToImmutable();
    }
}
