using System.IO.Enumeration;

namespace Waymark.Core.Security;

/// <summary>A file Waymark reads secret values from, and the marker kind those values get.</summary>
public sealed record KnownValueFile(string Path, string Kind);

/// <summary>
/// Where credentials live on this computer: the files command-line tools keep their keys in (cloud CLIs, package managers, git, databases), the
/// .NET user-secrets folders, and the settings files a workspace keeps next to its code. Values read from them are hidden wherever they appear.
/// </summary>
public static class KnownValueLocations
{
    /// <summary>Workspace files that hold settings and their secrets. Code tools cannot open them; a command that prints them could.</summary>
    private static readonly string[] WorkspaceFileGlobs =
    [
        ".env", ".env.*", "appsettings*.json", "local.settings.json", "secrets.json", "web.config", "app.config", "connectionstrings.config",
        ".npmrc", ".yarnrc", ".yarnrc.yml", ".pypirc", ".netrc", "pip.conf", "pip.ini", "gcp-key.json", "credentials.json", "service-account*.json",
        "*.tfvars", "docker-compose*.yml", "docker-compose*.yaml", "compose*.yml", "compose*.yaml", "nuget.config", "gradle.properties",
        // Java: Spring and framework settings, Maven repository credentials and master password, Android SDK paths and signing data.
        "application*.properties", "application*.yml", "application*.yaml", "bootstrap*.properties", "bootstrap*.yml", "bootstrap*.yaml",
        "settings.xml", "settings-security.xml", "local.properties", "keystore.properties", "signing.properties",
    ];

    /// <summary>The credential files of this user that exist or may exist, for every platform at once (missing ones are skipped by the reader).</summary>
    /// <param name="home">The user's home folder.</param>
    /// <param name="roamingAppData">%APPDATA% on Windows; null elsewhere.</param>
    public static IReadOnlyList<KnownValueFile> MachineFiles(string home, string? roamingAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        var files = new List<KnownValueFile>
        {
            new(Path.Combine(home, ".aws", "credentials"), "aws-credentials"),
            new(Path.Combine(home, ".azure", "service_principal_entries.json"), "azure-credentials"),
            new(Path.Combine(home, ".azure", "msal_token_cache.json"), "azure-credentials"),
            new(Path.Combine(home, ".config", "gcloud", "application_default_credentials.json"), "gcloud-credentials"),
            new(Path.Combine(home, ".kube", "config"), "kubeconfig"),
            new(Path.Combine(home, ".docker", "config.json"), "docker-config"),
            new(Path.Combine(home, ".npmrc"), "npm-config"),
            new(Path.Combine(home, ".yarnrc.yml"), "npm-config"),
            new(Path.Combine(home, ".pypirc"), "pypi-config"),
            new(Path.Combine(home, ".config", "pip", "pip.conf"), "pip-config"),
            new(Path.Combine(home, "Library", "Application Support", "pip", "pip.conf"), "pip-config"),
            new(Path.Combine(home, ".netrc"), "netrc"),
            new(Path.Combine(home, "_netrc"), "netrc"),
            new(Path.Combine(home, ".git-credentials"), "git-credentials"),
            new(Path.Combine(home, ".config", "gh", "hosts.yml"), "gh-config"),
            new(Path.Combine(home, ".nuget", "NuGet", "NuGet.Config"), "nuget-config"),
            new(Path.Combine(home, ".terraform.d", "credentials.tfrc.json"), "terraform-credentials"),
            new(Path.Combine(home, ".pgpass"), "pgpass"),
            new(Path.Combine(home, ".my.cnf"), "mysql-config"),
            new(Path.Combine(home, ".gradle", "gradle.properties"), "gradle-properties"),
            new(Path.Combine(home, ".m2", "settings.xml"), "maven-settings"),
            new(Path.Combine(home, ".m2", "settings-security.xml"), "maven-settings"),
        };

        if (!string.IsNullOrWhiteSpace(roamingAppData))
        {
            files.Add(new(Path.Combine(roamingAppData, "gcloud", "application_default_credentials.json"), "gcloud-credentials"));
            files.Add(new(Path.Combine(roamingAppData, "pip", "pip.ini"), "pip-config"));
            files.Add(new(Path.Combine(roamingAppData, "GitHub CLI", "hosts.yml"), "gh-config"));
            files.Add(new(Path.Combine(roamingAppData, "NuGet", "NuGet.Config"), "nuget-config"));
            files.Add(new(Path.Combine(roamingAppData, "terraform.d", "credentials.tfrc.json"), "terraform-credentials"));
            files.Add(new(Path.Combine(roamingAppData, "postgresql", "pgpass.conf"), "pgpass"));
        }

        return files;
    }

    /// <summary>The folders that hold one sub-folder per .NET user-secrets id, each with a secrets.json.</summary>
    public static IReadOnlyList<string> UserSecretsRoots(string home, string? roamingAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        var roots = new List<string> { Path.Combine(home, ".microsoft", "usersecrets") };
        if (!string.IsNullOrWhiteSpace(roamingAppData))
        {
            roots.Add(Path.Combine(roamingAppData, "Microsoft", "UserSecrets"));
        }

        return roots;
    }

    /// <summary>True for a workspace file name that holds settings and their secrets (.env, appsettings.Development.json, web.config).</summary>
    public static bool IsWorkspaceSettingsFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = Path.GetFileName(fileName);
        return WorkspaceFileGlobs.Any(glob => FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase: true));
    }

    /// <summary>The marker kind for values read from a workspace settings file.</summary>
    public static string KindOfWorkspaceFile(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var name = Path.GetFileName(fileName).ToLowerInvariant();
        if (name == ".env" || name.StartsWith(".env.", StringComparison.Ordinal))
        {
            return "env-file";
        }

        return name.EndsWith(".json", StringComparison.Ordinal) ? "settings-file" : "config-file";
    }
}
