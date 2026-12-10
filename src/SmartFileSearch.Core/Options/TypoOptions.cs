namespace SmartFileSearch.Core.Options;

/// <summary>Configures edit-distance limits and candidate counts for spelling correction.</summary>
public sealed class TypoOptions
{
    /// <summary>The first term length eligible for one edit.</summary>
    public int OneEditMinLength { get; set; } = 5;

    /// <summary>The first term length eligible for two edits.</summary>
    public int TwoEditsMinLength { get; set; } = 8;

    /// <summary>The maximum number of spelling candidates retained per term.</summary>
    public int MaxCandidates { get; set; } = 3;

    /// <summary>Returns the maximum edit distance for a term of the given length.</summary>
    public int GetMaxEdits(int termLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(termLength);
        return termLength >= TwoEditsMinLength ? 2 : termLength >= OneEditMinLength ? 1 : 0;
    }

    /// <summary>Returns validation errors for invalid length limits or candidate count.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (OneEditMinLength <= 0 || TwoEditsMinLength <= OneEditMinLength)
        {
            errors.Add("Length limits must satisfy 0 < OneEditMinLength < TwoEditsMinLength.");
        }

        if (MaxCandidates <= 0)
        {
            errors.Add("MaxCandidates must be positive.");
        }

        return errors;
    }
}
