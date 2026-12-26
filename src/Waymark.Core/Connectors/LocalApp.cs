using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Waymark.Core.Connectors;

/// <summary>
/// An app Waymark installs on this computer from npm and runs itself while its agents work: the part of a manifest that says which program, exactly.
/// </summary>
/// <param name="Version">The one version that was tested; never a range.</param>
/// <param name="Publisher">Who publishes it, for the owner.</param>
/// <param name="Page">Where its source and documentation are.</param>
/// <param name="Entry">The script Node.js runs, below the installed folder.</param>
/// <param name="Node">The oldest Node.js it runs on, one for each major version it supports; every later major version counts as supported.</param>
/// <param name="SizeMb">About how much it takes on the disk.</param>
/// <param name="ResolvedOn">The day its dependencies were tested: npm picks them as they were then.</param>
/// <param name="Digest">SHA-256 over every package of the tested tree (<see cref="LocalAppRules.DigestOf"/>). A tree that differs is not installed.</param>
/// <param name="Needs">What else has to be on the computer, in words.</param>
/// <param name="Args">Its arguments; {config}, {files} and {blockWaymark} are filled in at each start.</param>
/// <param name="Env">Environment variables it gets besides the few every program needs. It never gets Waymark's own environment.</param>
/// <param name="Config">Written to the file {config} stands for, with the same words filled in.</param>
/// <param name="SessionPerAgent">Each agent gets a running copy of its own, for apps that hold one thing at a time, such as a browser.</param>
public sealed record LocalApp(
    string Package,
    string Version,
    string Publisher,
    string Page,
    string Entry,
    IReadOnlyList<string> Node,
    int SizeMb,
    string ResolvedOn,
    string Digest,
    string? Needs = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    JsonElement? Config = null,
    bool SessionPerAgent = false);

/// <summary>The rules of apps that run on this computer, without any I/O.</summary>
public static partial class LocalAppRules
{
    public const string Registry = "https://registry.npmjs.org/";
    public const string ConfigWord = "{config}";
    public const string FilesWord = "{files}";

    /// <summary>Stands for the argument that keeps a Chrome away from Waymark's own ports.</summary>
    public const string BlockWord = "{blockWaymark}";

    private const string Scheme = "npm:";
    private const int KeyChars = 8;
    private const string Modules = "node_modules/";

    // How browsers are told to work out of sight: the argument, and the setting in a configuration.
    private const string HeadlessArgument = "--headless";
    private const string HeadlessSetting = "headless";

    /// <summary>What Chrome says about an address <see cref="BlockArgument"/> keeps it from, and about one that does not exist.</summary>
    private const string NotResolved = "ERR_NAME_NOT_RESOLVED";

    /// <summary>What is stored as the address of an installed app: which package, which version, and by the digest which tree.</summary>
    public static string AddressOf(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return $"{Scheme}{app.Package}@{app.Version}#{app.Digest[..KeyChars]}";
    }

    /// <summary>Whether an address is an installed app's.</summary>
    public static bool IsProgram(string? address) => address is not null && address.StartsWith(Scheme, StringComparison.Ordinal);

    /// <summary>"@playwright/mcp 0.0.88", for the owner; the address itself when it is not an installed app's.</summary>
    public static string TextOf(string address) => Read(address) is { } read ? $"{read.Package} {read.Version}" : address;

    /// <summary>The name of the folder an installed app is in; null when the address is not an installed app's.</summary>
    public static string? FolderOf(string? address) => Read(address) is { } read ? $"{read.Version}-{read.Key}" : null;

    private static (string Package, string Version, string Key)? Read(string? address) =>
        AddressShape().Match(address ?? string.Empty) is { Success: true } match ? (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value) : null;

