using System.Text.RegularExpressions;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// Keeps the JVM options of <c>.mvn/jvm.config</c> that only size or tune the JVM, and drops everything else: an option there would otherwise load an
/// agent, a class loader or a command into the build tool's own JVM before any approval of the build could matter. Order is kept.
/// </summary>
public static partial class JvmConfigFilter
{
    private static readonly string[] DeniedProperties =
    [
        "java.system.class.loader", "java.ext.dirs", "java.endorsed.dirs", "maven.ext.class.path",
    ];

    public static (IReadOnlyList<string> Kept, IReadOnlyList<string> Dropped) Filter(IEnumerable<string> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var kept = new List<string>();
        var dropped = new List<string>();
        using var items = tokens.GetEnumerator();
        while (items.MoveNext())
        {
            var token = items.Current.Trim();
            if (token.Length == 0)
            {
                continue;
            }

            // --add-opens and --add-exports take their value as the next token or after '='.
            if (token is "--add-opens" or "--add-exports")
            {
                if (items.MoveNext() && ModuleExportRegex().IsMatch(items.Current.Trim()))
                {
                    kept.Add(token);
                    kept.Add(items.Current.Trim());
                }
                else
                {
                    dropped.Add(token);
                }

                continue;
            }

            if (IsKept(token))
            {
                kept.Add(token);
            }
            else
            {
                dropped.Add(token);
            }
        }

        return (kept, dropped);
    }

    public static bool IsKept(string token)
    {
        if (SizeRegex().IsMatch(token) || GcRegex().IsMatch(token) || TuningRegex().IsMatch(token))
        {
            return true;
        }

        if (token.StartsWith("--add-opens=", StringComparison.Ordinal) || token.StartsWith("--add-exports=", StringComparison.Ordinal))
        {
            return ModuleExportRegex().IsMatch(token[(token.IndexOf('=', StringComparison.Ordinal) + 1)..]);
        }

        var property = PropertyRegex().Match(token);
        return property.Success && !DeniedProperties.Contains(property.Groups["name"].Value, StringComparer.Ordinal);
    }

    [GeneratedRegex(@"^-X(ms|mx|ss)[0-9]{1,6}[kKmMgG]?$", RegexOptions.None, 100)]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"^-XX:\+Use[A-Za-z0-9]{1,40}GC$", RegexOptions.None, 100)]
    private static partial Regex GcRegex();

    [GeneratedRegex(@"^-XX:(MaxMetaspaceSize|ReservedCodeCacheSize)=[0-9]{1,6}[kKmMgG]?$|^-XX:TieredStopAtLevel=[0-4]$", RegexOptions.None, 100)]
    private static partial Regex TuningRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.]{1,100}/[A-Za-z0-9_.]{1,200}=[A-Za-z0-9_.,-]{1,300}$", RegexOptions.None, 100)]
    private static partial Regex ModuleExportRegex();

    [GeneratedRegex(@"^-D(?<name>[A-Za-z][A-Za-z0-9_.\-]{0,99})=[A-Za-z0-9_.,:/@+\-]{0,200}$", RegexOptions.None, 100)]
    private static partial Regex PropertyRegex();
}
