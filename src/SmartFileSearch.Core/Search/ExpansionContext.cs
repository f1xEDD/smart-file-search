using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Core.Search;

/// <summary>Provides the inputs shared by query expansion stages.</summary>
/// <param name="DocumentId">The document whose index is being searched.</param>
/// <param name="Mode">The mode that controls which expansions may be added.</param>
/// <param name="Thesaurus">The same loaded snapshot used to parse the query.</param>
public sealed record ExpansionContext(Guid DocumentId, SearchMode Mode, ThesaurusSnapshot Thesaurus);
