using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>The keys-only view of settings files: structure kept, no value ever shown.</summary>
public sealed class SettingsKeyViewTests
{
    private const string Secret = "Sup3rS3cretValue";

    [Theory]
    [InlineData("appsettings.json", true)]
    [InlineData("src/Api/appsettings.Production.json", true)]
    [InlineData(".env", true)]
    [InlineData(".env.local", true)]
    [InlineData("application.properties", true)]
    [InlineData("application-dev.yml", true)]
    [InlineData("application.yaml", true)]
    [InlineData("bootstrap.yml", true)]
    [InlineData("bootstrap-cloud.properties", true)]
    [InlineData("settings.xml", false)]
    [InlineData("server.jks", false)]
    [InlineData("cert.pem", false)]
    [InlineData(".env.pem", false)]
    [InlineData(".env.key", false)]
    [InlineData("bootstrap.json", false)]
    [InlineData("local.properties", false)]
    [InlineData("", false)]
    public void AppliesToSettingsFilesOnly(string name, bool expected) =>
        Assert.Equal(expected, SettingsKeyView.Applies(name));

    [Fact]
    public void NestedJsonKeepsItsStructure()
    {
        var json = $$"""
            {
              // a comment
              "ConnectionStrings": { "Main": "Server=db;Password={{Secret}}" },
              "Logging": { "LogLevel": { "Default": "Information" } },
              "Port": 8080,
              "Enabled": true,
              "Empty": "",
              "Nothing": null,
              "Hosts": ["a", "b", "{{Secret}}"],
            }
            """;

        var view = SettingsKeyView.Render("appsettings.json", json);

        Assert.DoesNotContain(Secret, view, StringComparison.Ordinal);
        Assert.DoesNotContain("Information", view, StringComparison.Ordinal);
        Assert.Contains("\"Main\": <text>", view, StringComparison.Ordinal);
        Assert.Contains("\"Default\": <text>", view, StringComparison.Ordinal);
        Assert.Contains("\"Port\": <number>", view, StringComparison.Ordinal);
        Assert.Contains("\"Enabled\": <true/false>", view, StringComparison.Ordinal);
        Assert.Contains("\"Empty\": <empty>", view, StringComparison.Ordinal);
        Assert.Contains("\"Nothing\": <empty>", view, StringComparison.Ordinal);
        Assert.Contains("\"Hosts\": [3 items]", view, StringComparison.Ordinal);
        Assert.Contains("\"LogLevel\": {", view, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertiesShowKeysInOrder()
    {
        var view = SettingsKeyView.Render("application.properties",
            $"spring.datasource.password={Secret}\nserver.port=8080\n# comment {Secret}\nfeature.on=true\nempty=\n");

        Assert.DoesNotContain(Secret, view, StringComparison.Ordinal);
        Assert.Equal("empty = <empty>\nfeature.on = <true/false>\nserver.port = <number>\nspring.datasource.password = <text>", view.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void EnvShowsNamesOnly()
    {
        var view = SettingsKeyView.Render(".env",
            $"# {Secret}\nexport API_KEY=\"{Secret}\"\nPORT=5000 # web\nnot a line {Secret}\n=nameless{Secret}\nBAD NAME={Secret}\n");

        Assert.DoesNotContain(Secret, view, StringComparison.Ordinal);
        Assert.Equal("API_KEY=<text>\nPORT=<number>", view.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void YamlKeepsKeysListsAndDocuments()
    {
        var yaml = $$"""
            spring:
              datasource:
                url: jdbc:postgresql://db/{{Secret}}
                password: "{{Secret}}" # quoted
              profiles:
                - dev
                - {{Secret}}
            servers:
              - name: a
                port: 80
            flow: [a, {{Secret}}]
            map: { k: {{Secret}} }
            cert: |
              -----BEGIN-----
              {{Secret}}
              key: {{Secret}}
            folded: >-
              {{Secret}}
            ---
            other: 1
            """;

        var view = SettingsKeyView.Render("application.yml", yaml).ReplaceLineEndings("\n");

        Assert.DoesNotContain(Secret, view, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN", view, StringComparison.Ordinal);
        Assert.Contains("    url: <text>", view, StringComparison.Ordinal);
        Assert.Contains("    password: <text>", view, StringComparison.Ordinal);
        Assert.Contains("    - [2 items]", view, StringComparison.Ordinal);
        Assert.Contains("  - name: <text>", view, StringComparison.Ordinal);
        Assert.Contains("    port: <number>", view, StringComparison.Ordinal);
        Assert.Contains("flow: [2 items]", view, StringComparison.Ordinal);
        Assert.Contains("map: {map}", view, StringComparison.Ordinal);
        Assert.Contains("cert: <text>", view, StringComparison.Ordinal);
        Assert.DoesNotContain("key:", view, StringComparison.Ordinal);
        Assert.Contains("folded: <text>", view, StringComparison.Ordinal);
        Assert.Contains("---\nother: <number>", view, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[a, b]", 2)]
    [InlineData("[]", 0)]
    [InlineData("[ ]", 0)]
    [InlineData("[one]", 1)]
    [InlineData("[\"a,b\", 'c]d', [e, f], {g: h}]", 4)]
    [InlineData("[a, b] # comment", 2)]
    [InlineData("[a,", null)]
    public void AFlowListGivesItsLength(string value, int? expected) => Assert.Equal(expected, SettingsKeyView.FlowListCount(value));

    [Theory]
    [InlineData("appsettings.json", "{ \"a\": \"Sup3rS3cretValue\", ")]
    [InlineData("appsettings.json", "Sup3rS3cretValue")]
    [InlineData("application.yml", "\"Sup3rS3cretValue\n  more Sup3rS3cretValue\"\n\tkey: Sup3rS3cretValue")]
    [InlineData(".env", "Sup3rS3cretValue")]
    [InlineData("application.properties", "\\u12")]
    public void MalformedInputNeverShowsAValue(string name, string text)
    {
        var view = SettingsKeyView.Render(name, text);

        Assert.DoesNotContain(Secret, view, StringComparison.Ordinal);
    }

    [Fact]
    public void OversizedInputIsRefused()
    {
        var text = new string('a', SettingsKeyView.MaxChars + 1);

        Assert.Throws<ArgumentException>(() => SettingsKeyView.Render("application.yml", text));
    }

    [Fact]
    public void AFileTheViewDoesNotCoverIsRefused() =>
        Assert.Throws<ArgumentException>(() => SettingsKeyView.Render("settings.xml", "<settings/>"));

    [Theory]
    [InlineData("", SettingsKeyView.EmptyValue)]
    [InlineData("~", SettingsKeyView.EmptyValue)]
    [InlineData("''", SettingsKeyView.EmptyValue)]
    [InlineData("TRUE", SettingsKeyView.BooleanValue)]
    [InlineData("-1.5e3", SettingsKeyView.NumberValue)]
    [InlineData("\"42\"", SettingsKeyView.NumberValue)]
    [InlineData("abc", SettingsKeyView.TextValue)]
    public void PlaceholdersByKind(string raw, string expected) =>
        Assert.Equal(expected, SettingsKeyView.Placeholder(raw));
}

/// <summary>The policy's keys-view decision: only the blocked name is lifted, every other block stands.</summary>
public sealed class FileAccessPolicyKeysViewTests
{
    private readonly FileAccessPolicy _policy = new();

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("src/main/resources/application.yml")]
    [InlineData(".env")]
    [InlineData(".env.local")]
    public void ASettingsFileRefusedOnlyByNameIsAllowed(string path)
    {
        Assert.NotNull(_policy.Evaluate(path));
        Assert.Null(_policy.EvaluateKeysView(path, WorkspaceAccessRules.Empty));
    }

    [Theory]
    [InlineData("settings.xml")]
    [InlineData("server.jks")]
    [InlineData("logs/application.yml")]
    [InlineData(".git/application.yml")]
    [InlineData("secrets/application.yml")]
    [InlineData("src/Program.cs")]
    public void EverythingElseStaysRefused(string path) =>
        Assert.NotNull(_policy.EvaluateKeysView(path, WorkspaceAccessRules.Empty));
}
