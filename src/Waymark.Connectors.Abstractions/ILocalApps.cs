using Waymark.Core.Connectors;

namespace Waymark.Connectors.Abstractions;

/// <summary>The programs of the apps that run on this computer: puts them there, says how to start them and takes them away again.</summary>
public interface ILocalApps
{
    /// <summary>Installs exactly the tested packages, or nothing. An installed copy of the same version is replaced once the new one is complete.</summary>
    /// <exception cref="ConnectorUnavailableException">It could not be installed; the message is for the owner.</exception>
    Task InstallAsync(ConnectorManifest manifest, CancellationToken ct);

    /// <summary>How to start the installed app of that address.</summary>
    /// <param name="window">Show the window of an app that otherwise works out of sight, such as a browser. An app without one starts as always.</param>
    /// <exception cref="ConnectorUnavailableException">It is not installed, or this computer cannot run it (any more).</exception>
    Task<ConnectorProgram> LaunchAsync(string id, string address, bool window, CancellationToken ct);

    /// <summary>Deletes what is installed for an app except the version of that address; null deletes everything, also the files it saved. Never throws.</summary>
    void Keep(string id, string? address);
}

/// <summary>A program to run for one session. It speaks MCP on its input and output and ends when they close.</summary>
/// <param name="Environment">Its whole environment: nothing of Waymark's own is added.</param>
public sealed record ConnectorProgram(string File, IReadOnlyList<string> Arguments, string Folder, IReadOnlyDictionary<string, string> Environment);
