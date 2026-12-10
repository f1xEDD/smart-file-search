using System.Collections.Frozen;
using System.Collections.Immutable;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Indexes direct thesaurus relationships for positional lookup.</summary>
public sealed class ThesaurusIndex
{
    private readonly FrozenDictionary<(int Length, string FirstVariant), ImmutableArray<Edge>> _edges;

    public ThesaurusIndex(ThesaurusSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        var terms = new Dictionary<string, NormalizedTerm>(StringComparer.Ordinal);
        var declared = new Dictionary<RelationKey, (Edge Edge, ThesaurusDirection Direction, int Layer)>();
        for (int layer = 0; layer < snapshot.Sources.Length; layer++)
        {
            ThesaurusSource source = snapshot.Sources[layer];
            if (!source.IsEnabled)
            {
                continue;
            }

            foreach (ThesaurusRelation relation in source.Relations)
            {
                NormalizedTerm from = Normalize(relation.From);
                foreach (string target in relation.To)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    NormalizedTerm to = Normalize(target);
                    if (from.Positions.IsEmpty || to.Positions.IsEmpty || from.Exact == to.Exact)
                    {
                        continue;
                    }

                    var edge = new Edge(relation.From, from, target, to, relation.Type, relation.Weight, source);
                    declared[edge.Key] = (edge, relation.Direction, layer);
                }
            }
        }

        // Resolve layer overrides before adding reverse edges so a direction change removes the old reverse edge.
        var buckets = new Dictionary<(int, string), ImmutableArray<Edge>.Builder>();
        foreach (var entry in declared.Values.OrderBy(entry => entry.Layer)
                     .ThenBy(entry => entry.Edge.FromText, StringComparer.Ordinal)
                     .ThenBy(entry => entry.Edge.ToText, StringComparer.Ordinal)
                     .ThenBy(entry => entry.Edge.Type))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddEdge(entry.Edge);
            if (entry.Direction == ThesaurusDirection.Both)
            {
                Edge edge = entry.Edge;
                AddEdge(new Edge(edge.ToText, edge.To, edge.FromText, edge.From, edge.Type, edge.Weight, edge.Source));
            }
        }

        _edges = buckets.ToFrozenDictionary(bucket => bucket.Key, bucket => bucket.Value.ToImmutable());

        NormalizedTerm Normalize(string term)
        {
            if (!terms.TryGetValue(term, out NormalizedTerm? normalized))
            {
                normalized = NormalizedTerm.Analyze(term);
                terms.Add(term, normalized);
            }

            return normalized;
        }

        void AddEdge(Edge edge)
        {
            foreach (string variant in edge.From.Positions[0])
            {
                var key = (edge.From.Positions.Length, variant);
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = ImmutableArray.CreateBuilder<Edge>();
                    buckets.Add(key, bucket);
                }

                bucket.Add(edge);
            }
        }
    }

    /// <summary>Returns direct matches for the entire term or phrase. Target terms retain their dictionary spelling.</summary>
    public IReadOnlyList<(string TargetTerm, ThesaurusRelationType Type, double Weight, ThesaurusSource Source)> Lookup(
        string term)
    {
        NormalizedTerm query = NormalizedTerm.Analyze(term);
        if (query.Positions.IsEmpty)
        {
            return [];
        }

        var matches = new HashSet<Edge>();
        foreach (string variant in query.Positions[0])
        {
            if (_edges.TryGetValue((query.Positions.Length, variant), out var bucket))
            {
                foreach (Edge edge in bucket)
                {
                    if (edge.To.Exact != query.Exact && edge.From.Matches(query))
                    {
                        matches.Add(edge);
                    }
                }
            }
        }

        return matches.OrderByDescending(edge => edge.Weight)
            .ThenBy(edge => edge.Type)
            .ThenBy(edge => edge.ToText, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.FilePath, StringComparer.Ordinal)
            .ThenBy(edge => edge.Source.Name, StringComparer.Ordinal)
            .ThenBy(edge => edge.FromText, StringComparer.Ordinal)
            .DistinctBy(edge => (edge.To.LemmaKey, edge.Type))
            .Select(edge => (edge.ToText, edge.Type, edge.Weight, edge.Source)).ToImmutableArray();
    }

    private readonly record struct RelationKey(string From, string To, ThesaurusRelationType Type);

    private sealed record Edge(string FromText, NormalizedTerm From, string ToText, NormalizedTerm To,
        ThesaurusRelationType Type, double Weight, ThesaurusSource Source)
    {
        public RelationKey Key => new(From.LemmaKey, To.LemmaKey, Type);
    }
}
