namespace SmartFileSearch.Search.Analysis;

public enum TokenLanguage
{
    None,
    Russian,
    English
}

public enum TokenKind
{
    Word,
    IdentifierWhole,
    IdentifierPart
}

/// <summary>A term at a zero-based position with a half-open UTF-16 span in the original text.</summary>
public readonly record struct AnalyzedToken(
    string Term,
    int Position,
    int StartOffset,
    int EndOffset,
    TokenLanguage Language,
    TokenKind Kind = TokenKind.Word);
