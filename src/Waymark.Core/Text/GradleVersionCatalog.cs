namespace Waymark.Core.Text;

public sealed record CatalogLibrary(string Group, string Name, string? Version);

public sealed record CatalogPlugin(string Id, string? Version);

/// <param name="Libraries">Keyed by accessor (<see cref="GradleVersionCatalog.Accessor"/>): <c>spring.boot.starter</c> for the alias <c>spring-boot_starter</c>.</param>
/// <param name="Plugins">Keyed by accessor too, without the <c>plugins.</c> prefix.</param>
public sealed record GradleCatalog(
    IReadOnlyDictionary<string, string> Versions,
    IReadOnlyDictionary<string, CatalogLibrary> Libraries,
    IReadOnlyDictionary<string, CatalogPlugin> Plugins)
{
    public static GradleCatalog Empty { get; } = new(new Dictionary<string, string>(), new Dictionary<string, CatalogLibrary>(), new Dictionary<string, CatalogPlugin>());
}

/// <summary>Reads a Gradle version catalog (<c>gradle/libs.versions.toml</c>) over <see cref="TomlLite"/>.</summary>
public static class GradleVersionCatalog
{
    public static GradleCatalog Parse(string toml)
    {
        ArgumentNullException.ThrowIfNull(toml);
        var sections = TomlLite.Parse(toml);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, raw) in Section(sections, "versions"))
        {
            var version = ExactVersion(raw);
            if (version is not null)
            {
                versions[key] = version;
            }
        }

        var libraries = new Dictionary<string, CatalogLibrary>(StringComparer.Ordinal);
        foreach (var (alias, raw) in Section(sections, "libraries"))
        {
            var library = ReadLibrary(raw, versions);
            if (library is not null)
            {
                libraries[Accessor(alias)] = library;
            }
        }

        var plugins = new Dictionary<string, CatalogPlugin>(StringComparer.Ordinal);
        foreach (var (alias, raw) in Section(sections, "plugins"))
        {
            var text = TomlLite.AsString(raw);
            if (text is not null)
            {
                var colon = text.IndexOf(':', StringComparison.Ordinal);
                plugins[Accessor(alias)] = colon < 0 ? new CatalogPlugin(text, null) : new CatalogPlugin(text[..colon], text[(colon + 1)..]);
                continue;
            }

            var table = InlineTable(raw);
            var id = TomlLite.AsString(table.GetValueOrDefault("id"));
            if (id is not null)
            {
                plugins[Accessor(alias)] = new CatalogPlugin(id, VersionOf(table, versions));
            }
        }

        return new GradleCatalog(versions, libraries, plugins);
    }

    /// <summary>
    /// The keys and raw values of a TOML inline table, <c>{ a = "x", b.c = "y", d = { e = "z" } }</c>: dotted keys are kept as written, a nested table is
    /// returned as its raw text (read it with this method again), and quotes are respected. Anything else gives an empty result.
    /// </summary>
    public static IReadOnlyDictionary<string, string> InlineTable(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}')
        {
            return result;
        }

        var body = text[1..^1];
        var parts = new List<string>();
        var start = 0;
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (quote is not null)
            {
                if (c == '\\' && quote == '"')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }

                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    break;
                case '{' or '[':
                    depth++;
                    break;
                case '}' or ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(body[start..i]);
                    start = i + 1;
                    break;
            }
        }

        parts.Add(body[start..]);
        foreach (var part in parts)
        {
            var equals = IndexOfEquals(part);
            if (equals <= 0)
            {
                continue;
            }

            var key = string.Join('.', part[..equals].Split('.').Select(k => k.Trim().Trim('"', '\'')));
            result[key] = part[(equals + 1)..].Trim();
        }

        return result;
    }

    /// <summary>The accessor of an alias: <c>-</c>, <c>_</c> and <c>.</c> all separate, so <c>spring-boot_starter</c> is used as <c>libs.spring.boot.starter</c>.</summary>
    public static string Accessor(string alias)
    {
        ArgumentNullException.ThrowIfNull(alias);
        return string.Join('.', alias.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static CatalogLibrary? ReadLibrary(string raw, IReadOnlyDictionary<string, string> versions)
    {
        var text = TomlLite.AsString(raw);
        if (text is not null)
        {
            var parts = text.Split(':');
            return parts.Length >= 2 ? new CatalogLibrary(parts[0], parts[1], parts.Length >= 3 && MavenVersions.IsExact(parts[2]) ? parts[2] : null) : null;
        }

        var table = InlineTable(raw);
        string? group;
        string? name;
        var module = TomlLite.AsString(table.GetValueOrDefault("module"));
        if (module is not null)
        {
            var colon = module.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return null;
            }

            group = module[..colon];
            name = module[(colon + 1)..];
        }
        else
        {
            group = TomlLite.AsString(table.GetValueOrDefault("group"));
            name = TomlLite.AsString(table.GetValueOrDefault("name"));
        }

        return group is null || name is null ? null : new CatalogLibrary(group, name, VersionOf(table, versions));
    }

    /// <summary><c>version = "1.2"</c>, <c>version.ref = "x"</c>, or a rich version table that names one exact version.</summary>
    private static string? VersionOf(IReadOnlyDictionary<string, string> table, IReadOnlyDictionary<string, string> versions)
    {
        var reference = TomlLite.AsString(table.GetValueOrDefault("version.ref"));
        if (reference is not null)
        {
            return versions.GetValueOrDefault(reference);
        }

        var nested = InlineTable(table.GetValueOrDefault("version"));
        var nestedRef = TomlLite.AsString(nested.GetValueOrDefault("ref"));
        if (nestedRef is not null)
        {
            return versions.GetValueOrDefault(nestedRef);
        }

        return table.TryGetValue("version", out var raw) ? ExactVersion(raw) : null;
    }

    /// <summary>A plain version string, or the one exact version of a rich version (<c>strictly</c>, <c>require</c>, <c>prefer</c>).</summary>
    private static string? ExactVersion(string? raw)
    {
        var text = TomlLite.AsString(raw);
        if (text is not null)
        {
            return MavenVersions.IsExact(text) ? text : MavenVersions.ExactFromRange(text);
        }

        var rich = InlineTable(raw);
        foreach (var key in new[] { "strictly", "require", "prefer" })
        {
            var value = TomlLite.AsString(rich.GetValueOrDefault(key));
            if (value is not null)
            {
                return MavenVersions.IsExact(value) ? value : MavenVersions.ExactFromRange(value);
            }
        }

        return null;
    }

    private static IEnumerable<KeyValuePair<string, string>> Section(IReadOnlyList<TomlSection> sections, string name) =>
        sections.Where(s => !s.IsArrayItem && s.Name == name).SelectMany(s => s.Values);

    private static int IndexOfEquals(string text)
    {
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '=')
            {
                return i;
            }
        }

        return -1;
    }
}
