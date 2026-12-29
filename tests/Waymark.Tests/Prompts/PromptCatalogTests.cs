using System.IO.Compression;
using Waymark.Host.Prompts;

namespace Waymark.Tests.Prompts;

/// <summary>The program carries exactly the prompts of the repository, so an installed package can offer them.</summary>
public sealed class PromptCatalogTests
{
    private static readonly PromptCatalog Catalog = PromptCatalog.Load();

    [Fact]
    public void TheMainPromptIsTheFileOfTheRepository()
    {
        Assert.False(Catalog.Main.IsSkill);
        Assert.Equal(Text("expert-programmer.md"), Catalog.Main.Text);
        Assert.Same(Catalog.Main, Catalog.All[0]);
    }

    /// <summary>A new skill folder also needs its line in PromptCatalog.SkillTexts; without it the Setup page would leave it out.</summary>
    [Fact]
    public void EverySkillFolderIsOfferedWithAllItsFiles()
    {
        var root = Path.Combine(Root(), "prompts", "skills");
        var folders = Directory.GetDirectories(root).Select(Path.GetFileName).Order(StringComparer.Ordinal);

        Assert.Equal(folders, Catalog.Skills.Select(skill => skill.Id).Order(StringComparer.Ordinal));
        foreach (var skill in Catalog.Skills)
        {
            var folder = Path.Combine(root, skill.Id);
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file) != ".DS_Store")
                .Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'));
            Assert.True(skill.IsSkill);
            Assert.NotEmpty(skill.Summary);
            Assert.Equal("SKILL.md", skill.Files[0].Path);
            Assert.Equal(files.Order(StringComparer.Ordinal), skill.Files.Select(file => file.Path).Order(StringComparer.Ordinal));
            Assert.All(skill.Files, file => Assert.Equal(Text(["skills", skill.Id, .. file.Path.Split('/')]), file.Text));
        }
    }

    /// <summary>claude.ai wants the skill's folder in the ZIP, not only the files inside it.</summary>
    [Fact]
    public void ASkillIsZippedWithItsFolder()
    {
        var skill = Catalog.Skills.Single(item => item.Id == "prompt-smith");

        using var zip = new ZipArchive(new MemoryStream(skill.ToZip()), ZipArchiveMode.Read);

        Assert.Equal("prompt-smith.zip", skill.ZipName);
        Assert.True(skill.Files.Count > 1);
        Assert.Equal(skill.Files.Select(file => "prompt-smith/" + file.Path), zip.Entries.Select(entry => entry.FullName));
        using var reader = new StreamReader(zip.GetEntry("prompt-smith/SKILL.md")!.Open());
        Assert.Equal(skill.Text, reader.ReadToEnd());
    }

    [Fact]
    public void TheHashFollowsTheTextOfEveryFileAndNothingElse()
    {
        static PromptItem Skill(string name, string second) =>
            PromptItem.Create("s", name, "", isSkill: true, [new PromptFile("SKILL.md", "one"), new PromptFile("more.md", second)]);

        Assert.Equal(Skill("A", "two").Hash, Skill("B", "two").Hash);
        Assert.NotEqual(Skill("A", "two").Hash, Skill("A", "three").Hash);
        Assert.Equal(Skill("A", "two").ToZip(), Skill("A", "two").ToZip());
    }

    [Fact]
    public void NothingHasWindowsLineEndings() =>
        Assert.All(Catalog.All.SelectMany(item => item.Files), file => Assert.DoesNotContain('\r', file.Text));

    private static string Text(params string[] path) => File.ReadAllText(Path.Combine([Root(), "prompts", .. path])).ReplaceLineEndings("\n");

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
