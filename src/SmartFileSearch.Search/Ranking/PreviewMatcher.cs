using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;

namespace SmartFileSearch.Search.Ranking;

/// <summary>Replays the original concept expansions on a visible block without scoring it.</summary>
public sealed class PreviewMatcher(ParsedQuery query, CancellationToken cancellationToken) : IDisposable
{
    private readonly FragmentMatcher _matcher = new(query, new(null, []), cancellationToken);

    public IEnumerable<TextRange> Find(string text, CancellationToken cancellationToken)
    {
        var block = new Fragment(0, Guid.Empty, text, new([]), "", new(0, text.Length), null, null, 0);
        var evidence = _matcher.Match(block, query.Concepts.Length, cancellationToken);
        TextRange? pending = null;
        foreach (var range in evidence.Matches.Select(m => m.Offsets).OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            if (pending is null || pending.End <= range.Start)
            {
                if (pending is not null) yield return pending;
                pending = range;
            }
            else if (pending.End < range.End)
            {
                pending = new(pending.Start, range.End);
            }
        }
        if (pending is not null) yield return pending;
    }

    public void Dispose() => _matcher.Dispose();
}
