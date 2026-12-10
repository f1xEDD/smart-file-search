using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

internal readonly record struct RelationKey(
    string From, string To, ThesaurusRelationType Type, ThesaurusDirection Direction)
{
    public static RelationKey Create(NormalizedTerm from, NormalizedTerm to, ThesaurusRelationType type,
        ThesaurusDirection direction) =>
        direction == ThesaurusDirection.Both && string.CompareOrdinal(from.LemmaKey, to.LemmaKey) > 0
            ? new(to.LemmaKey, from.LemmaKey, type, direction)
            : new(from.LemmaKey, to.LemmaKey, type, direction);
}
