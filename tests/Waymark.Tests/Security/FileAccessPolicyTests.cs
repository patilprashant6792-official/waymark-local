using Waymark.Core.Security;
using Waymark.Tests.Support;

namespace Waymark.Tests.Security;

public sealed class FileAccessPolicyTests
{
    private const string SecretsReason = "This file type holds configuration secrets, keys or databases. If this one is yours to open, unblock it under Workspaces, Access rules.";

    private static readonly FileAccessPolicy Policy = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("./src/./Program.cs")]
    [InlineData("src/Program.cs")]
    [InlineData("src\\Program.cs")]
    [InlineData("README")]
    [InlineData("Dockerfile")]
    [InlineData("LOGO.CS")]
    [InlineData("docs/guide.md")]
    [InlineData(".editorconfig")]
    [InlineData(".gitignore")]
    [InlineData(".github/workflows/build.yml")]
    [InlineData("src/App.razor")]
    [InlineData("a/b/c/d.tsx")]
    [InlineData("notebooks/analysis.ipynb")]
    [InlineData("src/App.vue")]
    [InlineData("src/routes/+page.svelte")]
    [InlineData("Views/Home/Index.cshtml")]
    public void OrdinaryPathsAreAllowed(string? path) => Assert.Null(Policy.Evaluate(path));

    [Theory]
    [InlineData(".git/config", ".git")]
    [InlineData("node_modules/pkg/index.js", "node_modules")]
    [InlineData("src/bin/Debug/a.cs", "bin")]
    [InlineData("OBJ/x.cs", "OBJ")]
    [InlineData(".venv/lib/x.py", ".venv")]
    [InlineData("web/.next/cache.js", ".next")]
    [InlineData("coverage/index.html", "coverage")]
    [InlineData(".ssh/known_hosts", ".ssh")]
    [InlineData("app/logs/today.txt", "logs")]
    [InlineData("pkg/site-packages/a.py", "site-packages")]
    [InlineData("packages/x/y.cs", "packages")]
    [InlineData("src/__pycache__/a.pyi", "__pycache__")]
    [InlineData("src\\obj\\a.cs", "obj")]
    [InlineData("nb/.ipynb_checkpoints/a-checkpoint.ipynb", ".ipynb_checkpoints")]
    public void RestrictedFoldersAreRefusedAnywhereInThePath(string path, string folder)
    {
        var reason = Policy.Evaluate(path);

        Assert.NotNull(reason);
        Assert.Contains($"'{folder}' is a restricted folder", reason);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("config/.env")]
    [InlineData("web.config")]
    [InlineData("src/app.config")]
    [InlineData("id_rsa")]
    [InlineData("id_rsa.pub")]
    [InlineData("gcp-key.json")]
    [InlineData(".npmrc")]
    [InlineData(".yarnrc.yml")]
    [InlineData(".pypirc")]
    [InlineData(".netrc")]
    [InlineData("pip.conf")]
    [InlineData("pip.ini")]
    [InlineData("ConnectionStrings.config")]
    [InlineData("appsettings.json")]
    [InlineData("src/appsettings.Production.json")]
    [InlineData(".env.local")]
    [InlineData("tls/server.pem")]
    [InlineData("SERVER.PEM")]
    [InlineData("cert.pfx")]
    [InlineData("store.p12")]
    [InlineData("signing.key")]
    [InlineData("ca.cert")]
    [InlineData("app.db")]
    [InlineData("x.sqlite")]
    [InlineData("x.mdf")]
    [InlineData("x.ldf")]
    public void SecretBearingFileNamesAreRefused(string path) => Assert.Equal(SecretsReason, Policy.Evaluate(path));

    [Theory]
    [InlineData("src/PasswordHasher.cs", "password")]
    [InlineData("docs/token-guide.md", "token")]
    [InlineData("src/Private/A.cs", "private")]
    [InlineData("lib/ApiKey.cs", "apikey")]
    [InlineData("src/Credentials.cs", "credential")]
    [InlineData("src/secret.cs", "secret")]
    [InlineData("src/MySecretToken.cs", "secret")]
    [InlineData("a/SECRET/b.cs", "secret")]
    public void SensitiveWordsAnywhereInThePathAreRefused(string path, string keyword) =>
        Assert.Equal($"The path contains '{keyword}', which marks sensitive content. If it is your code, unblock it under Workspaces, Access rules.", Policy.Evaluate(path));

    [Theory]
    [InlineData("logo.png", ".png")]
    [InlineData("lib/native.dll", ".dll")]
    [InlineData("a/archive.ZIP", ".ZIP")]
    [InlineData("doc.pdf", ".pdf")]
    [InlineData("run.exe", ".exe")]
    public void FileTypesOffTheAllowListAreRefused(string path, string extension) =>
        Assert.Equal($"The extension '{extension}' is not on the allowed list.", Policy.Evaluate(path));

    [Fact]
    public void FoldersAreCheckedBeforeFileNames()
    {
        var reason = Policy.Evaluate(".git/.env");

        Assert.NotNull(reason);
        Assert.Contains("restricted folder", reason);
    }

    [Fact]
    public void FileNamesAreCheckedBeforeSensitiveWords() => Assert.Equal(SecretsReason, Policy.Evaluate("secret/.env"));

    [Fact]
    public void SensitiveWordsAreCheckedBeforeTheExtension()
    {
        var reason = Policy.Evaluate("secret/logo.png");

        Assert.NotNull(reason);
        Assert.Contains("'secret'", reason);
    }

    [Fact]
    public void ThePolicyAloneDoesNotResolveParentSegments()
    {
        // Keeping paths inside the workspace is the path guard's job; the policy only judges the names it is given.
        Assert.Null(Policy.Evaluate("../x.cs"));
    }

    [Fact]
    public void AdditionalExtensionOpensThatFileTypeOnly()
    {
        // .proto is allowed by default since Java support, so a type that is not on the list stands in for it.
        var policy = new FileAccessPolicy([".capnp"]);

        Assert.Null(policy.Evaluate("api/service.capnp"));
        Assert.NotNull(Policy.Evaluate("api/service.capnp"));
        Assert.NotNull(policy.Evaluate("api/service.thrift"));
    }

    [Fact]
    public void AdditionalExtensionsAreTrimmedAndLowerCased()
    {
        var policy = new FileAccessPolicy(["  .CAPNP "]);

        Assert.Contains(".capnp", policy.AllowedExtensions);
        Assert.Null(policy.Evaluate("a.capnp"));
    }

    [Fact]
    public void AdditionalExtensionOfMaximumLengthIsAccepted()
    {
        var policy = new FileAccessPolicy([".abcdefghijklmno"]);

        Assert.Null(policy.Evaluate("a.abcdefghijklmno"));
    }

    [Theory]
    [InlineData("proto")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".a-b")]
    [InlineData(".abcdefghijklmnop")]
    [InlineData(".with space")]
    public void InvalidAdditionalExtensionIsRejected(string extension) =>
        Assert.Throws<ArgumentException>(() => new FileAccessPolicy([extension]));

    [Fact]
    public void NullAdditionalExtensionIsRejected() =>
        Assert.Throws<ArgumentException>(() => new FileAccessPolicy([null!]));

    [Fact]
    public void AdditionalExtensionsNeverLiftABuiltInBlock()
    {
        var policy = new FileAccessPolicy([".db", ".png", ".pem"]);

        Assert.Equal(SecretsReason, policy.Evaluate("app.db"));
        Assert.Equal(SecretsReason, policy.Evaluate("tls/server.pem"));
        var reason = policy.Evaluate(".git/logo.png");
        Assert.NotNull(reason);
        Assert.Contains("restricted folder", reason);
    }

    [Fact]
    public void ConfigurationListIsSplitTrimmedAndBlanksAreIgnored()
    {
        var policy = FileAccessPolicy.FromConfiguration(new TestConfiguration((FileAccessPolicy.AdditionalExtensionsKey, "  .proto , .GQL ,, ")));

        Assert.Null(policy.Evaluate("api/service.proto"));
        Assert.Null(policy.Evaluate("api/schema.gql"));
        Assert.Contains(".gql", policy.AllowedExtensions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingOrBlankConfigurationMeansTheDefaultList(string? value)
    {
        var policy = FileAccessPolicy.FromConfiguration(new TestConfiguration((FileAccessPolicy.AdditionalExtensionsKey, value)));

        Assert.Equal(Policy.AllowedExtensions.Order(), policy.AllowedExtensions.Order());
    }

    [Fact]
    public void InvalidConfiguredExtensionStopsStartUp() =>
        Assert.Throws<ArgumentException>(() => FileAccessPolicy.FromConfiguration(new TestConfiguration((FileAccessPolicy.AdditionalExtensionsKey, "proto"))));

    [Fact]
    public void NullConfigurationIsRefused() =>
        Assert.Throws<ArgumentNullException>(() => FileAccessPolicy.FromConfiguration(null!));

    [Fact]
    public void NullRulesAreRefused() =>
        Assert.Throws<ArgumentNullException>(() => Policy.Evaluate("a.cs", null!));

    [Fact]
    public void EnsureAllowedAcceptsAnAllowedPath()
    {
        Policy.EnsureAllowed("src/Program.cs");
        Policy.EnsureAllowed(null);
    }

    [Fact]
    public void EnsureAllowedThrowsWithThePathAndTheReason()
    {
        var exception = Assert.Throws<FileAccessDeniedException>(() => Policy.EnsureAllowed(".env"));

        Assert.Equal(".env", exception.Path);
        Assert.Equal(SecretsReason, exception.Reason);
        Assert.Contains(".env", exception.Message);
        Assert.Contains(SecretsReason, exception.Message);
    }

    [Fact]
    public void TheBaselineIsListedForTheAdminPage()
    {
        Assert.Contains(".git", FileAccessPolicy.BaselineFolders);
        Assert.Contains("node_modules", FileAccessPolicy.BaselineFolders);
        Assert.Contains(".env", FileAccessPolicy.BaselineFileNames);
        Assert.Contains("*.pem", FileAccessPolicy.BaselineFileNames);
        Assert.Contains("secret", FileAccessPolicy.BaselineKeywords);
        Assert.Contains(".cs", Policy.AllowedExtensions);
    }

    [Theory]
    [InlineData("src/main/java/com/acme/Order.java")]
    [InlineData("web/WEB-INF/views/index.jsp")]
    [InlineData("build.gradle")]
    [InlineData("build.gradle.kts")]
    [InlineData("gradle.properties")]
    [InlineData("src/main/kotlin/A.kt")]
    [InlineData("src/main/groovy/A.groovy")]
    [InlineData("src/main/proto/order.proto")]
    [InlineData("src/main/resources/templates/page.ftl")]
    [InlineData("src/main/resources/META-INF/MANIFEST.MF")]
    [InlineData("src/main/resources/META-INF/spring.factories")]
    [InlineData("proguard-rules.pro")]
    [InlineData("gradle.lockfile")]
    [InlineData("buildscript-gradle.lockfile")]
    [InlineData("gradle/dependency-locks/compileClasspath.lockfile")]
    [InlineData("gradle/libs.versions.toml")]
    public void JavaFileTypesAreAllowed(string path) => Assert.Null(Policy.Evaluate(path));

    [Theory]
    [InlineData("settings.xml")]
    [InlineData(".mvn/settings-security.xml")]
    [InlineData("local.properties")]
    [InlineData("keystore.properties")]
    [InlineData("signing.properties")]
    [InlineData("release.jks")]
    [InlineData("app.keystore")]
    [InlineData("trust.truststore")]
    [InlineData("x.bks")]
    [InlineData("AuthKey.p8")]
    [InlineData("key.gpg")]
    [InlineData("key.asc")]
    [InlineData("secring.gpg")]
    [InlineData("src/main/resources/application.properties")]
    [InlineData("src/main/resources/application-prod.yml")]
    [InlineData("src/main/resources/application.yaml")]
    [InlineData("src/main/resources/bootstrap.properties")]
    [InlineData("src/main/resources/bootstrap.yml")]
    [InlineData("src/main/resources/bootstrap-dev.yaml")]
    public void JavaSecretFilesAreRefused(string path) => Assert.Equal(SecretsReason, Policy.Evaluate(path));

    [Theory]
    [InlineData(".gradle/caches/x.txt", ".gradle")]
    [InlineData("repo/.m2/repository/a.xml", ".m2")]
    [InlineData(".kotlin/sessions/a.txt", ".kotlin")]
    public void JavaCacheFoldersAreRefused(string path, string folder) =>
        Assert.Contains($"'{folder}' is a restricted folder", Policy.Evaluate(path), StringComparison.Ordinal);

    [Theory]
    [InlineData("src/main/resources/META-INF/services/com.acme.spi.Provider")]
    [InlineData("META-INF/services/javax.annotation.processing.Processor")]
    public void ServiceLoaderFilesAreText(string path) => Assert.Null(Policy.Evaluate(path));

    [Fact]
    public void ANameWithADotOutsideServicesStillNeedsAnAllowedExtension() =>
        Assert.Equal("The extension '.Provider' is not on the allowed list.", Policy.Evaluate("META-INF/com.acme.spi.Provider"));

    [Theory]
    [InlineData("src/main/java/com/acme/auth/token/JwtTokenProvider.java")]
    [InlineData("src/main/java/com/acme/security/PasswordEncoder.java")]
    [InlineData("src/main/java/com/acme/secrets/Vault.java")]
    [InlineData("src/main/java/com/acme/CredentialsMapper.java")]
    public void JavaSourcesAreExemptFromTheSensitiveWordRule(string path) => Assert.Null(Policy.Evaluate(path));

    [Theory]
    [InlineData("src/main/java/com/acme/auth/token/keys.txt", "token")]
    [InlineData("src/main/java/com/acme/auth/token/Reader.kt", "token")]
    public void OtherFilesInTheSameFoldersStillHitTheWordRule(string path, string keyword) =>
        Assert.Equal($"The path contains '{keyword}', which marks sensitive content. If it is your code, unblock it under Workspaces, Access rules.", Policy.Evaluate(path));

    [Fact]
    public void AnEmptyExemptionListRestoresTheWordRuleForJava()
    {
        var strict = new FileAccessPolicy(null, []);

        Assert.Equal("The path contains 'token', which marks sensitive content. If it is your code, unblock it under Workspaces, Access rules.", strict.Evaluate("src/auth/token/JwtTokenProvider.java"));
        Assert.Empty(strict.KeywordExemptExtensions);
        Assert.Equal([".java"], Policy.KeywordExemptExtensions);
    }

    [Fact]
    public void TheExemptionListIsReadFromConfiguration()
    {
        var configured = FileAccessPolicy.FromConfiguration(new TestConfiguration((FileAccessPolicy.KeywordExemptExtensionsKey, ".java, .KT")));
        var none = FileAccessPolicy.FromConfiguration(new TestConfiguration((FileAccessPolicy.KeywordExemptExtensionsKey, "")));
        var unset = FileAccessPolicy.FromConfiguration(new TestConfiguration());

        Assert.Equal(2, configured.KeywordExemptExtensions.Count);
        Assert.Null(configured.Evaluate("src/token/Reader.kt"));
        Assert.Empty(none.KeywordExemptExtensions);
        Assert.Equal([".java"], unset.KeywordExemptExtensions);
    }

    [Theory]
    [InlineData("src/main/java/com/acme/auth/token")]
    [InlineData("src/main/java/com/acme/security/password/")]
    [InlineData("src\\main\\java\\credentials")]
    public void AWalkerEntersAFolderNamedWithASensitiveWordSoItsJavaFilesAreIndexed(string folder)
    {
        Assert.Null(Policy.EvaluateWalkFolder(folder, WorkspaceAccessRules.Empty));
        Assert.NotNull(Policy.Evaluate($"{folder.TrimEnd('/')}/{FileAccessPolicy.FolderProbeName}"));
    }

    [Theory]
    [InlineData("src/token/.git")]
    [InlineData("node_modules/token")]
    [InlineData(".ssh")]
    public void AWalkerStillStopsAtBlockedFolders(string folder) => Assert.NotNull(Policy.EvaluateWalkFolder(folder, WorkspaceAccessRules.Empty));

    [Fact]
    public void WithNoExemptExtensionAWalkerStopsAtASensitiveWordAndTheRootIsAlwaysOpen()
    {
        var strict = new FileAccessPolicy(null, []);

        Assert.Equal("The path contains 'token', which marks sensitive content. If it is your code, unblock it under Workspaces, Access rules.", strict.EvaluateWalkFolder("src/auth/token", WorkspaceAccessRules.Empty));
        Assert.Null(Policy.EvaluateWalkFolder(string.Empty, WorkspaceAccessRules.Empty));
        Assert.Null(Policy.EvaluateWalkFolder(null, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void ABlockedFolderAndABlockedNameStillWinForAJavaFile()
    {
        Assert.Contains("'bin' is a restricted folder", Policy.Evaluate("bin/com/acme/Token.java"), StringComparison.Ordinal);
        Assert.Equal(SecretsReason, Policy.Evaluate("src/main/resources/application.properties"));
    }

    [Fact]
    public void TheFolderProbeNameIsShared() => Assert.Equal("waymark-folder-probe", FileAccessPolicy.FolderProbeName);
}
