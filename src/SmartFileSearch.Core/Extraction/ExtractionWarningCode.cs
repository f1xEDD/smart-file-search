namespace SmartFileSearch.Core.Extraction;

/// <summary>Identifies a localizable extraction warning.</summary>
public enum ExtractionWarningCode
{
    /// <summary>Some pages have no usable text layer. The warning lists their page numbers.</summary>
    PartiallyScanned,

    /// <summary>The source is a large document.</summary>
    LargeDocument
}
