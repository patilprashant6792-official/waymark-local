using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Waymark.Host.Cli;

namespace Waymark.Tests.Cli;

/// <summary>The files of the package name each other. One that is changed alone would only fail at nuget.org, in the registry or on a user's computer.</summary>
public sealed partial class PackageFilesTests
{
    private static readonly string Root = FindRoot();
    private static readonly string Packaging = Path.Combine("packaging", PackageLayout.PackageId);

    private static string Text(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

    private static string Version => XDocument.Load(Path.Combine(Root, "Directory.Build.props")).Descendants("Version").Single().Value;

    private static JsonElement Manifest
    {
        get
        {
            using var json = JsonDocument.Parse(Text(Packaging, ".mcp", "server.json"));
            return json.RootElement.Clone();
        }
    }

    [Fact]
    public void TheRegistryManifestHasThisVersionInBothPlaces()
    {
        Assert.Equal(Version, Manifest.GetProperty("version").GetString());
        Assert.Equal(Version, Manifest.GetProperty("packages")[0].GetProperty("version").GetString());
    }

    // The GitHub release page is made from this section, after the version was published: too late to find out that it is missing.
    [Fact]
    public void TheChangelogHasASectionForThisRelease()
    {
        var release = Version;
        Assert.SkipWhen(release.Contains('-'), "A preview has no section of its own.");
        var name = release.EndsWith(".0", StringComparison.Ordinal) ? release[..^2] : release;

        Assert.Matches($"(?m)^## {Regex.Escape(name)}\\r?$", Text("CHANGELOG.md"));
    }

    // An agent follows this page step by step, so every script it names must be there.
    [Fact]
    public void TheReleaseStepsNameScriptsThatExist()
    {
        var scripts = Regex.Matches(Text("docs", "packaging.md"), @"scripts/[\w-]+\.(sh|ps1)").Select(match => match.Value).Distinct().ToList();

        Assert.Contains("scripts/package.sh", scripts);
        Assert.Contains("scripts/github-release.sh", scripts);
        Assert.All(scripts, script => Assert.True(File.Exists(Path.Combine([Root, .. script.Split('/')])), script));
    }

    [Fact]
    public void TheManifestNamesThePackageAndItsKeyVariable()
    {
        var package = Manifest.GetProperty("packages")[0];

        Assert.Equal(PackageLayout.PackageId, package.GetProperty("identifier").GetString());
        Assert.Equal("mcp", package.GetProperty("packageArguments")[0].GetProperty("value").GetString());
        Assert.Equal(BridgeProgram.KeyVariable, package.GetProperty("environmentVariables")[0].GetProperty("name").GetString());
        // The registry refuses a longer one.
        Assert.InRange(Manifest.GetProperty("description").GetString()!.Length, 1, 100);
    }

    // The registry reads this line in the published README to see that the package and the listing have the same owner.
    [Fact]
    public void ThePackageReadmeCarriesTheRegistryName()
    {
        var name = Manifest.GetProperty("name").GetString()!;

        Assert.Matches("^io\\.github\\.[A-Za-z0-9-]+/waymark-local$", name);
        Assert.Contains($"<!-- mcp-name: {name} -->", Text(Packaging, "README.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheProjectPacksTheSameIdAndCommand()
    {
        var project = XDocument.Parse(Text(Packaging, PackageLayout.PackageId + ".csproj"));

        Assert.Equal(PackageLayout.PackageId, project.Descendants("PackageId").Single().Value);
        Assert.Equal(PackageLayout.CommandName, project.Descendants("ToolCommandName").Single().Value);
        Assert.Equal("McpServer", project.Descendants("PackageType").Single().Value);
    }

    // The scripts write what the program reads.
    [Theory]
    [InlineData("waymark.sh")]
    [InlineData("waymark.ps1")]
    public void TheInstallScriptsUseTheSameNames(string script)
    {
        var text = Text("scripts", script);

        Assert.Contains(PackageLayout.PackageId, text, StringComparison.Ordinal);
        Assert.Contains(PackageLayout.InstalledPackageFile, text, StringComparison.Ordinal);
        Assert.Contains(PackageLayout.ToolFile, text, StringComparison.Ordinal);
    }

    // Every option the program passes must be one the script takes: a wrong one would stop each install.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheScriptsTakeEveryOptionTheCommandPasses(bool windows)
    {
        var text = Text("scripts", windows ? "waymark.ps1" : "waymark.sh");
        var layout = new PackageLayout(Path.GetTempPath(), IsTool: true, InstalledPackage: null);
        var options = new[] { CliVerb.Install, CliVerb.Update, CliVerb.Uninstall }
            .SelectMany(verb => InstallScript.For(new CliCommand(verb, RemoveData: true), layout, "1.0.0", windows, 1).ArgumentList)
            .Where(argument => argument.StartsWith('-') && argument is not ("-NoProfile" or "-ExecutionPolicy" or "-File"))
            .Distinct();

        foreach (var option in options)
        {
            Assert.Contains(windows ? "$" + option[1..] : option, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ThePackageReadmeExplainsEveryCommand()
    {
        var readme = Text(Packaging, "README.md");

        foreach (var command in new[] { "waymark install", "waymark update", "waymark open", "`start`", "`stop`", "`status`", "waymark mcp", "waymark uninstall", "--remove-data" })
        {
            Assert.Contains(command, readme, StringComparison.Ordinal);
        }

        // nuget.org shows no pictures or pages by a path inside the repository.
        Assert.DoesNotMatch(RelativeLink(), readme);
    }

    // ---------- the macOS script, only the parts that stop before anything is touched ----------

    [Theory]
    [InlineData(1, "Unknown option: --what", "status", "--what")]
    [InlineData(1, "needs a value", "install", "--from")]
    [InlineData(1, "Unknown command 'dance'", "dance")]
    [InlineData(1, "The package folder is missing", "install", "--package")]
    [InlineData(1, "is not complete. Nothing was changed", "install", "--package", "--from", "/nonexistent", "--package-version", "1.0.0")]
    [InlineData(1, "Run: waymark install", "start", "--package")]
    [InlineData(1, "Run: bash install.sh", "start")]
    [InlineData(0, "Installed:   no", "status", "--package")]
    // Someone on a preview gets newer previews, as the update notice promises; a release stays with releases. The stand-in installs nothing, so it stops there.
    [InlineData(1, "asked: tool update -g Waymark.Local --prerelease\n", "update", "--package", "--package-version", "1.0.0-rc.1")]
    [InlineData(1, "asked: tool update -g Waymark.Local\n", "update", "--package", "--package-version", "1.0.0")]
    [InlineData(1, "asked: tool update -g Waymark.Local\n", "update", "--package")]
    public async Task TheMacScriptRefusesBeforeItChangesAnything(int expectedCode, string expected, params string[] arguments)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "The script is for macOS.");
        var home = Directory.CreateTempSubdirectory("waymark-home-");
        try
        {
            var start = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(Root, "scripts", "waymark.sh"));
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            // An empty home and other ports: the Waymark of this computer is never looked at. A stand-in ngrok keeps the script from installing one.
            var bin = Directory.CreateDirectory(Path.Combine(home.FullName, "bin")).FullName;
            foreach (var program in new[] { "ngrok", "dotnet" })
            {
                var path = Path.Combine(bin, program);
                // It says what it was asked, so a test can see it.
                await File.WriteAllTextAsync(path, "#!/bin/bash\necho \"asked: $*\"\nexit 0\n", TestContext.Current.CancellationToken);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            start.Environment["HOME"] = home.FullName;
            start.Environment["PATH"] = bin + ":/usr/bin:/bin:/usr/sbin:/sbin";
            start.Environment["Waymark__AdminPort"] = "47390";
            start.Environment["Waymark__McpPort"] = "47391";

            using var script = Process.Start(start)!;
            var output = script.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var error = script.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await script.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            var text = await output + await error;
            Assert.Equal(expectedCode, script.ExitCode);
            Assert.Contains(expected, text, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(home.FullName, "Library", "LaunchAgents")));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    // macOS runs these with the bash it ships, which reads a carriage return as part of a command.
    [Theory]
    [InlineData("waymark.sh")]
    [InlineData("package.sh")]
    [InlineData("github-release.sh")]
    public void ShellScriptsHaveUnixLineEndings(string script)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A checkout on Windows may convert line endings.");
        Assert.DoesNotContain('\r', Text("scripts", script));
    }

    [GeneratedRegex(@"\]\((?!https?://)")]
    private static partial Regex RelativeLink();

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Waymark.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The tests do not run inside the repository.");
    }
}
