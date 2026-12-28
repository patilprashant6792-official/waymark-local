using Waymark.Host.Cli;

namespace Waymark.Tests.Cli;

public sealed class CliCommandTests
{
    private static CliCommand Parse(bool isTool, params string[] args) => CliCommand.Parse(args, isTool);

    // The installed program, a build and every existing start of the server keep working as they did.
    [Theory]
    [InlineData]
    [InlineData("--stdio")]
    [InlineData("--Waymark:McpPort=47201")]
    [InlineData("somethingElse")]
    public void TheProgramItselfIsTheServer(params string[] args) => Assert.Equal(CliVerb.Serve, Parse(isTool: false, args).Verb);

    [Fact]
    public void TheToolAloneExplainsItself() => Assert.Equal(CliVerb.Help, Parse(isTool: true).Verb);

    [Fact]
    public void TheToolStillServesStdio() => Assert.Equal(CliVerb.Serve, Parse(isTool: true, "--stdio").Verb);

    [Theory]
    [InlineData("install", CliVerb.Install)]
    [InlineData("INSTALL", CliVerb.Install)]
    [InlineData("update", CliVerb.Update)]
    [InlineData("uninstall", CliVerb.Uninstall)]
    [InlineData("start", CliVerb.Start)]
    [InlineData("stop", CliVerb.Stop)]
    [InlineData("open", CliVerb.Open)]
    [InlineData("status", CliVerb.Status)]
    public void TheToolManagesTheInstalledCopy(string word, CliVerb verb)
    {
        var command = Parse(isTool: true, word);

        Assert.Equal(verb, command.Verb);
        Assert.True(command.RunsTheScript);

        // The installed program must not stop or replace itself, and a clone has scripts of its own.
        var elsewhere = Parse(isTool: false, word);
        Assert.Equal(CliVerb.Invalid, elsewhere.Verb);
        Assert.Contains(PackageLayout.PackageId, elsewhere.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("help", CliVerb.Help)]
    [InlineData("--help", CliVerb.Help)]
    [InlineData("-h", CliVerb.Help)]
    [InlineData("--version", CliVerb.Version)]
    [InlineData("mcp", CliVerb.Mcp)]
    public void TheseWorkEverywhere(string word, CliVerb verb)
    {
        Assert.Equal(verb, Parse(isTool: true, word).Verb);
        Assert.Equal(verb, Parse(isTool: false, word).Verb);
        Assert.False(Parse(isTool: true, word).RunsTheScript);
    }

    [Fact]
    public void DataIsRemovedOnlyWhenAsked()
    {
        Assert.False(Parse(isTool: true, "uninstall").RemoveData);
        Assert.True(Parse(isTool: true, "uninstall", "--remove-data").RemoveData);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("install", "--remove-data")]
    [InlineData("install", "now")]
    [InlineData("uninstall", "--all")]
    [InlineData("mcp", "--port")]
    public void WhatItDoesNotKnowIsRefusedAndNamed(params string[] args)
    {
        var command = Parse(isTool: true, args);

        Assert.Equal(CliVerb.Invalid, command.Verb);
        Assert.Contains(args[^1], command.Problem, StringComparison.Ordinal);
    }
}
