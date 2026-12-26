using Waymark.Host.Updates;

namespace Waymark.Tests.Updates;

/// <summary>What the update notice tells the owner to run and to copy.</summary>
public sealed class UpdateGuideTests
{
    [Fact]
    public void OnMacTheScriptIsMadeRunnableFirst() =>
        Assert.Equal(["chmod +x update.sh", "./update.sh"], UpdateGuide.For(windows: false).Commands.Split('\n'));

    [Fact]
    public void OnWindowsItIsTheCommandFile()
    {
        var guide = UpdateGuide.For(windows: true);

        Assert.Equal(@".\update.cmd", guide.Commands);
        Assert.DoesNotContain("/", guide.Prompt + guide.Skills + guide.Help, StringComparison.Ordinal);
    }

    [Fact]
    public void ThisComputerGetsItsOwnCommands() =>
        Assert.Equal(UpdateGuide.For(OperatingSystem.IsWindows()), UpdateGuide.ForThisComputer);

    /// <summary>A file that is renamed or moved must not leave the notice pointing at nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EverythingItNamesIsInTheRepository(bool windows)
    {
        var root = Root();
        var guide = UpdateGuide.For(windows);
        string At(string path) => Path.Combine([root, .. path.Split('/', '\\')]);

        Assert.True(File.Exists(At(windows ? "update.cmd" : "update.sh")));
        Assert.True(File.Exists(At(guide.Prompt)), guide.Prompt);
        Assert.True(File.Exists(At(guide.Help)), guide.Help);
        Assert.NotEmpty(Directory.GetFiles(At(guide.Skills), "SKILL.md", SearchOption.AllDirectories));
    }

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
