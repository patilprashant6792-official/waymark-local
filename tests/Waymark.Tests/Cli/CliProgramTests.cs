using Waymark.Host.Cli;
using Waymark.Host.Ui;

namespace Waymark.Tests.Cli;

public sealed class CliProgramTests
{
    private static readonly PackageLayout Tool = new(Path.GetTempPath(), IsTool: true, InstalledPackage: null);

    private static async Task<(int Code, string Output, string Error)> RunAsync(CliCommand command)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await CliProgram.RunAsync(command, Tool, output, error);
        return (code, output.ToString().Trim(), error.ToString().Trim());
    }

    [Fact]
    public async Task HelpNamesEveryCommand()
    {
        var (code, output, error) = await RunAsync(new CliCommand(CliVerb.Help));

        Assert.Equal(0, code);
        Assert.Empty(error);
        foreach (var verb in Enum.GetValues<CliVerb>().Except([CliVerb.Serve, CliVerb.Invalid, CliVerb.Help]))
        {
            Assert.Contains(verb.ToString().ToLowerInvariant(), output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheVersionIsTheBuildVersionAlone() => Assert.Equal((0, AppInfo.Version, string.Empty), await RunAsync(new CliCommand(CliVerb.Version)));

    [Fact]
    public async Task AWrongCommandSaysWhatIsWrongOnStderr()
    {
        var (code, output, error) = await RunAsync(CliCommand.Parse(["nonsense"], isTool: true));

        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("'nonsense'", error, StringComparison.Ordinal);
        Assert.Contains("waymark help", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheServerIsNotStartedHere() => await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(new CliCommand(CliVerb.Serve)));
}
