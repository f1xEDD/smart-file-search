namespace SmartFileSearch.Core.Extraction;

/// <summary>A bounding box in PDF page coordinates, measured in points.</summary>
/// <param name="PageNumber">The one-based page number.</param>
/// <param name="Left">The left coordinate.</param>
/// <param name="Bottom">The bottom coordinate.</param>
/// <param name="Right">The right coordinate.</param>
/// <param name="Top">The top coordinate.</param>
public sealed record PdfRegion(
    int PageNumber,
    double Left,
    double Bottom,
    double Right,
    double Top)
{
    /// <summary>The one-based page number.</summary>
    public int PageNumber
    {
        get;
        init => field = ValidatePageNumber(value);
    } = ValidatePageNumber(PageNumber);

    /// <summary>The finite left coordinate, at or to the left of the right coordinate.</summary>
    public double Left
    {
        get;
        init => field = ValidateCoordinate(value, value > Right, nameof(Left));
    } = ValidateCoordinate(Left, Left > Right, nameof(Left));

    /// <summary>The finite bottom coordinate, at or below the top coordinate.</summary>
    public double Bottom
    {
        get;
        init => field = ValidateCoordinate(value, value > Top, nameof(Bottom));
    } = ValidateCoordinate(Bottom, Bottom > Top, nameof(Bottom));

    /// <summary>The finite right coordinate, at or to the right of the left coordinate.</summary>
    public double Right
    {
        get;
        init => field = ValidateCoordinate(value, value < Left, nameof(Right));
    } = ValidateCoordinate(Right, Right < Left, nameof(Right));

    /// <summary>The finite top coordinate, at or above the bottom coordinate.</summary>
    public double Top
    {
        get;
        init => field = ValidateCoordinate(value, value < Bottom, nameof(Top));
    } = ValidateCoordinate(Top, Top < Bottom, nameof(Top));

    private static int ValidatePageNumber(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, nameof(PageNumber));
        return value;
    }

    private static double ValidateCoordinate(double value, bool inverted, string parameterName) =>
        double.IsFinite(value) && !inverted ? value : throw new ArgumentOutOfRangeException(parameterName);
}
