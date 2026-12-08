namespace Waymark.Core.Text;

/// <summary>Folders on this computer the Java readers look in. Shared by the code module (skeleton) and the packages module, which cannot reference each other.</summary>
public static class MavenLocations
{
    /// <summary>The user's local Maven repository, <c>~/.m2/repository</c>.</summary>
    public static string UserRepository { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".m2", "repository");

    /// <summary>Waymark's own cache of POMs it downloaded and checked, in the repository layout. The packages module writes it; the skeleton reads it.</summary>
    public static string DefaultPomCache { get; } = Path.Combine(Path.GetTempPath(), "Waymark", "maven-poms");

    /// <summary>The POM sources for static resolution: the local repository, then Waymark's POM cache.</summary>
    public static IPomSource DefaultPomSource(string? pomCache = null) =>
        new CompositePomSource(new LocalRepositoryPomSource(UserRepository), new FolderPomSource(pomCache ?? DefaultPomCache));
}
