using System.Reflection;
using Waymark.Core.Workspaces;
using Waymark.Host.Ui;

namespace Waymark.Host.Updates;

/// <summary>
/// The GitHub repository and the commit this Waymark was built from. Both are stamped into the assembly by the build (PublishRepositoryUrl in
/// the project file, and the SDK's source revision), so a clone is compared with the repository its own update script pulls from.
/// </summary>
public sealed record BuildSource(string Owner, string Name, string Commit)
{
    private const string RepositoryUrlKey = "RepositoryUrl";
    private const int CommitLength = 40;

    /// <summary>Null when the build carries no GitHub address or no full commit, such as a build from a downloaded zip.</summary>
    public static BuildSource? ForThisProcess()
    {
        var url = typeof(BuildSource).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, RepositoryUrlKey, StringComparison.Ordinal))?.Value;
        return Create(url, AppInfo.Commit);
    }

    internal static BuildSource? Create(string? repositoryUrl, string? commit) =>
        commit is { Length: CommitLength } && commit.All(char.IsAsciiHexDigit) && GitHubRepoDetector.TryParseGitHubUrl(repositoryUrl, out var owner, out var name)
            ? new BuildSource(owner, name, commit)
            : null;
}
