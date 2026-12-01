using System.Globalization;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Pure HSV / RGB / HEX conversion and boundary parsing helpers for the parameter color picker (Core, zero UI deps).
/// </summary>
public static class ColorMath
{
    /// <summary>[Query] Converts HSV (<paramref name="hueDeg"/> 0..360, sat/val 0..1) to normalized sRGB 0..1.</summary>
    public static (float R, float G, float B) HsvToRgb(double hueDeg, double saturation, double value)
    {
        double h = ((hueDeg % 360d) + 360d) % 360d;
        double s = Math.Clamp(saturation, 0d, 1d);
        double v = Math.Clamp(value, 0d, 1d);
        if (s <= 1e-6)
        {
            float gray = (float)v;
            return (gray, gray, gray);
        }

        double c = v * s;
        double sector = h / 60d;
        double x = c * (1d - Math.Abs(sector % 2d - 1d));
        double m = v - c;

        (double r1, double g1, double b1) = sector switch
        {
            < 1d => (c, x, 0d),
            < 2d => (x, c, 0d),
            < 3d => (0d, c, x),
            < 4d => (0d, x, c),
            < 5d => (x, 0d, c),
            _ => (c, 0d, x),
        };

        return ((float)(r1 + m), (float)(g1 + m), (float)(b1 + m));
    }

    /// <summary>
    /// [Query] Converts normalized RGB 0..1 to HSV (hue 0..360, sat/val 0..1). Keeps <paramref name="fallbackHue"/>
    /// when achromatic (<c>S == 0</c>) so grayscale edits do not snap the hue slider back to red.
    /// </summary>
    public static (double Hue, double Saturation, double Value) RgbToHsv(
        float r, float g, float b, double fallbackHue = 0d)
    {
        double nr = Math.Clamp(r, 0f, 1f);
        double ng = Math.Clamp(g, 0f, 1f);
        double nb = Math.Clamp(b, 0f, 1f);

        double max = Math.Max(nr, Math.Max(ng, nb));
        double min = Math.Min(nr, Math.Min(ng, nb));
        double delta = max - min;

        double hue = ((fallbackHue % 360d) + 360d) % 360d;
        if (delta > 1e-6)
        {
            if (max == nr)
                hue = 60d * (((ng - nb) / delta) % 6d);
            else if (max == ng)
                hue = 60d * (((nb - nr) / delta) + 2d);
            else
                hue = 60d * (((nr - ng) / delta) + 4d);

            if (hue < 0d)
                hue += 360d;
        }

        double sat = max <= 1e-6 ? 0d : delta / max;
        return (hue, sat, max);
    }

    /// <summary>[Query] Formats normalized RGBA 0..1 as <c>#RRGGBB</c> when opaque, or <c>#RRGGBBAA</c> when translucent.</summary>
    public static string FormatHex(float r, float g, float b, float a)
    {
        byte br = ToByte(r);
        byte bg = ToByte(g);
        byte bb = ToByte(b);
        byte ba = ToByte(a);
        return ba == 255
            ? $"#{br:X2}{bg:X2}{bb:X2}"
            : $"#{br:X2}{bg:X2}{bb:X2}{ba:X2}";
    }

    /// <summary>
    /// [Query] Parses <c>#RGB</c>, <c>#RGBA</c>, <c>#RRGGBB</c>, <c>#RRGGBBAA</c> (with or without <c>#</c>) into
    /// normalized 0..1 RGBA.
    /// </summary>
    public static bool TryParseColor(string? input, out float r, out float g, out float b, out float a)
    {
        r = g = b = 0f;
        a = 1f;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string s = input.Trim();
        if (s.StartsWith('#'))
            s = s[1..];

        if (s.Length is 3 or 4)
        {
            if (!TryHexNibble(s[0], out int rn)
                || !TryHexNibble(s[1], out int gn)
                || !TryHexNibble(s[2], out int bn))
            {
                return false;
            }

            r = (rn * 17) / 255f;
            g = (gn * 17) / 255f;
            b = (bn * 17) / 255f;
            if (s.Length == 4)
            {
                if (!TryHexNibble(s[3], out int an))
                    return false;
                a = (an * 17) / 255f;
            }

            return true;
        }

        if (s.Length is 6 or 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
        {
            r = byte.Parse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            g = byte.Parse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            b = byte.Parse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
            a = s.Length == 8
                ? byte.Parse(s.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f
                : 1f;
            return true;
        }

        return false;
    }

    private static bool TryHexNibble(char c, out int value)
    {
        if (c is >= '0' and <= '9')
        {
            value = c - '0';
            return true;
        }
        if (c is >= 'a' and <= 'f')
        {
            value = 10 + (c - 'a');
            return true;
        }
        if (c is >= 'A' and <= 'F')
        {
            value = 10 + (c - 'A');
            return true;
        }

        value = 0;
        return false;
    }

    private static byte ToByte(float component)
        => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(component, 0f, 1f) * 255f), 0, 255);
}
