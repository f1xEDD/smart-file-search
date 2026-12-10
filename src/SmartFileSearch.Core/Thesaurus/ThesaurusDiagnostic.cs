namespace SmartFileSearch.Core.Thesaurus;

/// <summary>A localizable issue encountered while loading a thesaurus.</summary>
/// <param name="FilePath">The path of the dictionary file.</param>
/// <param name="EntryIndex">The zero-based relation index, or null for a file-level issue.</param>
/// <param name="Code">The code used to select a localized diagnostic.</param>
/// <param name="Term">The associated term, if available.</param>
public sealed record ThesaurusDiagnostic(
    string FilePath, int? EntryIndex, ThesaurusDiagnosticCode Code, string? Term);
