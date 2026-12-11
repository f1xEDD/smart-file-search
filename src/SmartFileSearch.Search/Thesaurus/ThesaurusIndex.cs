using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Indexes direct thesaurus relationships for positional lookup.</summary>
public sealed class ThesaurusIndex
{
    private const double ReverseAbbreviationWeight = 0.8;
    private static readonly ConditionalWeakTable<ThesaurusSnapshot, CacheEntry> Cache = new();
    private readonly FrozenDictionary<string, ImmutableArray<Edge>> _edges;

    /// <summary>Gets the longest indexed source term in analyzer positions, or zero for an empty index.</summary>
    public int MaxTermTokens { get; }

    internal static ThesaurusIndex ForSnapshot(ThesaurusSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Cache.GetValue(snapshot, static _ => new CacheEntry());
        lock (entry.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return entry.Index ??= new ThesaurusIndex(snapshot, cancellationToken);
        }
    }

    public ThesaurusIndex(ThesaurusSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        var terms = new Dictionary<string, NormalizedTerm>(StringComparer.Ordinal);
        var declared = new Dictionary<RelationKey, Edge>();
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
                    if (from.Positions.IsEmpty || to.Positions.IsEmpty || from.LemmaKey == to.LemmaKey)
                    {
                        continue;
                    }

                    var edge = new Edge(relation.From, from, target, to, relation.Type, relation.Weight, source, layer);
                    RelationKey key = RelationKey.Create(from, to, relation.Type, relation.Direction);
                    if (!declared.TryGetValue(key, out Edge? previous) ||
                        layer > previous.Layer || (layer == previous.Layer && edge.Weight > previous.Weight))
                    {
                        declared[key] = edge;
                    }
                }
            }
        }

        var buckets = new Dictionary<string, ImmutableArray<Edge>.Builder>(StringComparer.Ordinal);
        int maxTermTokens = 0;
        foreach (var (key, edge) in declared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddEdge(edge);
            if (key.Direction == ThesaurusDirection.Both || edge.Type == ThesaurusRelationType.Abbreviation)
            {
                // An implicit reverse lets the full name match shortened text while preserving the declared weight.
                bool implicitReverse = key.Direction != ThesaurusDirection.Both;
                double weight = implicitReverse ? ReverseAbbreviationWeight : edge.Weight;
                AddEdge(new Edge(edge.ToText, edge.To, edge.FromText, edge.From, edge.Type, weight, edge.Source,
                    edge.Layer, implicitReverse));
            }
        }

        MaxTermTokens = maxTermTokens;
        _edges = buckets.ToFrozenDictionary(bucket => bucket.Key, bucket => bucket.Value.ToImmutable(),
            StringComparer.Ordinal);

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
            maxTermTokens = Math.Max(maxTermTokens, edge.From.Positions.Length);
            foreach (string variant in edge.From.Positions[0])
            {
                if (!buckets.TryGetValue(variant, out var bucket))
                {
                    bucket = ImmutableArray.CreateBuilder<Edge>();
                    buckets.Add(variant, bucket);
                }

                bucket.Add(edge);
            }
        }
    }

    /// <summary>Checks whether a searchable source term begins with the given analyzer positions.</summary>
    public bool HasTermStartingWith(string prefix)
    {
        NormalizedTerm query = NormalizedTerm.Analyze(prefix);
        return !query.Positions.IsEmpty && query.Positions.Length <= MaxTermTokens &&
            query.Positions[0].Any(variant => _edges.TryGetValue(variant, out var bucket) &&
                bucket.Any(edge => edge.From.StartsWith(query)));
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
            if (_edges.TryGetValue(variant, out var bucket))
            {
                foreach (Edge edge in bucket)
                {
                    if (edge.To.LemmaKey != query.LemmaKey && edge.From.Matches(query))
                    {
                        matches.Add(edge);
                    }
                }
            }
        }

        // A forward edge can override one direction of a lower layer's bidirectional relation.
        return matches.OrderByDescending(edge => edge.Layer)
            .ThenBy(edge => edge.IsImplicitReverse)
            .ThenByDescending(edge => edge.Weight)
            .ThenBy(edge => edge.ToText, StringComparer.Ordinal)
            .ThenBy(edge => edge.FromText, StringComparer.Ordinal)
            .DistinctBy(edge => (edge.To.LemmaKey, edge.Type))
            .OrderByDescending(edge => edge.Weight)
            .ThenBy(edge => edge.Type)
            .ThenBy(edge => edge.ToText, StringComparer.Ordinal)
            .Select(edge => (edge.ToText, edge.Type, edge.Weight, edge.Source)).ToImmutableArray();
    }

    private sealed record Edge(string FromText, NormalizedTerm From, string ToText, NormalizedTerm To,
        ThesaurusRelationType Type, double Weight, ThesaurusSource Source, int Layer, bool IsImplicitReverse = false);

    private sealed class CacheEntry
    {
        internal System.Threading.Lock Gate { get; } = new();
        internal ThesaurusIndex? Index { get; set; }
    }
}
