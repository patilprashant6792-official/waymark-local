using Waymark.Modules.Code.Skeleton;

namespace Waymark.Tests.Code;

/// <summary>N1 of the Java lab: a folder with no file a tool may open anywhere below it (out/, keys/) is not listed in the skeleton tree.</summary>
public sealed class TreeItemsHiddenFoldersTests
{
    private static FolderNode Folder(string name, int totalFiles, bool scanned = true, bool unreadable = false, bool incomplete = false) =>
        new(null, name, name, false) { Scanned = scanned, Unreadable = unreadable, Incomplete = incomplete, TotalFiles = totalFiles };

    [Fact]
    public void FoldersWithNothingVisibleAreLeftOutAndNotCounted()
    {
        var parent = Folder("07-ant-legacy", 3);
        parent.Folders.AddRange([Folder("out", 0), Folder("src", 3), Folder("keys", 0)]);

        var items = TreeItems.Of(parent, collapseThreshold: 50);

        Assert.Equal(["src"], items.Select(i => i.Folder!.Name));
        Assert.Equal(1, TreeItems.CountOf(parent, 50));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void AFolderTheScanCouldNotFinishOrReadIsStillListed(bool scanned, bool unreadable, bool incomplete) =>
        Assert.True(TreeItems.IsShown(Folder("x", 0, scanned, unreadable, incomplete)));

    [Fact]
    public void AFolderWithVisibleFilesIsListed() => Assert.True(TreeItems.IsShown(Folder("src", 1)));
}
