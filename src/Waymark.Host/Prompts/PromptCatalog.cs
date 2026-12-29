using System.Reflection;

namespace Waymark.Host.Prompts;

/// <summary>
/// The prompts and skills of the repository's prompts folder, built into the program. So a copy installed from the package has them too, without a clone or
/// the internet, and they are always the ones of the version that runs.
/// </summary>
public sealed class PromptCatalog
{
    public const string MainId = "expert-programmer";

    private const string ResourcePrefix = "Waymark.Prompts/";
    private const string SkillsPrefix = ResourcePrefix + "skills/";
    private const string SkillFile = "SKILL.md";

    /// <summary>What the Setup page says about each skill. The description inside SKILL.md is written for Claude, not for people.</summary>
    internal static readonly IReadOnlyList<(string Id, string Name, string Summary)> SkillTexts =
    [
        ("effort-mirror", "Effort mirror", "Deep work: sizes a task, lists every job a senior would do, and does them all."),
        ("end-to-end-code-completion", "End-to-end code completion", "Whole features in one pass: every layer, a clean build, and tests written."),
        ("prompt-smith", "Prompt smith", "Better prompts and skills: shorter, with no rule lost."),
    ];

    private PromptCatalog(PromptItem main, IReadOnlyList<PromptItem> skills)
    {
        Main = main;
        Skills = skills;
        All = [main, .. skills];
    }

    public PromptItem Main { get; }

    public IReadOnlyList<PromptItem> Skills { get; }

    /// <summary>The main prompt first, then the skills.</summary>
    public IReadOnlyList<PromptItem> All { get; }

    public static PromptCatalog Load()
    {
        var assembly = typeof(PromptCatalog).Assembly;
        // A build on Windows writes the folders of a resource name with backslashes.
        var resources = assembly.GetManifestResourceNames().ToDictionary(name => name.Replace('\\', '/'), StringComparer.Ordinal);
        var mainFile = MainId + ".md";
        var main = PromptItem.Create(
            MainId,
            "Main prompt",
            "How a careful senior engineer works, and how Claude uses Waymark.",
            isSkill: false,
            [new PromptFile(mainFile, Read(assembly, resources, ResourcePrefix + mainFile))]);
        return new PromptCatalog(main, [.. SkillTexts.Select(skill => Skill(assembly, resources, skill))]);
    }

    private static PromptItem Skill(Assembly assembly, Dictionary<string, string> resources, (string Id, string Name, string Summary) skill)
    {
        var folder = $"{SkillsPrefix}{skill.Id}/";
        List<PromptFile> files = [new(SkillFile, Read(assembly, resources, folder + SkillFile))];
        files.AddRange(resources.Keys
            .Where(name => name.StartsWith(folder, StringComparison.Ordinal) && name != folder + SkillFile)
            .Order(StringComparer.Ordinal)
            .Select(name => new PromptFile(name[folder.Length..], Read(assembly, resources, name))));
        return PromptItem.Create(skill.Id, skill.Name, skill.Summary, isSkill: true, files);
    }

    // One kind of line ending, so a build of a Windows checkout does not look like a changed prompt.
    private static string Read(Assembly assembly, Dictionary<string, string> resources, string name)
    {
        using var stream = (resources.TryGetValue(name, out var resource) ? assembly.GetManifestResourceStream(resource) : null)
            ?? throw new InvalidOperationException($"The prompt {name} is not built into the program.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
