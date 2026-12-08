namespace Waymark.Languages.Java;

/// <summary>The Java package of a file that declares none, read from its path in the Maven and Gradle source layout.</summary>
public static class JavaPackageNames
{
    /// <summary>
    /// The dotted folders below <c>src/&lt;set&gt;/java/</c> (<c>src/main/java</c>, <c>src/test/java</c>, <c>src/integrationTest/java</c> ...):
    /// <c>src/main/java/com/acme/orders/Order.java</c> gives <c>com.acme.orders</c>. Empty when the path is not in such a layout or the file
    /// sits directly in the <c>java</c> folder.
    /// </summary>
    public static string FromPath(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 2 < parts.Length; i++)
        {
            if (!parts[i].Equals("src", StringComparison.OrdinalIgnoreCase) || !parts[i + 2].Equals("java", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var first = i + 3;
            var last = parts.Length - 1;
            return first >= last ? string.Empty : string.Join('.', parts[first..last]);
        }

        return string.Empty;
    }
}
