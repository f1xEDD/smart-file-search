using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Core.Search;

/// <summary>Parses user text into the elements of a search query.</summary>
public interface IQueryParser
{
    /// <summary>Identifies the concepts, phrases, exclusions, negation, and identifiers in the query.</summary>
    ParsedQuery Parse(SearchQuery query, ThesaurusSnapshot thesaurus, CancellationToken cancellationToken);
}
