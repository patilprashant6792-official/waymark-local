using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Waymark.Core.Guides;
using Waymark.Core.Tools;

namespace Waymark.Tests.Guides;

/// <summary>
/// The size limit of the built-in guides, checked on the real embedded resources. GuideCatalog refuses to start when a guide is over
/// <see cref="GuideRules.MaxChars"/>, so an oversized guide must fail here, in the test run, and never first at install.
/// The limit was raised from 25,000 to 35,000 when the Java section made the code guide too long. The original budget and the guides known to be
/// over it are pinned below: trimming a guide, or another guide growing past the budget, makes a test fail and says what to change.
/// </summary>
public sealed class BuiltInGuideLimitsTests
{
    /// <summary>The budget every guide met before the Java work; the goal to return to.</summary>
    private const int OriginalBudget = 25_000;

    /// <summary>Temporarily over the original budget. Empty this set, and set GuideRules.MaxChars back to 25,000, once each is trimmed.</summary>
    private static readonly string[] KnownOverBudget = ["code"];

    private static readonly Assembly[] GuideAssemblies =
    [
        typeof(Waymark.Host.Mcp.WaymarkTools).Assembly,
        typeof(Waymark.Modules.Code.CodeModule).Assembly,
        typeof(Waymark.Modules.NuGet.PackagesModule).Assembly,
        typeof(Waymark.Modules.Files.FilesModule).Assembly,
        typeof(Waymark.Modules.Commands.CommandsModule).Assembly,
    ];

    public static TheoryData<string> Modules => [.. Guides().Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public void TheLimitIsTheRaisedValue() =>
        Assert.True(GuideRules.MaxChars == 35_000, $"GuideRules.MaxChars is {GuideRules.MaxChars:N0}. If it was lowered on purpose, update this test and KnownOverBudget.");

    [Fact]
    public void EveryModuleHasExactlyOneGuide() =>
        Assert.Equal(["code", "commands", "files", "host", "packages"], Guides().Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Modules))]
    public void EachGuideFitsTheLimitTheCatalogEnforces(string module)
    {
        var length = Guides()[module].Length;

        Assert.True(length is > 0 and <= GuideRules.MaxChars, $"The '{module}' guide has {length:N0} characters; the limit is {GuideRules.MaxChars:N0}. Waymark would not start.");
    }

    [Fact]
    public void OnlyTheKnownGuidesAreOverTheOriginalBudget()
    {
        var over = Guides().Where(g => g.Value.Length > OriginalBudget).Select(g => $"{g.Key} ({g.Value.Length:N0})").Order(StringComparer.Ordinal).ToList();
        var names = over.Select(o => o[..o.IndexOf(' ', StringComparison.Ordinal)]).ToList();

        Assert.True(
            names.SequenceEqual(KnownOverBudget.Order(StringComparer.Ordinal)),
            $"Guides over the original {OriginalBudget:N0}-character budget: [{string.Join(", ", over)}]; expected [{string.Join(", ", KnownOverBudget)}]. "
            + "A guide that grew past the budget must be trimmed; a guide that was trimmed below it comes off KnownOverBudget.");
    }

    [Fact]
    public void TheCatalogStartsWithTheRealGuides()
    {
        var catalog = new GuideCatalog(new NoTools(), GuideAssemblies, new FixedHostPrompt());

        Assert.Equal(Guides().Keys.Order(StringComparer.Ordinal), catalog.Modules);
    }

    private static Dictionary<string, string> Guides()
    {
        var guides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var assembly in GuideAssemblies)
        {
            foreach (var resource in assembly.GetManifestResourceNames()
                .Where(r => r.StartsWith(GuideRules.ResourcePrefix, StringComparison.Ordinal) && r.EndsWith(GuideRules.ResourceSuffix, StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var module = resource[GuideRules.ResourcePrefix.Length..^GuideRules.ResourceSuffix.Length].ToLowerInvariant();
                Assert.True(guides.TryAdd(module, GuideRules.Normalize(reader.ReadToEnd())), $"Two guides for '{module}'.");
            }
        }

        return guides;
    }

    private sealed class NoTools : IToolRegistry
    {
        public IReadOnlyList<ToolDescriptor> Tools => [];

        public bool TryGet(string name, [NotNullWhen(true)] out ToolDescriptor? descriptor)
        {
            descriptor = null;
            return false;
        }
    }

    private sealed class FixedHostPrompt : IHostPrompt
    {
        public Task<HostPromptText> GetOwnerTextAsync(CancellationToken ct) => Task.FromResult(new HostPromptText(string.Empty, null, null));

        public Task SaveOwnerTextAsync(string text, string changedBy, CancellationToken ct) => Task.CompletedTask;

        public Task<string> HashAsync(HostTemplate template, CancellationToken ct) => Task.FromResult("hash");

        public Task<string> RenderAsync(HostTemplate template, CancellationToken ct) => Task.FromResult("overview");
    }
}
