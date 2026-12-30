using System.Globalization;
using System.Text.RegularExpressions;

namespace Waymark.Host.Ui;

/// <summary>Reads the numbers the owner types. A comma, point, space or underscore is only taken as a thousands separator where one can be, so 1.5 or 1,5 never becomes 15.</summary>
public static partial class NumberText
{
    /// <summary>The whole number: 2000000, 2,000,000, 2.000.000 or 2 000 000. Null for anything else, also for a number too large to hold.</summary>
    public static long? Whole(string? text)
    {
        var clean = (text ?? string.Empty).Trim();
        if (!WholePattern().IsMatch(clean))
        {
            return null;
        }

        var digits = string.Concat(clean.Where(c => c == '-' || char.IsAsciiDigit(c)));
        return long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    // Digits alone, or groups of exactly three behind the first separator.
    [GeneratedRegex(@"^-?(?:[0-9]+|[0-9]{1,3}(?:[.,_ \u00A0\u202F][0-9]{3})+)$", RegexOptions.CultureInvariant)]
    private static partial Regex WholePattern();
}
