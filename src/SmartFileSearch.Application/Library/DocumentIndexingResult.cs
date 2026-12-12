using System.Collections.Immutable;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Application.Library;

/// <summary>Describes a reused index or a completed streaming build.</summary>
public sealed record DocumentIndexingResult(
    DocumentRecord Document, bool Reused, TimeSpan Total, TimeSpan Extraction, long ExtractedTextBytes,
    ImmutableArray<ExtractionWarning> Warnings);
