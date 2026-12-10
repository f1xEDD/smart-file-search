using System.Collections.Immutable;

namespace SmartFileSearch.Core.Thesaurus;

/// <summary>A weighted dictionary relationship between a source term and its targets.</summary>
/// <param name="From">The source term or phrase.</param>
/// <param name="To">The target terms or phrases in source order.</param>
/// <param name="Type">The semantic relationship.</param>
/// <param name="Weight">The resolved relation weight.</param>
/// <param name="Direction">The resolved direction of traversal.</param>
public sealed record ThesaurusRelation(
    string From,
    ImmutableArray<string> To,
    ThesaurusRelationType Type,
    double Weight,
    ThesaurusDirection Direction)
{
    /// <summary>The target terms or phrases in source order.</summary>
    public ImmutableArray<string> To
    {
        get;
        init => field = value.IsDefault ? [] : value;
    } = To.IsDefault ? [] : To;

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
