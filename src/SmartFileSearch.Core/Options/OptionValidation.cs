namespace SmartFileSearch.Core.Options;

internal static class OptionValidation
{
    internal static void CheckUnitInterval(double value, string propertyName, List<string> errors)
    {
        if (value is not (>= 0 and <= 1))
        {
            errors.Add($"{propertyName} must be in [0, 1].");
        }
    }
}
