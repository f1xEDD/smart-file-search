namespace SmartFileSearch.Core.Search;

/// <summary>Evaluates one feature used to rescore a search candidate.</summary>
public interface IRankingFeature
{
    /// <summary>Identifies the feature for weighting and explanation.</summary>
    RankingFeatureKind Kind { get; }

    /// <summary>Returns the unweighted feature value for the candidate.</summary>
    double Evaluate(RankingContext context, CancellationToken cancellationToken);
}
