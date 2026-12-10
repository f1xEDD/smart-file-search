using System.Runtime.CompilerServices;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Query;

internal static class QueryNegation
{
    private static readonly ConditionalWeakTable<ThesaurusSnapshot, CacheEntry> Cache = new();

    internal static bool IsParticle(string term) => term is "не" or "нет" or "без" or "not" or "no" or "without";

    internal static NegationMarkers GetLemmas(ThesaurusSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Cache.GetValue(snapshot, static _ => new CacheEntry());
        lock (entry.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return entry.Markers ??= AnalyzeMarkers(snapshot, cancellationToken);
        }
    }

    private static NegationMarkers AnalyzeMarkers(ThesaurusSnapshot snapshot, CancellationToken cancellationToken)
    {
        var lemmas = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string marker in snapshot.NegationMarkers.Markers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A multiword marker is a sequence of positions. Its individual words need not be negations.
            var positions = TextAnalyzer.Analyze(marker, SearchFields.Lemma)
                .GroupBy(token => token.Position)
                .Select(position => position.Select(token => token.Term).Distinct(StringComparer.Ordinal));
            IEnumerable<string>? forms = null;
            foreach (var position in positions)
            {
                forms = forms is null ? position : forms.SelectMany(prefix => position.Select(term => $"{prefix} {term}"));
            }

            if (forms is not null)
            {
                foreach (string form in forms)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lemmas.Add(form);
                }
            }
        }

        return new NegationMarkers(null, [.. lemmas]);
    }

    private sealed class CacheEntry
    {
        internal System.Threading.Lock Gate { get; } = new();
        internal NegationMarkers? Markers { get; set; }
    }
}
