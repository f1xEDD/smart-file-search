namespace SmartFileSearch.Core.Options;

/// <summary>Configures the size and overlap of document fragments.</summary>
public sealed class ChunkingOptions
{
    private int? _maxChars;

    /// <summary>The target fragment size in words.</summary>
    public int TargetWords { get; set; } = 300;

    /// <summary>The minimum target bound in words.</summary>
    public int MinWords { get; set; } = 200;

    /// <summary>The maximum fragment size in words.</summary>
    public int MaxWords { get; set; } = 500;

    /// <summary>The maximum length in UTF-16 units. Defaults to 12 times the maximum word count.</summary>
    public int MaxChars
    {
        get => _maxChars ?? (int)Math.Clamp(12L * MaxWords, 1, int.MaxValue);
        set => _maxChars = value;
    }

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

        if (MaxChars <= 0)
        {
            errors.Add("MaxChars must be positive.");
        }

        if (Overlap is not (>= 0 and < 0.5))
        {
            errors.Add("Overlap must be in [0, 0.5).");
        }

        return errors;
    }
}
