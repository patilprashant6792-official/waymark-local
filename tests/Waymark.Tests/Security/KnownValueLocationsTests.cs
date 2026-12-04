using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class KnownValueLocationsTests
{
    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData("src/Api/appsettings.Development.json")]
    [InlineData("local.settings.json")]
    [InlineData("web.config")]
    [InlineData("infra/prod.tfvars")]
    [InlineData("docker-compose.override.yml")]
    [InlineData("NuGet.Config")]
    public void SettingsFilesOfAWorkspaceAreRecognised(string path) => Assert.True(KnownValueLocations.IsWorkspaceSettingsFile(path), path);

    [Theory]
    [InlineData("Program.cs")]
    [InlineData("package.json")]
    [InlineData("README.md")]
    [InlineData(null)]
    [InlineData("")]
    public void OrdinaryFilesAreNot(string? path) => Assert.False(KnownValueLocations.IsWorkspaceSettingsFile(path));

    [Theory]
    [InlineData(".env", "env-file")]
    [InlineData(".env.production", "env-file")]
    [InlineData("appsettings.json", "settings-file")]
    [InlineData("web.config", "config-file")]
    public void EachSettingsFileGetsAKind(string name, string kind) => Assert.Equal(kind, KnownValueLocations.KindOfWorkspaceFile(name));

    [Fact]
    public void TheMachineFilesLiveUnderTheHomeFolderAndWindowsAddsItsRoamingFolder()
    {
        var home = Path.Combine(Path.GetTempPath(), "home-x");
        var roaming = Path.Combine(Path.GetTempPath(), "roaming-x");

        var unix = KnownValueLocations.MachineFiles(home, null);
        var windows = KnownValueLocations.MachineFiles(home, roaming);

        Assert.All(unix, file => Assert.StartsWith(home, file.Path, StringComparison.Ordinal));
        Assert.Contains(unix, file => file.Path == Path.Combine(home, ".aws", "credentials") && file.Kind == "aws-credentials");
        Assert.True(windows.Count > unix.Count);
        Assert.Contains(windows, file => file.Path.StartsWith(roaming, StringComparison.Ordinal));
        Assert.All(windows, file => Assert.Equal(file.Kind, SensitiveDataScanner.KindOf(file.Kind)));
    }

    [Fact]
    public void UserSecretsHaveARootPerPlatform()
    {
        var home = Path.Combine(Path.GetTempPath(), "home-y");

        Assert.Single(KnownValueLocations.UserSecretsRoots(home, null));
        Assert.Equal(2, KnownValueLocations.UserSecretsRoots(home, Path.Combine(Path.GetTempPath(), "roaming-y")).Count);
    }
}
