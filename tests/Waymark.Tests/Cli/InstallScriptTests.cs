using Waymark.Host.Cli;

namespace Waymark.Tests.Cli;

public sealed class InstallScriptTests
{
    private static readonly PackageLayout Layout = new(Path.Combine(Path.GetTempPath(), "tool folder"), IsTool: true, InstalledPackage: null);

    private static (string Program, string[] Arguments, bool OwnWindow) Call(CliVerb verb, bool windows, bool removeData = false)
    {
        var start = InstallScript.For(new CliCommand(verb, removeData), Layout, "0.8.0", windows, processId: 42);
        return (start.FileName, [.. start.ArgumentList], start.UseShellExecute);
    }

    private static string Script(string name) => Path.Combine(Layout.Folder, "scripts", name);

    [Fact]
    public void OnMacInstallCopiesFromTheToolsOwnFolder()
    {
        var (program, arguments, ownWindow) = Call(CliVerb.Install, windows: false);

        Assert.Equal("/bin/bash", program);
        Assert.Equal([Script("waymark.sh"), "install", "--package", "--package-version", "0.8.0", "--from", Layout.Folder], arguments);
        Assert.False(ownWindow);
    }

    [Fact]
    public void OnWindowsInstallCopiesFromTheToolsOwnFolder()
    {
        var (program, arguments, ownWindow) = Call(CliVerb.Install, windows: true);

        Assert.EndsWith("powershell.exe", program, StringComparison.Ordinal);
        Assert.Equal(
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script("waymark.ps1"), "install", "-Package", "-PackageVersion", "0.8.0", "-From", Layout.Folder],
            arguments);
        Assert.False(ownWindow);
    }

    // Windows cannot replace a program that runs.
    [Fact]
    public void AnUpdateOnWindowsWaitsForThisProcessInItsOwnWindow()
    {
        var (_, arguments, ownWindow) = Call(CliVerb.Update, windows: true);

        Assert.True(ownWindow);
        Assert.Equal(["update", "-Package", "-PackageVersion", "0.8.0", "-WaitFor", "42"], arguments[^6..]);
    }

    [Fact]
    public void AnUpdateOnMacStaysInTheTerminal()
    {
        var (_, arguments, ownWindow) = Call(CliVerb.Update, windows: false);

        Assert.False(ownWindow);
        Assert.Equal([Script("waymark.sh"), "update", "--package", "--package-version", "0.8.0"], arguments);
    }

    [Theory]
    [InlineData(false, "--remove-data")]
    [InlineData(true, "-RemoveData")]
    public void DataIsRemovedOnlyWhenAsked(bool windows, string option)
    {
        Assert.DoesNotContain(option, Call(CliVerb.Uninstall, windows).Arguments);
        Assert.Equal(option, Call(CliVerb.Uninstall, windows, removeData: true).Arguments[^1]);
    }

    [Theory]
    [InlineData(CliVerb.Serve)]
    [InlineData(CliVerb.Mcp)]
    [InlineData(CliVerb.Help)]
    [InlineData(CliVerb.Invalid)]
    public void OtherCommandsAreNotForTheScript(CliVerb verb) => Assert.Throws<ArgumentException>(() => Call(verb, windows: false));
}