    /// <summary>What is wrong with the local part of a manifest.</summary>
    public static IReadOnlyList<string> Errors(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var errors = new List<string>();
        if (!PackageName().IsMatch(app.Package ?? string.Empty) || !ExactVersion().IsMatch(app.Version ?? string.Empty))
        {
            errors.Add("local: package and version must name one exact npm package");
        }

        if (string.IsNullOrWhiteSpace(app.Publisher) || app.Page?.StartsWith("https://", StringComparison.Ordinal) != true || app.SizeMb < 1)
        {
            errors.Add("local: publisher, an https page and sizeMb are required");
        }

        if (app.Entry?.StartsWith(Modules, StringComparison.Ordinal) != true || app.Entry.Contains("..", StringComparison.Ordinal) || app.Entry.Contains('\\', StringComparison.Ordinal))
        {
            errors.Add("local: entry must be a script below node_modules");
        }

        if (app.Node is not { Count: > 0 } || app.Node.Any(text => !Version.TryParse(text, out var version) || version.Build < 0))
        {
            errors.Add("local: node must list versions such as 20.0.0");
        }

        if (!DateOnly.TryParseExact(app.ResolvedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || !Sha256().IsMatch(app.Digest ?? string.Empty))
        {
            errors.Add("local: resolvedOn must be a day and digest a SHA-256");
        }

        if ((app.Args ?? []).Any(arg => Fill(arg, _ => string.Empty).Contains('{', StringComparison.Ordinal)))
        {
            errors.Add("local: args know {config}, {files} and {blockWaymark} only");
        }

        if ((app.Args ?? []).Any(arg => arg.Contains(ConfigWord, StringComparison.Ordinal)) != app.Config.HasValue)
        {
            errors.Add("local: config and {config} go together");
        }

        return errors;
    }

    /// <summary>Whether a Node.js is new enough: at least the oldest one listed for its major version, or a later major version than every one listed.</summary>
    public static bool NodeFits(IReadOnlyList<string> oldest, Version node)
    {
        ArgumentNullException.ThrowIfNull(oldest);
        ArgumentNullException.ThrowIfNull(node);
        var listed = oldest.Select(Version.Parse).ToList();
        return node.Major > listed.Max(version => version.Major) || listed.Any(version => version.Major == node.Major && node >= version);
    }

    /// <summary>"22.22.3, 24.15.0, 26.0.0 or newer".</summary>
    public static string NodeText(IReadOnlyList<string> oldest) => string.Join(", ", oldest) + " or newer";

    /// <summary>"v22.24.0" as Node.js prints it; null for anything else.</summary>
    public static Version? NodeVersion(string? printed) => Version.TryParse((printed ?? string.Empty).Trim().TrimStart('v').Split('-')[0], out var version) && version.Build >= 0 ? version : null;

    /// <summary>Puts the values of one start into an argument.</summary>
    public static string Fill(string text, Func<string, string> value)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(value);
        foreach (var word in new[] { ConfigWord, FilesWord, BlockWord })
        {
            text = text.Replace(word, value(word), StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>
    /// The argument that keeps a Chrome an agent controls away from Waymark's own ports, or the agent could open the page where its own calls are
    /// approved. The port is refused under every name and address, after a redirect and for scripts in a page.
    /// </summary>
    public static string BlockArgument(IEnumerable<int> ports) =>
        "--host-resolver-rules=" + string.Join(',', ports.Select(port => string.Create(CultureInfo.InvariantCulture, $"MAP *:{port} ~NOTFOUND")));

    /// <summary>
    /// Why a page did not open when it was one of Waymark's own: the browser only says that the address does not exist, and an agent takes that for a
    /// server that is down. Null for every other answer.
    /// </summary>
    /// <param name="answer">What the browser answered.</param>
    /// <param name="sent">What the agent asked for.</param>
    public static string? BlockedNote(IEnumerable<int> ports, string answer, IEnumerable<string> sent)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(sent);
        if (!answer.Contains(NotResolved, StringComparison.Ordinal))
        {
            return null;
        }

        var texts = sent.Prepend(answer).ToList();
        foreach (var port in ports)
        {
            var named = string.Create(CultureInfo.InvariantCulture, $@":{port}(?!\d)");
            if (texts.Any(text => Regex.IsMatch(text, named, RegexOptions.CultureInvariant)))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"\nPort {port} is Waymark itself. It is running, and this browser is kept away from it on purpose, under every name and address: an agent that could open Waymark could approve its own requests. Do not try another address. Tell the user that only they can open this page, in their own browser.");
            }
        }

        return null;
    }

    /// <summary>Whether the app works in a window that is kept out of sight, so it can be shown.</summary>
    public static bool HidesWindow(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return (app.Args ?? []).Contains(HeadlessArgument) || (app.Config is { } config && Show(JsonNode.Parse(config.GetRawText())));
    }

    /// <summary>The same app with its window on the screen. Everything else stays, also what keeps it from Waymark's ports.</summary>
    public static LocalApp WithWindow(LocalApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var config = app.Config;
        if (config is { } settings && JsonNode.Parse(settings.GetRawText()) is { } node && Show(node))
        {
            config = JsonSerializer.SerializeToElement(node);
        }

        return app with { Args = app.Args?.Where(arg => arg != HeadlessArgument).ToList(), Config = config };
    }

    // Switches every "headless": true off, in place; whether there was one.
    private static bool Show(JsonNode? node)
    {
        var found = false;
        switch (node)
        {
            case JsonObject settings:
                foreach (var (name, value) in settings.ToList())
                {
                    if (name == HeadlessSetting && value?.GetValueKind() == JsonValueKind.True)
                    {
                        settings[name] = false;
                        found = true;
                    }
                    else
                    {
                        found |= Show(value);
                    }
                }

                break;

            case JsonArray items:
                foreach (var item in items)
                {
                    found |= Show(item);
                }

                break;
        }

        return found;
    }

    /// <summary>
    /// SHA-256 over the name, version and checksum of every package in a package-lock.json, each once, in ordinal order. Null when the lock holds
    /// anything but registry packages with a SHA-512 checksum: then nothing vouches for what would be installed.
    /// </summary>
    public static string? DigestOf(string lockJson)
    {
        try
        {
            using var document = JsonDocument.Parse(lockJson);
            var lines = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in document.RootElement.GetProperty("packages").EnumerateObject().Where(entry => entry.Name.Length > 0))
            {
                var resolved = Text(entry.Value, "resolved");
                var integrity = Text(entry.Value, "integrity");
                if (resolved?.StartsWith(Registry, StringComparison.Ordinal) != true || integrity?.StartsWith("sha512-", StringComparison.Ordinal) != true)
                {
                    return null;
                }

                var name = Text(entry.Value, "name") ?? entry.Name[(entry.Name.LastIndexOf(Modules, StringComparison.Ordinal) + Modules.Length)..];
                lines.Add($"{name}@{Text(entry.Value, "version")} {integrity}");
            }

            return lines.Count == 0 ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ExactVersion();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256();

    [GeneratedRegex(@"^npm:((?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*)@(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)#([0-9a-f]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex AddressShape();
}
