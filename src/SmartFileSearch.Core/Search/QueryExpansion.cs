namespace SmartFileSearch.Core.Search;

/// <summary>A weighted matching form of a query concept.</summary>
/// <param name="Term">The matching term or phrase.</param>
/// <param name="Kind">How this form was obtained.</param>
/// <param name="Weight">The weight to apply when matching this form.</param>
/// <param name="Source">The optional origin, for example the name of a thesaurus.</param>
public sealed record QueryExpansion(string Term, MatchKind Kind, double Weight, string? Source = null)
{
    /// <summary>The weight in the inclusive interval [0, 1].</summary>
    public double Weight
    {
        get;
        init => field = ValidateWeight(value, nameof(Weight));
    } = ValidateWeight(Weight, nameof(Weight));

    private static double ValidateWeight(double weight, string parameterName) => weight is >= 0 and <= 1
        ? weight
        : throw new ArgumentOutOfRangeException(parameterName);
}
