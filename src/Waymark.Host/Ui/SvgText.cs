using System.Globalization;

namespace Waymark.Host.Ui;

/// <summary>Numbers written into SVG attributes: always with a dot, whatever the server's culture, and kept inside a range so a bad figure cannot draw outside the picture.</summary>
public static class SvgText
{
    /// <summary>A percentage of a 0..100 viewBox, clamped to it, with at most three decimals ('12.346').</summary>
    public static string Percent(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0d, 100d).ToString("0.###", CultureInfo.InvariantCulture) : "0";
}
