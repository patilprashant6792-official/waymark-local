using Waymark.Host.Cli;
using Waymark.Host.Updates;

namespace Waymark.Tests.Updates;

/// <summary>What the update notice tells the owner to run.</summary>
public sealed class UpdateGuideTests
{
    [Fact]
    public void OnMacTheScriptIsMadeRunnableFirst() =>
        Assert.Equal(["chmod +x update.sh", "./update.sh"], UpdateGuide.ForClone(windows: false).Commands.Split('\n'));

    [Fact]
    public void OnWindowsItIsTheCommandFile() => Assert.Equal(@".\update.cmd", UpdateGuide.ForClone(windows: true).Commands);

    [Fact]
    public void ThisComputerGetsItsOwnCommands() =>
        Assert.Equal(UpdateGuide.ForClone(OperatingSystem.IsWindows()), UpdateGuide.ForThisComputer(new PackageLayout("/x", IsTool: false, InstalledPackage: null)));

    // Whoever installed the package has no clone: one command for every system, and nothing to switch to.
    [Theory]
    [InlineData(true, "Command Prompt")]
    [InlineData(false, "Terminal")]
    public void ACopyFromThePackageIsUpdatedWithItsCommand(bool windows, string terminal)
    {
        var guide = UpdateGuide.ForPackage(windows);

        Assert.True(guide.FromPackage);
        Assert.Equal(terminal, guide.Terminal);
        Assert.Equal("waymark update", guide.Commands);
        Assert.Null(guide.SwitchCommands);
        Assert.True(UpdateGuide.ForThisComputer(new PackageLayout("/x", IsTool: false, InstalledPackage: "0.7.0")).FromPackage);
    }

    // A clone keeps its script, and is told how to become a package copy.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACloneCanSwitchToThePackage(bool windows)
    {
        var guide = UpdateGuide.ForClone(windows);

        Assert.False(guide.FromPackage);
        Assert.Equal(["dotnet tool install -g Waymark.Local", "waymark install"], guide.SwitchCommands!.Split('\n'));
    }

    /// <summary>A script that is renamed or moved must not leave the notice pointing at nothing.</summary>
    [Theory]
    [InlineData("update.cmd")]
    [InlineData("update.sh")]
    public void TheScriptItNamesIsInTheRepository(string script) => Assert.True(File.Exists(Path.Combine(Root(), script)), script);

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Waymark.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The tests do not run inside the repository.");
    }
}
