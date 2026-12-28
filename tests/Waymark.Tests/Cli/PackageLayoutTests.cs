using Waymark.Host.Cli;

namespace Waymark.Tests.Cli;

public sealed class PackageLayoutTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("waymark-layout-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_folder, name), text);

    [Fact]
    public void ABuildIsNeitherAToolNorAnInstalledPackage()
    {
        var layout = PackageLayout.Read(_folder);

        Assert.False(layout.IsTool);
        Assert.Null(layout.InstalledPackage);
        // Null keeps the default, the project's folder.
        Assert.Null(layout.ContentRoot);
    }

    [Fact]
    public void TheToolIsKnownByItsSettingsFile()
    {
        Write(PackageLayout.ToolFile, "<DotNetCliTool />");

        Assert.True(PackageLayout.Read(_folder).IsTool);
    }

    [Theory]
    [InlineData("0.8.0\n", "0.8.0")]
    [InlineData("0.8.0\r\n", "0.8.0")]
    [InlineData("", null)]
    [InlineData(" \n", null)]
    public void AnInstalledCopyKnowsItsPackageVersion(string text, string? expected)
    {
        Write(PackageLayout.InstalledPackageFile, text);

        Assert.Equal(expected, PackageLayout.Read(_folder).InstalledPackage);
    }

    // A client starts --stdio in any folder; the settings and pages are beside the program.
    [Fact]
    public void APublishedCopyServesItsOwnFolder()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "wwwroot"));

        var layout = PackageLayout.Read(_folder + Path.DirectorySeparatorChar);

        Assert.Equal(_folder, layout.Folder);
        Assert.Equal(_folder, layout.ContentRoot);
    }
}
