using System.Text;
using System.Text.RegularExpressions;

namespace Waymark.Core.Text;

/// <param name="CatalogAccessor">For <c>libs.x.y</c>: <c>x.y</c>.</param>
/// <param name="ProjectPath">For <c>project(":core")</c> or <c>projects.core</c>: <c>:core</c>.</param>
/// <param name="IsPlatform">A <c>platform(...)</c>, <c>enforcedPlatform(...)</c> or <c>mavenBom</c> import.</param>
public sealed record GradleDependency(string Configuration, string? Group, string? Name, string? Version, string? CatalogAccessor, string? ProjectPath, bool IsPlatform)
{
    /// <summary>The variable (ext, def, val, gradle.properties) the version was taken from, or null when it is written out.</summary>
    public string? VersionVariable { get; init; }
}

public sealed record GradlePlugin(string Id, string? Version, string? CatalogAccessor);

public sealed record GradleBuild(
    IReadOnlyList<GradlePlugin> Plugins,
    IReadOnlyList<GradleDependency> Dependencies,
    string? Group,
    string? Version,
    string? JavaRelease,
    IReadOnlyDictionary<string, string> Variables,
    bool UsesMavenLocal,
    bool HasInsecureRepository,
    bool AppliesScripts);

public sealed record GradleSettings(string? RootProjectName, IReadOnlyList<string> Includes, IReadOnlyList<string> IncludedBuilds);

/// <summary>
/// Reads <c>.gradle</c> and <c>.gradle.kts</c> files as text, never evaluates them: coordinates, catalog accessors, platforms, project dependencies,
/// plugins, simple variables and the Java release. Whatever is computed in a script stays unresolved.
/// </summary>
public static partial class GradleBuildText
{
    private const int Timeout = 200;

    /// <summary>The text with <c>//</c> and <c>/* */</c> comments removed outside <c>'...'</c>, <c>"..."</c> and <c>"""..."""</c>; line breaks are kept.</summary>
    public static string StripComments(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"' && i + 2 < text.Length && text[i + 1] == '"' && text[i + 2] == '"')
            {
                var end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 3;
                result.Append(text, i, end - i);
                i = end;
                continue;
            }

            if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < text.Length && text[j] != c && text[j] != '\n')
                {
                    j += text[j] == '\\' ? 2 : 1;
                }

                j = Math.Min(text.Length, j + 1);
                result.Append(text, i, j - i);
                i = j;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var stop = end < 0 ? text.Length : end + 2;
                for (var k = i; k < stop; k++)
                {
                    if (text[k] == '\n')
                    {
                        result.Append('\n');
                    }
                }

