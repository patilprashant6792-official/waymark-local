using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>One file of the npm registry with the checksum it must have.</summary>
/// <param name="Sha512">Base64, as npm writes it after "sha512-".</param>
public sealed record NodeFile(string Path, string Sha512);

/// <summary>The Node.js and npm Waymark fetches for itself.</summary>
/// <param name="Node">Null when there is no build for this system.</param>
public sealed record NodeRelease(string Version, NodeFile? Node, NodeFile Npm)
{
    private const string Release = "24.24.0";

    /// <summary>
    /// The builds of nodejs.org as the npm registry carries them (the npm package "node" installs the same files). The checksums were taken, and the
    /// signatures of the Mac and Windows builds seen, on 2026-12-25.
    /// </summary>
    public static NodeRelease Shipped { get; } = new(
        Release,
        System("-") switch
        {
            "darwin-arm64" => Of("node-bin-darwin-arm64", "K2qDM8Gh8QKeRPyQ+Vm6LVXUcRQMahAuilrwoIos2/FOJGhvOCjpKTE844ccDZIJRHeoJ33bfWfwq/me3DN48g=="),
            "darwin-x64" => Of("node-darwin-x64", "11V3EhiGgaRnbDTYexypg1AsFdXWrU+dzH5P+/vAuuJ2gEHGV8BCdiMpp7yFIvhZNsoIa4hG3qeidNkbheT2rQ=="),
            "linux-arm64" => Of("node-linux-arm64", "pxQg6NSyNSbDkc/kp1M+AiVWL5piml+GwA7qVlho/cwdJ/7EHbxWGlyM4rnaDtsSN6opRIRQb3mt0tzoslDotQ=="),
            "linux-x64" => Of("node-linux-x64", "xYN4A7XAcYxmqIBttSk7fqc+bJzsZoID7vOkRt0Q15P21Sjc9NdoOQWk94YYs8LQNaCUhN7P0Kz0quC7Q6+/TA=="),
            "win-x64" => Of("node-win-x64", "3ZX45wc1m2tT3N/wBIqR2WlsmrdjJXJmjx99iR8PeYEdf0ZnYdSGPXITCanxm9fWG9fGSvi7YePeBhoiM4lqvw=="),
            "win-arm64" => Of("node-win-arm64", "oAoLx3asRFW+7hUCHErz8pcKQDNAvcD2lVVwQA8ao4AKvjScR98WEl6vpGcG7yixyGPtMSfD5Hv3txyaNA/K1g=="),
            _ => null,
        },
        new NodeFile("npm/-/npm-11.21.3.tgz", "5Cf+jE+XctbhH/zjOOqXC+ity7eec/Tkk4Ql38tf6w+1htp2wYPHmE4c1R1Es3DY227Ac14+SLrlYJwkBicbTg=="));

    private static NodeFile Of(string package, string sha512) => new($"{package}/-/{package}-{Release}.tgz", sha512);

    private static string System(string between) =>
        (OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "other")
        + between + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
}

/// <summary>A Node.js to run and the npm-cli.js that goes with it.</summary>
public sealed record NodeTool(string Program, string Npm);

/// <summary>
/// Finds the Node.js an app runs on: the owner's when it is new enough, otherwise a copy Waymark fetched for itself. The owner's is never touched.
/// </summary>
/// <param name="folder">Where Waymark's own copy goes.</param>
/// <param name="node">Finds the owner's Node.js.</param>
/// <param name="npm">Finds the npm-cli.js that belongs to a Node.js.</param>
/// <param name="handler">Makes the HTTP handler of a download; tests replace it.</param>
public sealed class NodeRuntime(string folder, Func<string?> node, Func<string, string?> npm, ILogger<NodeRuntime> logger, NodeRelease? release = null, Func<HttpMessageHandler>? handler = null) : IDisposable
{
    private const string Done = "complete";
    private const long MaxDownload = 120_000_000;
    private static readonly TimeSpan VersionLimit = TimeSpan.FromSeconds(15);
    private readonly NodeRelease _release = release ?? NodeRelease.Shipped;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string Own => Path.Combine(folder, _release.Version);

    private string OwnProgram => Path.Combine(Own, OperatingSystem.IsWindows() ? "node.exe" : "node");

