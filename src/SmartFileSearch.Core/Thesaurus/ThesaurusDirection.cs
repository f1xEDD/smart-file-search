namespace SmartFileSearch.Core.Thesaurus;

/// <summary>Controls how a thesaurus relation can be traversed.</summary>
public enum ThesaurusDirection
{
    /// <summary>Allow traversal in both directions.</summary>
    Both,

    /// <summary>Allow traversal from the source to its targets.</summary>
    Forward
}
