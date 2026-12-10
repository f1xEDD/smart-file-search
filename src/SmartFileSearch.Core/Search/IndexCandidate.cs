using SmartFileSearch.Core.Fragments;

namespace SmartFileSearch.Core.Search;

/// <summary>A stored fragment selected for rescoring.</summary>
/// <param name="Fragment">The fragment loaded from the document index.</param>
/// <param name="Bm25Score">The raw BM25 candidate score.</param>
public sealed record IndexCandidate(Fragment Fragment, double Bm25Score);