    /// <param name="fetch">Whether Waymark may download its own copy now.</param>
    /// <exception cref="ConnectorUnavailableException">There is none that fits; the message is for the owner.</exception>
    public async Task<NodeTool> FindAsync(LocalApp app, bool fetch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (node() is { } theirs && await VersionAsync(theirs, ct).ConfigureAwait(false) is { } version && LocalAppRules.NodeFits(app.Node, version) && npm(theirs) is { } cli)
        {
            return new NodeTool(theirs, cli);
        }

        var tool = new NodeTool(OwnProgram, Path.Combine(Own, "npm", "bin", "npm-cli.js"));
        if (File.Exists(Path.Combine(Own, Done)))
        {
            return tool;
        }

        var wanted = LocalAppRules.NodeText(app.Node);
        if (!fetch)
        {
            throw new ConnectorUnavailableException($"It needs Node.js {wanted}, which is no longer there. The owner can install the app again on Waymark's Connectors page.");
        }

        if (_release.Node is null || !LocalAppRules.NodeFits(app.Node, Version.Parse(_release.Version)))
        {
            throw new ConnectorUnavailableException($"It needs Node.js {wanted}. Get it from nodejs.org, then try again.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(Path.Combine(Own, Done)))
            {
                await FetchAsync(_release.Node, ct).ConfigureAwait(false);
            }

            return tool;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes Waymark's own copy, once no app is left that could need it. Never throws.</summary>
    public void Remove() => Delete(folder);

    public void Dispose() => _gate.Dispose();

    private async Task FetchAsync(NodeFile build, CancellationToken ct)
    {
        var staging = Path.Combine(folder, ".new-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            using var http = new HttpClient(handler?.Invoke() ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
            var program = Path.Combine(staging, Path.GetFileName(OwnProgram));
            await using (var archive = await DownloadAsync(http, build, staging, ct).ConfigureAwait(false))
            {
                await ExtractAsync(archive, "package/bin/" + Path.GetFileName(OwnProgram), program, ct).ConfigureAwait(false);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            var unpacked = Path.Combine(staging, "unpacked");
            Directory.CreateDirectory(unpacked);
            await using (var archive = await DownloadAsync(http, _release.Npm, staging, ct).ConfigureAwait(false))
            await using (var plain = new GZipStream(archive, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(plain, unpacked, overwriteFiles: false, ct).ConfigureAwait(false);
            }

            Directory.Move(Path.Combine(unpacked, "package"), Path.Combine(staging, "npm"));
            Directory.Delete(unpacked, recursive: true);
            await File.WriteAllTextAsync(Path.Combine(staging, Done), _release.Version, ct).ConfigureAwait(false);
            // What is there without its mark is a copy that was never finished.
            Delete(Own);
            Directory.Move(staging, Own);
            logger.LogInformation("Fetched Node.js {Version} for the apps Waymark runs", _release.Version);
            foreach (var old in Directory.GetDirectories(folder).Where(other => other != Own))
            {
                Delete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException && ex is not HttpIOException)
        {
            throw new ConnectorUnavailableException("Node.js could not be written to the disk: " + ConnectorRules.OneLine(ex.Message, 200), ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new ConnectorUnavailableException("Node.js could not be downloaded. Check the internet connection, then try again.", ex);
        }
        finally
        {
            Delete(staging);
        }
    }

    // Checked as a whole before anything is taken out of it.
    private static async Task<Stream> DownloadAsync(HttpClient http, NodeFile file, string staging, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(LocalAppRules.Registry + file.Path), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var saved = new FileStream(Path.Combine(staging, Guid.NewGuid().ToString("N") + ".tgz"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81_920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[81_920];
            for (int read; (read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
            {
                hash.AppendData(buffer, 0, read);
                await saved.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (saved.Length > MaxDownload)
                {
                    throw new ConnectorUnavailableException("The download of Node.js is larger than it can be, so nothing was installed.");
                }
            }

            if (!string.Equals(Convert.ToBase64String(hash.GetHashAndReset()), file.Sha512, StringComparison.Ordinal))
            {
                throw new ConnectorUnavailableException("The download of Node.js did not match its checksum, so nothing was installed.");
            }

            saved.Position = 0;
            return saved;
        }
        catch
        {
            await saved.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ExtractAsync(Stream archive, string name, string target, CancellationToken ct)
    {
        await using var plain = new GZipStream(archive, CompressionMode.Decompress);
        await using var tar = new TarReader(plain);
        while (await tar.GetNextEntryAsync(cancellationToken: ct).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile && entry.Name == name)
            {
                await entry.ExtractToFileAsync(target, overwrite: false, ct).ConfigureAwait(false);
                return;
            }
        }

        throw new InvalidDataException("the archive holds no Node.js");
    }

    private async Task<Version?> VersionAsync(string program, CancellationToken ct)
    {
        var info = new ProcessStartInfo(program, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(program) };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(VersionLimit);
        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            try
            {
                var printed = await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return process.ExitCode == 0 ? LocalAppRules.NodeVersion(printed) : null;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(ex, "The Node.js at {Program} did not start", program);
            return null;
        }
    }

    private void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The folder {Folder} could not be deleted", path);
        }
    }
}
