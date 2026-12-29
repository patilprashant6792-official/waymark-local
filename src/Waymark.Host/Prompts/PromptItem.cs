using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Waymark.Host.Prompts;

/// <summary>One Markdown file of a prompt or skill.</summary>
/// <param name="Path">Relative to the skill's own folder, with forward slashes; just the name for the main prompt.</param>
public sealed record PromptFile(string Path, string Text);

/// <summary>Something the owner gives to their own Claude: the main prompt, which is pasted, or a skill, which is uploaded as a ZIP.</summary>
/// <param name="Id">Its file or folder name under prompts/. What the owner took is stored under it, so it must not change.</param>
/// <param name="Hash">Changes when any of its text changes, and with nothing else.</param>
public sealed record PromptItem(string Id, string Name, string Summary, bool IsSkill, IReadOnlyList<PromptFile> Files, string Hash)
{
    // A ZIP cannot hold a date before 1980. One fixed date keeps the bytes the same for the same text.
    private static readonly DateTimeOffset ZipDate = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The main prompt's text, or a skill's SKILL.md.</summary>
    public string Text => Files[0].Text;

    public string ZipName => Id + ".zip";

    public static PromptItem Create(string id, string name, string summary, bool isSkill, IReadOnlyList<PromptFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var all = new StringBuilder();
        foreach (var file in files)
        {
            all.Append(file.Path).Append('\0').Append(file.Text).Append('\0');
        }

        return new PromptItem(id, name, summary, isSkill, files, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString()))));
    }

    /// <summary>The skill as claude.ai takes it: a ZIP that holds the skill's folder, not only the files inside it.</summary>
    public byte[] ToZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Files)
            {
                var entry = zip.CreateEntry($"{Id}/{file.Path}");
                entry.LastWriteTime = ZipDate;
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(file.Text));
            }
        }

        return buffer.ToArray();
    }
}
