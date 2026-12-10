namespace SmartFileSearch.Core.Options;

/// <summary>Configures the size and overlap of document fragments.</summary>
public sealed class ChunkingOptions
{
    /// <summary>The target fragment size in words.</summary>
    public int TargetWords { get; set; } = 300;

    /// <summary>The minimum target bound in words.</summary>
    public int MinWords { get; set; } = 200;

    /// <summary>The maximum fragment size in words.</summary>
    public int MaxWords { get; set; } = 500;

    /// <summary>The fraction of text shared by adjacent fragments.</summary>
    public double Overlap { get; set; } = 0.15;

    /// <summary>Returns validation errors for invalid bounds or overlap.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MinWords <= 0 || MinWords > TargetWords || TargetWords > MaxWords)
        {
            errors.Add("Word limits must satisfy 0 < MinWords <= TargetWords <= MaxWords.");
        }

        if (Overlap is not (>= 0 and < 0.5))
        {
            errors.Add("Overlap must be in [0, 0.5).");
        }

        return errors;
    }
}