                i = stop;
                continue;
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    public static GradleBuild ReadBuild(string text, IReadOnlyDictionary<string, string> gradleProperties)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(gradleProperties);
        var clean = StripComments(text);
        var variables = new Dictionary<string, string>(gradleProperties, StringComparer.Ordinal);
        try
        {
            foreach (Match match in VariableRegex().Matches(clean))
            {
                variables[match.Groups["name"].Value] = match.Groups["value"].Value;
            }

            foreach (Match block in ExtBlockRegex().Matches(clean))
            {
                foreach (Match entry in ExtEntryRegex().Matches(block.Groups["body"].Value))
                {
                    variables[entry.Groups["name"].Value] = entry.Groups["value"].Value;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological script keeps the variables read so far.
        }

        var dependencies = new List<GradleDependency>();
        var plugins = new List<GradlePlugin>();
        string? group = null;
        string? version = null;
        string? release = null;
        try
        {
            foreach (Match match in DependencyRegex().Matches(clean))
            {
                var dependency = ReadDependency(match.Groups["conf"].Value, match.Groups["arg"].Value, variables);
                if (dependency is not null)
                {
                    dependencies.Add(dependency);
                }
            }

            foreach (Match match in MavenBomRegex().Matches(clean))
            {
                var dependency = ReadDependency("mavenBom", match.Groups["arg"].Value, variables);
                if (dependency is not null)
                {
                    dependencies.Add(dependency with { IsPlatform = true });
                }
            }

            foreach (Match match in PluginIdRegex().Matches(clean))
            {
                plugins.Add(new GradlePlugin(match.Groups["id"].Value, NullIfEmpty(Substitute(match.Groups["version"].Value, variables)), null));
            }

            foreach (Match match in KotlinPluginRegex().Matches(clean))
            {
                plugins.Add(new GradlePlugin("org.jetbrains.kotlin." + match.Groups["id"].Value, NullIfEmpty(Substitute(match.Groups["version"].Value, variables)), null));
            }

            foreach (Match match in AliasPluginRegex().Matches(clean))
            {
                plugins.Add(new GradlePlugin(match.Groups["alias"].Value, null, GradleVersionCatalog.Accessor(match.Groups["alias"].Value)));
            }

            foreach (Match match in ApplyPluginRegex().Matches(clean))
            {
                plugins.Add(new GradlePlugin(match.Groups["id"].Value, null, null));
            }

            group = NullIfEmpty(Substitute(GroupRegex().Match(clean).Groups["value"].Value, variables));
            version = NullIfEmpty(Substitute(VersionRegex().Match(clean).Groups["value"].Value, variables));
            release = ReadRelease(clean);
        }
        catch (RegexMatchTimeoutException)
        {
            // Whatever was read before the timeout is kept.
        }

        return new GradleBuild(
            plugins.DistinctBy(p => p.Id + "|" + p.CatalogAccessor).ToList(),
            dependencies,
            group,
            version,
            release,
            variables,
            clean.Contains("mavenLocal()", StringComparison.Ordinal),
            clean.Contains("allowInsecureProtocol", StringComparison.Ordinal) || InsecureUrlRegex().IsMatch(clean),
            ApplyFromRegex().IsMatch(clean));
    }

    /// <summary>Simple <c>$name</c> and <c>${name}</c> substitution, one pass; anything that still holds a <c>$</c> afterwards is unresolved (null).</summary>
    public static string? Substitute(string? value, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        if (string.IsNullOrEmpty(value) || !value.Contains('$', StringComparison.Ordinal))
        {
            return value;
        }

        try
        {
            var result = SubstitutionRegex().Replace(value, match =>
            {
                var name = match.Groups["braced"].Success ? match.Groups["braced"].Value : match.Groups["plain"].Value;
                return variables.TryGetValue(name, out var replacement) ? replacement : match.Value;
            });
            return result.Contains('$', StringComparison.Ordinal) ? null : result;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public static GradleSettings ReadSettings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var clean = StripComments(text);
        var includes = new List<string>();
        var builds = new List<string>();
        string? name = null;
        try
        {
            name = NullIfEmpty(RootNameRegex().Match(clean).Groups["value"].Value);
            foreach (Match statement in IncludeRegex().Matches(clean))
            {
                foreach (Match quoted in QuotedRegex().Matches(statement.Groups["args"].Value))
                {
                    var path = quoted.Groups["value"].Value;
                    includes.Add(path.StartsWith(':') ? path : ":" + path);
                }
            }

            foreach (Match statement in IncludeBuildRegex().Matches(clean))
            {
                builds.Add(statement.Groups["value"].Value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep what was read.
        }

        return new GradleSettings(name, includes.Distinct(StringComparer.Ordinal).ToList(), builds.Distinct(StringComparer.Ordinal).ToList());
    }

    private static GradleDependency? ReadDependency(string configuration, string argument, IReadOnlyDictionary<string, string> variables)
    {
        var arg = argument.Trim().TrimEnd(')').Trim();
        var isPlatform = false;
        var platform = PlatformRegex().Match(arg);
        if (platform.Success)
        {
            isPlatform = true;
            arg = platform.Groups["inner"].Value.Trim().TrimEnd(')').Trim();
        }

        var project = ProjectRegex().Match(arg);
        if (project.Success)
        {
            var path = project.Groups["path"].Success && project.Groups["path"].Value.Length > 0
                ? project.Groups["path"].Value
                : ":" + project.Groups["accessor"].Value.Replace('.', ':');
            return new GradleDependency(configuration, null, null, null, null, path, isPlatform);
        }

        var catalog = CatalogRegex().Match(arg);
        if (catalog.Success)
        {
            return new GradleDependency(configuration, null, null, null, catalog.Groups["accessor"].Value.TrimEnd('.'), null, isPlatform);
        }

        var literal = CoordinateRegex().Match(arg);
        if (literal.Success)
        {
            var parts = literal.Groups["value"].Value.Split('@')[0].Split(':');
            if (parts.Length < 2)
            {
                return null;
            }

            var version = parts.Length >= 3 ? Substitute(parts[2], variables) : null;
            return new GradleDependency(configuration, Substitute(parts[0], variables), Substitute(parts[1], variables), version, null, null, isPlatform)
            {
                VersionVariable = parts.Length >= 3 ? VariableIn(parts[2]) : null,
            };
        }

        var mapGroup = MapEntryRegex("group").Match(arg);
        var mapName = MapEntryRegex("name").Match(arg);
        if (mapGroup.Success && mapName.Success)
        {
            var mapVersion = MapEntryRegex("version").Match(arg);
            string? version = null;
            string? variable = null;
            if (mapVersion.Groups["variable"].Success)
            {
                variable = mapVersion.Groups["variable"].Value;
                version = variables.GetValueOrDefault(variable);
            }
            else if (mapVersion.Success)
            {
                version = Substitute(mapVersion.Groups["value"].Value, variables);
                variable = VariableIn(mapVersion.Groups["value"].Value);
            }

            return new GradleDependency(
                configuration,
                Substitute(mapGroup.Groups["value"].Value, variables),
                Substitute(mapName.Groups["value"].Value, variables),
                version,
                null,
                null,
                isPlatform)
            {
                VersionVariable = variable,
            };
        }

        return null;
    }

    /// <summary>The first variable a version text names (<c>${commonsLangVersion}</c> or <c>$v</c>), or null for a plain version.</summary>
    private static string? VariableIn(string raw)
    {
        try
        {
            var match = SubstitutionRegex().Match(raw);
            return !match.Success ? null : match.Groups["braced"].Success ? match.Groups["braced"].Value : match.Groups["plain"].Value;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static string? ReadRelease(string text)
    {
        var match = ToolchainRegex().Match(text);
        if (match.Success)
        {
            return match.Groups["value"].Value;
        }

        match = SourceCompatibilityRegex().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var value = match.Groups["value"].Value.Replace('_', '.');
        return value.StartsWith("1.", StringComparison.Ordinal) ? value[2..] : value;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Regex MapEntryRegex(string key) => key switch
    {
        "group" => MapGroupRegex(),
        "name" => MapNameRegex(),
        _ => MapVersionRegex(),
    };

    // A declaration starts a line, or follows '{' or ';' (dependencies { implementation 'a:b:1' } on one line). The argument runs to the end of the
    // line, '${...}' included; a trailing closure or brace after the first quoted coordinate is ignored by ReadDependency.
    [GeneratedRegex(@"(?m)(?:^|[{;])[ \t]*(?<conf>[a-zA-Z]*(?:[iI]mplementation|[aA]pi|[cC]ompileOnly|[rR]untimeOnly|[aA]nnotationProcessor|kapt|ksp|developmentOnly|[cC]ompile|[rR]untime|[cC]lasspath))[ \t]*\(?[ \t]*(?<arg>[^\n]+)", RegexOptions.None, Timeout)]
    private static partial Regex DependencyRegex();

    [GeneratedRegex(@"\bmavenBom[ \t]*\(?[ \t]*(?<arg>[^\n]+)", RegexOptions.None, Timeout)]
    private static partial Regex MavenBomRegex();

    [GeneratedRegex(@"^(?:enforcedPlatform|platform)[ \t]*\((?<inner>.*)$", RegexOptions.None, Timeout)]
    private static partial Regex PlatformRegex();

    [GeneratedRegex(@"^(?:project[ \t]*\([ \t]*(?:path[ \t]*[:=][ \t]*)?['""](?<path>[^'""]+)['""]|projects\.(?<accessor>[\w.]+))", RegexOptions.None, Timeout)]
    private static partial Regex ProjectRegex();

    [GeneratedRegex(@"^libs\.(?<accessor>[\w.\-]+?)(?:\.get\(\))?[ \t]*(?:\)|$|,)", RegexOptions.None, Timeout)]
    private static partial Regex CatalogRegex();

    [GeneratedRegex(@"^['""](?<value>[^'""\s]+:[^'""\s]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex CoordinateRegex();

    [GeneratedRegex(@"\bgroup[ \t]*[:=][ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex MapGroupRegex();

    [GeneratedRegex(@"\bname[ \t]*[:=][ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex MapNameRegex();

    // version: '1.0', version = "1.0", or a bare variable (version: jacksonVersion) that a def, val or ext set.
    [GeneratedRegex(@"\bversion[ \t]*[:=][ \t]*(?:['""](?<value>[^'""]+)['""]|(?<variable>[A-Za-z_]\w*))", RegexOptions.None, Timeout)]
    private static partial Regex MapVersionRegex();

    // The closing parenthesis is optional as a whole, so a Groovy 'id "x" version "1"' keeps the space that 'version' needs.
    [GeneratedRegex(@"\bid[ \t]*\(?[ \t]*['""](?<id>[\w.\-]+)['""](?:[ \t]*\))?(?:[ \t]+version[ \t]*\(?[ \t]*['""](?<version>[^'""]+)['""])?", RegexOptions.None, Timeout)]
    private static partial Regex PluginIdRegex();

    [GeneratedRegex(@"\bkotlin[ \t]*\([ \t]*""(?<id>[\w.\-]+)""[ \t]*\)(?:[ \t]+version[ \t]+""(?<version>[^""]+)"")?", RegexOptions.None, Timeout)]
    private static partial Regex KotlinPluginRegex();

    [GeneratedRegex(@"\balias[ \t]*\([ \t]*libs\.plugins\.(?<alias>[\w.\-]+)[ \t]*\)", RegexOptions.None, Timeout)]
    private static partial Regex AliasPluginRegex();

    [GeneratedRegex(@"\bapply[ \t]+plugin[ \t]*:[ \t]*['""](?<id>[\w.\-]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex ApplyPluginRegex();

    [GeneratedRegex(@"\bapply[ \t]*\(?[ \t]*from[ \t]*[:=]", RegexOptions.None, Timeout)]
    private static partial Regex ApplyFromRegex();

    [GeneratedRegex(@"(?m)^[ \t]*group[ \t]*=[ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex GroupRegex();

    [GeneratedRegex(@"(?m)^[ \t]*version[ \t]*=[ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?:JavaLanguageVersion\.of|jvmToolchain)[ \t]*\([ \t]*(?<value>\d+)[ \t]*\)", RegexOptions.None, Timeout)]
    private static partial Regex ToolchainRegex();

    [GeneratedRegex(@"\bsourceCompatibility[ \t]*=[ \t]*(?:JavaVersion\.VERSION_)?['""]?(?<value>\d+(?:[._]\d+)?)", RegexOptions.None, Timeout)]
    private static partial Regex SourceCompatibilityRegex();

    [GeneratedRegex(@"(?m)(?:^[ \t]*(?:def|val|var)[ \t]+|\bext\.|\bextra\[[ \t]*""|\bext\[[ \t]*['""])(?<name>\w+)['""]?\]?[ \t]*(?::[ \t]*String[ \t]*)?=[ \t]*['""](?<value>[^'""$\n]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex VariableRegex();

    [GeneratedRegex(@"\bext[ \t]*\{(?<body>[^{}]*)\}", RegexOptions.None, Timeout)]
    private static partial Regex ExtBlockRegex();

    [GeneratedRegex(@"(?m)^[ \t]*(?:set\([ \t]*['""])?(?<name>\w+)['""]?[ \t]*[=,][ \t]*['""](?<value>[^'""$\n]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex ExtEntryRegex();

    [GeneratedRegex(@"\$(?:\{(?<braced>\w+)\}|(?<plain>[A-Za-z_]\w*))", RegexOptions.None, Timeout)]
    private static partial Regex SubstitutionRegex();

    [GeneratedRegex(@"url[ \t]*(?:=|\()?[ \t]*(?:uri[ \t]*\()?[ \t]*['""]http://", RegexOptions.None, Timeout)]
    private static partial Regex InsecureUrlRegex();

    [GeneratedRegex(@"rootProject\.name[ \t]*=[ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex RootNameRegex();

    [GeneratedRegex(@"(?m)^[ \t]*include(?![a-zA-Z])[ \t]*\(?(?<args>[^\n]*)", RegexOptions.None, Timeout)]
    private static partial Regex IncludeRegex();

    [GeneratedRegex(@"\bincludeBuild[ \t]*\(?[ \t]*['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex IncludeBuildRegex();

    [GeneratedRegex(@"['""](?<value>[^'""]+)['""]", RegexOptions.None, Timeout)]
    private static partial Regex QuotedRegex();
}
