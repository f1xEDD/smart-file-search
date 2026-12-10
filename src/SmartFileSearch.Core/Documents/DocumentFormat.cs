namespace SmartFileSearch.Core.Documents;

/// <summary>Identifies a supported source document format.</summary>
public enum DocumentFormat
{
    /// <summary>Portable Document Format.</summary>
    Pdf,

    /// <summary>Office Open XML Word document.</summary>
    Docx,

    /// <summary>Plain text.</summary>
    Txt,

    /// <summary>Markdown text.</summary>
    Markdown
}
