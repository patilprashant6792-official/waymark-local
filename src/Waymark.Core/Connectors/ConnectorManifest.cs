using System.Text.Json;
using System.Text.Json.Serialization;
using Waymark.Core.Agents;

namespace Waymark.Core.Connectors;

/// <summary>What a manifest says about one of the app's tools, when the app's own word is missing or wrong.</summary>
/// <param name="Kind">"look" or "change".</param>
/// <param name="Hide">Waymark leaves the tool out: it is of no use to an agent, or goes further than an approval could show.</param>
public sealed record ConnectorManifestTool(string? Kind = null, string? Label = null, bool Hide = false)
{
    public ConnectorToolKind? KindOf() => Kind switch
    {
        "look" => ConnectorToolKind.Look,
        "change" => ConnectorToolKind.Change,
        _ => null,
    };
}

/// <summary>A value the owner types beside the token, sent as a header.</summary>
public sealed record ConnectorManifestField(string Header, string Label, string? Help = null, bool Required = false);

/// <param name="Kind">"browser", "none", "token" or "own-app".</param>
/// <param name="Scopes">What to ask the app for; empty lets the app's server decide.</param>
/// <param name="Parameters">Extra parameters of the sign-in page's address, for apps that need them.</param>
/// <param name="Help">A page that says how to make the token or register the application.</param>
/// <param name="Steps">What the owner does there, one line per step.</param>
public sealed record ConnectorManifestSignIn(
    string Kind,
    IReadOnlyList<string>? Scopes = null,
    IReadOnlyDictionary<string, string>? Parameters = null,
    IReadOnlyList<ConnectorManifestField>? Fields = null,
    string? Help = null,
    IReadOnlyList<string>? Steps = null);

public sealed record ConnectorManifestAgent(string? Model = null, long? DailyTokens = null, string? Instructions = null);

/// <summary>One connector Waymark ships: a JSON file inside the program.</summary>
/// <param name="Address">Its MCP server on the internet; for an app that runs here Waymark fills in which package it is.</param>
/// <param name="ChangeHeaders">Headers sent only when the agent may change things, for servers that are read-only unless told otherwise.</param>
/// <param name="Local">Set for an app Waymark installs and runs on this computer.</param>
public sealed record ConnectorManifest(
    int SchemaVersion,
    string Id,
    int Version,
    string Name,
    string Mark,
    string Line,
    string Does,
    string? Changes,
    string Address,
    ConnectorManifestSignIn SignIn,
    IReadOnlyDictionary<string, ConnectorManifestTool>? Tools = null,
    IReadOnlyDictionary<string, string>? ChangeHeaders = null,
    ConnectorManifestAgent? Agent = null,
    IReadOnlyList<string>? TryAsking = null,
    LocalApp? Local = null)
{
    /// <summary>Whether the app has anything to change; one that has not offers no choice of access.</summary>
    [JsonIgnore]
    public bool CanChange => !string.IsNullOrWhiteSpace(Changes);

    [JsonIgnore]
    public ConnectorSignIn SignInKind => ConnectorManifests.SignInOf(SignIn.Kind) ?? ConnectorSignIn.Browser;
}

/// <summary>The connectors this version ships. A manifest that does not read is left out with its reason; the others still work.</summary>
public sealed record ConnectorCatalog(IReadOnlyList<ConnectorManifest> Manifests, IReadOnlyList<string> Problems)
{
    public ConnectorManifest? Find(string? id) => Manifests.FirstOrDefault(manifest => string.Equals(manifest.Id, id, StringComparison.Ordinal));
}

/// <summary>Reads and checks manifests.</summary>
public static class ConnectorManifests
{
    public const int SchemaVersion = 1;
    public const string DefaultModel = "claude-haiku-5-5";
    public const long DefaultDailyTokens = 1_000_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static ConnectorSignIn? SignInOf(string? kind) => kind switch
    {
        "browser" => ConnectorSignIn.Browser,
        "none" => ConnectorSignIn.None,
        "token" => ConnectorSignIn.Token,
        "own-app" => ConnectorSignIn.OwnApp,
        _ => null,
    };

    /// <param name="files">File name and text of every manifest.</param>
    public static ConnectorCatalog Read(IEnumerable<KeyValuePair<string, string>> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var manifests = new List<ConnectorManifest>();
        var problems = new List<string>();
        foreach (var (file, text) in files.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            ConnectorManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<ConnectorManifest>(text, Json);
            }
            catch (JsonException ex)
            {
                problems.Add($"{file}: not a valid manifest ({ex.Message})");
                continue;
            }

            if (manifest is { Local: { } local, Address: null } && LocalAppRules.Errors(local).Count == 0)
            {
                manifest = manifest with { Address = LocalAppRules.AddressOf(local) };
            }
            var errors = manifest is null ? ["it is empty"] : Errors(manifest);
            if (manifest is null || errors.Count > 0)
            {
                problems.Add($"{file}: {string.Join("; ", errors)}");
            }
            else if (manifests.Any(other => other.Id == manifest.Id))
            {
                problems.Add($"{file}: the id '{manifest.Id}' is used twice");
            }
            else
            {
                manifests.Add(manifest);
            }
        }

        return new ConnectorCatalog([.. manifests.OrderBy(manifest => manifest.Name, StringComparer.OrdinalIgnoreCase)], problems);
    }

    public static IReadOnlyList<string> Errors(ConnectorManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var errors = new List<string>();
        if (manifest.SchemaVersion is < 1 or > SchemaVersion)
        {
            errors.Add($"schema version {manifest.SchemaVersion} is not one this Waymark reads");
        }

        if (manifest.Version < 1)
        {
            errors.Add("the version starts at 1");
        }

        if (string.IsNullOrWhiteSpace(manifest.Id) || !AgentRules.IsValidName(ConnectorRules.AgentNameOf(manifest.Id, ConnectorSource.Shipped)))
        {
            errors.Add("the id must be lower-case words joined by hyphens");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.Line) || string.IsNullOrWhiteSpace(manifest.Does))
        {
            errors.Add("name, line and does are required");
        }

        if (manifest.Does?.Length > ConnectorRules.MaxDoes || manifest.Changes?.Length > ConnectorRules.MaxDoes)
        {
            errors.Add($"does and changes hold at most {ConnectorRules.MaxDoes} characters");
        }

        if (manifest.Mark is not { Length: 2 })
        {
            errors.Add("the mark is two characters");
        }

        if (manifest.Local is { } local)
        {
            errors.AddRange(LocalAppRules.Errors(local));
            if (errors.Count == 0 && manifest.Address != LocalAppRules.AddressOf(local))
            {
                errors.Add("an app that runs here has no address of its own");
            }

            if (manifest.SignIn?.Kind != "none" || manifest.ChangeHeaders is { Count: > 0 })
            {
                errors.Add("an app that runs here has no sign-in and no headers");
            }
        }
        else if (ConnectorRules.AddressError(manifest.Address) is { } address)
        {
            errors.Add(address);
        }

        if (manifest.SignIn is null || SignInOf(manifest.SignIn.Kind) is null)
        {
            errors.Add("signIn.kind must be browser, none, token or own-app");
        }
        else if (manifest.SignIn.Help is { } help && !help.StartsWith("https://", StringComparison.Ordinal))
        {
            errors.Add("signIn.help must be an https address");
        }

        foreach (var (tool, told) in manifest.Tools ?? new Dictionary<string, ConnectorManifestTool>())
        {
            if (told.Kind is not null && told.KindOf() is null)
            {
                errors.Add($"tool '{tool}': kind must be look or change");
            }
        }

        return errors;
    }
}
