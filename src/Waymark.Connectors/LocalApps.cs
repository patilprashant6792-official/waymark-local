using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>
/// Installs apps from npm into Waymark's own data folder and says how to start them. One folder per app: a folder per version, and "files", where the
/// app works and saves. npm runs no script of any package, reads no npm settings of the owner, and what it resolved is compared with the tested tree
/// before anything is downloaded.
/// </summary>
/// <param name="root">The folder of all apps.</param>
/// <param name="ownPorts">Waymark's own ports, which a browser of an app must not reach.</param>
/// <param name="node">The Node.js they run on.</param>
public sealed class LocalApps(string root, IReadOnlyCollection<int> ownPorts, NodeRuntime node, ILogger<LocalApps> logger) : ILocalApps
{
    /// <summary>The folder of Waymark's own Node.js, beside those of the apps. No app can have this name.</summary>
    public const string NodeFolder = ".node";
    private const string FilesFolder = "files";
    private const string StagingPrefix = ".new-";

    /// <summary>Written last, so a folder that has it is complete. It holds how to start this version, whatever a later Waymark knows about the app.</summary>
    private const string SpecFile = "waymark-app.json";

    private const string ConfigFile = "waymark-config.json";
    private const string LockFile = "package-lock.json";
    private const string UserSettings = "npmrc-user";
    private const string GlobalSettings = "npmrc-global";
    private const int MaxErrorChars = 300;
    private static readonly TimeSpan NpmLimit = TimeSpan.FromMinutes(8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ProxyVariables = ["HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy", "NODE_EXTRA_CA_CERTS"];

    public async Task InstallAsync(ConnectorManifest manifest, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var app = manifest.Local ?? throw new ArgumentException("This app is not one that runs here.", nameof(manifest));
        var (program, cli) = await node.FindAsync(app, fetch: true, ct).ConfigureAwait(false);
        var home = Path.Combine(root, manifest.Id);
        var target = Path.Combine(home, LocalAppRules.FolderOf(LocalAppRules.AddressOf(app))!);
        var staging = Path.Combine(home, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            var package = new { name = "waymark-app", version = "1.0.0", @private = true, dependencies = new Dictionary<string, string> { [app.Package] = app.Version } };
            await File.WriteAllTextAsync(Path.Combine(staging, "package.json"), JsonSerializer.Serialize(package), ct).ConfigureAwait(false);
            // Empty settings of its own: the owner's could name another registry or carry a token. npm refuses one file for both kinds.
            await File.WriteAllTextAsync(Path.Combine(staging, UserSettings), string.Empty, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(staging, GlobalSettings), string.Empty, ct).ConfigureAwait(false);

            // First only the list of packages, as npm would have picked them on the day of the test; it is checked before any of them is downloaded.
            await NpmAsync(program, cli, staging, ["install", "--package-lock-only", $"--before={app.ResolvedOn}T00:00:00Z"], ct).ConfigureAwait(false);
            var found = LocalAppRules.DigestOf(await File.ReadAllTextAsync(Path.Combine(staging, LockFile), ct).ConfigureAwait(false));
            if (!string.Equals(found, app.Digest, StringComparison.Ordinal))
            {
                logger.LogError("npm resolved other packages for {Package} {Version} than the tested ones: {Found} instead of {Expected}", app.Package, app.Version, found, app.Digest);
                throw new ConnectorUnavailableException("npm offered other packages than the ones tested with Waymark, so nothing was installed.");
            }

            await NpmAsync(program, cli, staging, ["ci"], ct).ConfigureAwait(false);
            if (!File.Exists(EntryOf(staging, app)))
            {
                throw new ConnectorUnavailableException("npm finished, but the program is not there. Nothing was installed.");
            }

            Delete(Path.Combine(staging, "cache"));
            await File.WriteAllTextAsync(Path.Combine(staging, SpecFile), JsonSerializer.Serialize(app, Json), ct).ConfigureAwait(false);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
            logger.LogInformation("Installed {Package} {Version} for the connector {Connector}", app.Package, app.Version, manifest.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConnectorUnavailableException("Its files could not be written: " + ConnectorRules.OneLine(ex.Message, MaxErrorChars), ex);
        }
        finally
        {
            Delete(staging);
        }
    }

    public async Task<ConnectorProgram> LaunchAsync(string id, string address, bool window, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var folder = Path.Combine(root, id, LocalAppRules.FolderOf(address) ?? throw new ArgumentException("That is not the address of an installed app.", nameof(address)));
        var spec = Path.Combine(folder, SpecFile);
        LocalApp? app = null;
        try
        {
            app = File.Exists(spec) ? JsonSerializer.Deserialize<LocalApp>(await File.ReadAllTextAsync(spec, ct).ConfigureAwait(false), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "The installed app {Connector} could not be read", id);
        }

        if (app is null || !File.Exists(EntryOf(folder, app)))
        {
            throw new ConnectorUnavailableException("Its program is not on this computer any more. The owner can install it again on Waymark's Connectors page.");
        }

        // Decided at each start, so a copy that was installed before can show its window too.
        app = window ? LocalAppRules.WithWindow(app) : app;

        var (program, _) = await node.FindAsync(app, fetch: false, ct).ConfigureAwait(false);
        var files = Path.Combine(root, id, FilesFolder);
        var config = Path.Combine(folder, ConfigFile);
        string Value(string word) => word switch
        {
            LocalAppRules.ConfigWord => config,
            LocalAppRules.FilesWord => files,
            _ => LocalAppRules.BlockArgument(ownPorts),
        };
        try
        {
            Directory.CreateDirectory(files);
            if (app.Config is { } settings)
            {
                // Written at every start: Waymark's ports can have changed, and it stays Waymark's whatever happened to the file. Moved into place, because
                // another agent's copy may be starting at the same moment.
                var fresh = config + "." + Guid.NewGuid().ToString("N");
                await File.WriteAllTextAsync(fresh, LocalAppRules.Fill(settings.GetRawText(), word => JsonEncodedText.Encode(Value(word)).ToString()), ct).ConfigureAwait(false);
                File.Move(fresh, config, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConnectorUnavailableException("Its files could not be written: " + ConnectorRules.OneLine(ex.Message, MaxErrorChars), ex);
        }

        var environment = EnvironmentOf(program);
        foreach (var (name, value) in app.Env ?? new Dictionary<string, string>())
        {
            environment[name] = value;
        }

        return new ConnectorProgram(program, [EntryOf(folder, app), .. (app.Args ?? []).Select(arg => LocalAppRules.Fill(arg, Value))], files, environment);
    }

    public void Keep(string id, string? address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var home = Path.Combine(root, id);
        if (address is null)
        {
            Delete(home);
            if (Folders(root).All(folder => Path.GetFileName(folder) == NodeFolder))
            {
                node.Remove();
            }

            return;
        }

        var keep = LocalAppRules.FolderOf(address);
        foreach (var folder in Folders(home).Where(folder => Path.GetFileName(folder) is var name && name != keep && name != FilesFolder))
        {
            Delete(folder);
        }
    }

    private static string EntryOf(string folder, LocalApp app) => Path.Combine([folder, .. app.Entry.Split('/')]);

    // The few variables every program needs, and the folder of Node.js first in PATH: a tool the app starts must find the same one.
    private static Dictionary<string, string> EnvironmentOf(string program)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!);
        var path = environment.Keys.FirstOrDefault(name => string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        environment[path] = Path.GetDirectoryName(program) + Path.PathSeparator + environment.GetValueOrDefault(path);
        return environment;
    }

    private async Task NpmAsync(string program, string cli, string folder, IReadOnlyList<string> command, CancellationToken ct)
    {
        var environment = EnvironmentOf(program);
        foreach (var name in ProxyVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                environment[name] = value;
            }
        }

        string[] always =
        [
            "--ignore-scripts", "--omit=dev", "--no-audit", "--no-fund", "--no-update-notifier", "--loglevel=error",
            "--registry=" + LocalAppRules.Registry, "--userconfig=" + Path.Combine(folder, UserSettings), "--globalconfig=" + Path.Combine(folder, GlobalSettings), "--cache=" + Path.Combine(folder, "cache"),
        ];
        var (code, _, error) = await RunAsync(program, [cli, .. command, .. always], folder, environment, NpmLimit, ct).ConfigureAwait(false);
        if (code != 0)
        {
            logger.LogWarning("npm {Command} ended with {Code}: {Error}", command[0], code, ConnectorRules.OneLine(error, 2_000));
            throw new ConnectorUnavailableException(NpmProblem(error));
        }
    }

    /// <summary>npm's own error, as something the owner can act on.</summary>
    internal static string NpmProblem(string error)
    {
        bool Says(params string[] codes) => codes.Any(code => error.Contains(code, StringComparison.Ordinal));
        return Says("ENOTFOUND", "ECONNREFUSED", "ECONNRESET", "ETIMEDOUT", "EAI_AGAIN", "ERR_SOCKET_TIMEOUT") ? "npm could not reach its registry. Check the internet connection, then try again."
            : Says("EINTEGRITY") ? "A downloaded package did not match its checksum, so nothing was installed."
            : Says("ENOSPC") ? "The disk is full, so nothing was installed."
            : "npm could not install it: " + ConnectorRules.OneLine(error.Length == 0 ? "it gave no reason" : error, MaxErrorChars);
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(
        string file, IReadOnlyList<string> arguments, string folder, IReadOnlyDictionary<string, string> environment, TimeSpan limit, CancellationToken ct)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, string.Empty, ex.Message);
        }

        process.StandardInput.Close();
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timed.Token);
            var error = process.StandardError.ReadToEndAsync(timed.Token);
            await process.WaitForExitAsync(timed.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            await StopAsync(process).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new ConnectorUnavailableException("It took too long. Check the internet connection, then try again.");
        }
    }

    // Waits for the end, or its files could not be deleted.
    private static async Task StopAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or it does not end: nothing more can be done from here.
        }
    }

    private IReadOnlyList<string> Folders(string home)
    {
        try
        {
            return Directory.Exists(home) ? Directory.GetDirectories(home) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The folder {Folder} could not be read", home);
            return [];
        }
    }

    // What cannot be deleted now (a file still open on Windows) goes the next time the app is installed or updated.
    private void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The folder {Folder} could not be deleted", folder);
        }
    }
}
