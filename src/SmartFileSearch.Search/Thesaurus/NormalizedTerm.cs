using System.Collections.Immutable;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>A term grouped by analyzer position. A hyphenated token and its analyzed parts share one position.</summary>
internal sealed record NormalizedTerm(
    string Exact, string LemmaKey, ImmutableArray<ImmutableArray<string>> Positions)
{
    public static NormalizedTerm Analyze(string text)
    {
        var exact = TextAnalyzer.Analyze(text, SearchFields.Exact).ToLookup(token => token.Position);
        if (exact.Count == 0)
        {
            return new NormalizedTerm("", "", []);
        }

        var lemmas = TextAnalyzer.Analyze(text, SearchFields.Lemma).ToLookup(token => token.Position);
        var positions = ImmutableArray.CreateBuilder<ImmutableArray<string>>(exact.Count);
        var exactTerms = new List<string>(exact.Count);
        var lemmaKeys = new List<string>(exact.Count);
        foreach (var group in exact.OrderBy(group => group.Key))
        {
            exactTerms.Add(group.First().Term);
            string[] variants = lemmas[group.Key].Select(token => token.Term)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            lemmaKeys.Add(string.Join('\u001f', variants));
            positions.Add([.. group.Select(token => token.Term).Union(variants, StringComparer.Ordinal)]);
        }

        // Tokenization excludes the separators. Keeping the full set per position makes
        // the identity stable even when two different terms share an ambiguous lemma.
        return new NormalizedTerm(string.Join(' ', exactTerms), string.Join('\u001e', lemmaKeys),
            positions.MoveToImmutable());
    }

    public bool Matches(NormalizedTerm other) =>
        Positions.Length == other.Positions.Length && StartsWith(other);

    public bool StartsWith(NormalizedTerm prefix)
    {
        if (Positions.Length < prefix.Positions.Length)
        {
            return false;
        }

        for (int i = 0; i < prefix.Positions.Length; i++)
        {
            if (!Positions[i].Any(prefix.Positions[i].Contains))
            {
                return false;
            }
        }

        return true;
    }
}
