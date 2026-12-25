using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>The connectors inside this version of Waymark, one embedded JSON file each.</summary>
public static class ShippedConnectors
{
    private const string Prefix = "Waymark.Connectors.Manifests.";

    public static ConnectorCatalog Load() => ConnectorManifests.Read(Files());

    private static IEnumerable<KeyValuePair<string, string>> Files()
    {
        var assembly = typeof(ShippedConnectors).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            yield return new KeyValuePair<string, string>(name[Prefix.Length..], reader.ReadToEnd());
        }
    }
}
