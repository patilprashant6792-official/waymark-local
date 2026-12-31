using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Commands;
using Waymark.Core.Tools;
using Waymark.Host.Components.Theme;
using Waymark.Host.Mcp;
using Waymark.Host.Ui;
using Waymark.Modules.Code.Tools;
using Waymark.Modules.Commands;
using Waymark.Modules.Files.Tools;
using Waymark.Modules.NuGet.Tools;
using Waymark.Tests.Support;

namespace Waymark.Tests.Tools;

public sealed class ToolGroupTests
{
    private static readonly ToolRegistry Registry = new(
    [
        typeof(WaymarkTools).Assembly,
        typeof(CodeGrepTools).Assembly,
        typeof(FileWriteTool).Assembly,
        typeof(PackageTools).Assembly,
        typeof(CommandsModule).Assembly,
    ]);

    [Theory]
    [InlineData("waymark_guide", ToolGroup.Guide)]
    [InlineData("code_grep", ToolGroup.Code)]
    [InlineData("memory_recall", ToolGroup.Memory)]
    [InlineData("file_edit_lines", ToolGroup.Files)]
    [InlineData("folder_delete", ToolGroup.Files)]
    [InlineData("pkg_find", ToolGroup.Packages)]
    [InlineData("cmd_project", ToolGroup.Commands)]
    [InlineData("dotnet.test", ToolGroup.Commands)]
    [InlineData("terminal.shell_input", ToolGroup.Commands)]
    [InlineData("CODE_READ", ToolGroup.Code)]
    [InlineData("agents", ToolGroup.Agents)]
    [InlineData("something_new", ToolGroup.Other)]
    [InlineData("", ToolGroup.Other)]
    [InlineData(null, ToolGroup.Other)]
    public void ATool_BelongsToTheFamilyItsNameSays(string? name, ToolGroup expected) =>
        Assert.Equal(expected, ToolGroups.Of(name));

    [Fact]
    public void EveryRegisteredTool_HasAFamily()
    {
        Assert.NotEmpty(Registry.Tools);
        Assert.All(Registry.Tools, tool => Assert.NotEqual(ToolGroup.Other, ToolGroups.Of(tool.Name)));
        Assert.Equal(ToolGroup.Agents, ToolGroups.Of(Assert.Single(Registry.Tools, tool => tool.Name == AgentTools.ToolName).Name));
    }

    [Fact]
    public void TheAgentsFamily_HasItsOwnLookAndHomeLineFilter()
    {
        Assert.Equal("Agents", ToolGroups.Title(ToolGroup.Agents));
        Assert.Equal("wm-g-agents", ToolGroups.Css(ToolGroup.Agents));
        Assert.Equal(MudBlazor.Icons.Material.Outlined.SmartToy, ToolGroupView.Icon(ToolGroup.Agents));
        Assert.StartsWith("Agents:", ToolGroupView.Description(ToolGroup.Agents), StringComparison.Ordinal);
        Assert.Equal(LineFilter.Agents, ToolGroupView.FilterOf(ToolGroup.Agents));
        Assert.Equal(["agents", WallRules.ToolName], LineService.PrefixesOf(LineFilter.Agents));
    }

    [Fact]
    public void EveryFamilyButOther_HasPrefixesAndOtherHasNone()
    {
        Assert.All(ToolGroups.Ordered.Where(g => g != ToolGroup.Other), group => Assert.NotEmpty(ToolGroups.PrefixesOf(group)));
        Assert.Empty(ToolGroups.PrefixesOf(ToolGroup.Other));
        Assert.Equal(Enum.GetValues<ToolGroup>().Length, ToolGroups.Ordered.Distinct().Count());
    }

    [Fact]
    public void TheFamilySwitch_FiltersEachFamilyByItsOwnPrefixes()
    {
        foreach (var group in ToolGroupView.Switchable)
        {
            Assert.Equal(ToolGroups.PrefixesOf(group), LineService.PrefixesOf(ToolGroupView.FilterOf(group)));
        }
    }

    [Theory]
    [InlineData("code", ToolGroup.Code)]
    [InlineData(" Files ", ToolGroup.Files)]
    [InlineData("COMMANDS", ToolGroup.Commands)]
    [InlineData("agents", ToolGroup.Agents)]
    public void TheAddress_NamesAFamily(string name, ToolGroup expected) =>
        Assert.Equal(expected, ToolGroupView.Parse(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("other")]
    [InlineData("nonsense")]
    public void AnUnknownAddress_ShowsEveryFamily(string? name) =>
        Assert.Null(ToolGroupView.Parse(name));

    [Fact]
    public void ALine_ThatStartedACommand_IsACommandAndATerminalEventHasNoFamily()
    {
        var waiting = LineService.FromRun(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, DateTimeOffset.UnixEpoch));
        var notice = LineService.FromNotice(new TerminalNotice(7, 1, "api", TerminalNoticeKind.Crashed, "crashed", 1, DateTimeOffset.UnixEpoch));

        Assert.Equal(ToolGroup.Commands, LineView.Group(waiting));
        Assert.Equal(ToolGroup.Other, LineView.Group(notice));
    }

    [Fact]
    public void TheStyleSheet_DefinesEveryFamilyInBothThemes()
    {
        var css = ToolGroupStyle.Css;
        var dark = css.IndexOf(":root[data-theme=\"dark\"]{", StringComparison.Ordinal);
        Assert.True(dark > 0);
        foreach (var group in ToolGroups.Ordered)
        {
            var variable = ToolGroupStyle.Variable(group) + ":";
            Assert.Contains(variable, css[..dark], StringComparison.Ordinal);
            Assert.Contains(variable, css[dark..], StringComparison.Ordinal);
        }
    }

    // The family colours are small marks (an icon, a 3 px edge): WCAG asks 3:1 against the surface for graphics. Different families never share a colour.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFamilyColours_AreDistinctAndVisibleOnTheirSurface(bool dark)
    {
        string[] colours = dark
            ? [DesignSystem.Dark.GroupCode, DesignSystem.Dark.GroupMemory, DesignSystem.Dark.GroupFiles, DesignSystem.Dark.GroupPackages, DesignSystem.Dark.GroupCommands, DesignSystem.Dark.GroupAgents, DesignSystem.Dark.GroupConnectors]
            : [DesignSystem.Light.GroupCode, DesignSystem.Light.GroupMemory, DesignSystem.Light.GroupFiles, DesignSystem.Light.GroupPackages, DesignSystem.Light.GroupCommands, DesignSystem.Light.GroupAgents, DesignSystem.Light.GroupConnectors];
        var surface = dark ? DesignSystem.Dark.Surface : DesignSystem.Light.Surface;

        Assert.Equal(colours.Length, colours.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(colours, colour => Assert.True(Contrast(colour, surface) >= 3, $"{colour} is {Contrast(colour, surface):0.00}:1 on {surface}"));
    }

    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        static double Channel(string hex, int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(hex, 1)) + (0.7152 * Channel(hex, 3)) + (0.0722 * Channel(hex, 5));
    }
}
