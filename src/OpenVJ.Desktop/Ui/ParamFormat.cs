using System.Globalization;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Numeric rendering for the parameter controls: the declared step decides the decimals, so a 0.001 step never
/// prints as "0" and a 16-unit step never prints as "16.00".
/// </summary>
public static class ParamFormat
{
    /// <summary>[Query] Formats one value with the precision its step implies, invariant culture.</summary>
    public static string Scalar(double value, double step)
        => value.ToString("F" + DigitsOf(step).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>
    /// [Query] Decimals needed to show one step exactly (0.25 => 2, 0.001 => 3, 16 => 0). A non-positive or
    /// non-finite step falls back to 2 decimals instead of throwing on a misdeclared plugin.
    /// </summary>
    public static int DigitsOf(double step)
    {
        if (!double.IsFinite(step) || step <= 0d)
            return 2;

        for (int digits = 0; digits < 4; digits++)
        {
            double scaled = step * Math.Pow(10d, digits);
            if (Math.Abs(scaled - Math.Round(scaled)) < 1e-6)
                return digits;
        }

        return 4;
    }
}
