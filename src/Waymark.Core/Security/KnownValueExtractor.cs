using System.Collections;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Waymark.Core.Security;

/// <summary>
/// Reads the secret values out of a credential or settings file: values under a credential-like name (see <see cref="SensitiveNames"/>), the
/// password parts of connection strings and URLs, docker 'auth' blobs, and long machine-made values whatever their name. Formats: JSON, XML
/// (.config, NuGet.Config, settings.xml), .netrc, .git-credentials, .pgpass and key/value lines (.env, INI, YAML, properties, .npmrc).
/// Pure: no file or network access.
/// </summary>
public static class KnownValueExtractor
{
    // Words that sit under credential names in sample files and are no secret.
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "development", "production", "staging", "default", "enabled", "disabled", "testing", "example", "debug", "release",
    };

    private static readonly string[] ConnectionStringSecrets = ["password", "pwd", "accountkey", "sharedaccesskey", "sharedaccesssignature", "clientsecret"];

    /// <summary>The secret values in a file's text; <paramref name="fileName"/> picks the format.</summary>
    public static IReadOnlyList<string> FromFile(string fileName, string text)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(text);
        var name = Path.GetFileName(fileName).ToLowerInvariant();
        var values = new List<string>();
        var trimmed = text.TrimStart();
        if (name is ".netrc" or "_netrc")
        {
            FromNetrc(text, values);
        }
        else if (name == ".git-credentials")
        {
            foreach (var line in Lines(text))
            {
                AddUrlPassword(line.Trim(), values);
            }
        }
        else if (name is ".pgpass" or "pgpass.conf")
        {
            FromPgpass(text, values);
        }
        else if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            if (!TryFromJson(text, values))
            {
                FromLines(text, values);
            }
        }
        else if (trimmed.StartsWith('<'))
        {
            if (!TryFromXml(text, values))
            {
                FromLines(text, values);
            }
        }
        else
        {
            FromLines(text, values);
        }

        return Clean(values);
    }

    /// <summary>The values of environment variables with a credential-like name.</summary>
    public static IReadOnlyList<string> FromEnvironment(IDictionary variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var values = new List<string>();
        foreach (DictionaryEntry entry in variables)
        {
            if (entry.Key is string name && entry.Value is string value && SensitiveNames.IsSensitive(name))
            {
                AddValue(value, values);
            }
        }

        return Clean(values);
    }

    /// <summary>The secret parts of a connection string: Password, Pwd, AccountKey, SharedAccessKey and the like.</summary>
    public static IReadOnlyList<string> FromConnectionString(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var values = new List<string>();
        AddConnectionString(connectionString, values);
        return Clean(values);
    }

    /// <summary>True for a value worth hiding wherever it appears: not a placeholder, a path, a plain address, a number or a common word.</summary>
    public static bool IsWorthMasking(string? value)
    {
        if (!KnownValueSet.IsKeepable(value))
        {
            return false;
        }

        var text = value!;
        if (CommonWords.Contains(text) || text.All(char.IsAsciiDigit) && text.Length < 10)
        {
            return false;
        }

        if (text.StartsWith('/') || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("./", StringComparison.Ordinal)
            || text.StartsWith("../", StringComparison.Ordinal) || (text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/'))
        {
            return false;
        }

        // An address without credentials names a place, not a secret.
        return !(text.Contains("://", StringComparison.Ordinal) && !text.Contains('@'));
    }

    private static IReadOnlyList<string> Clean(List<string> values) =>
        [.. values.Select(value => value.Trim()).Where(IsWorthMasking).Distinct(StringComparer.Ordinal)];

    private static void FromLines(string text, List<string> values)
    {
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';' || line.StartsWith("//", StringComparison.Ordinal) && !line.Contains('='))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..].TrimStart();
            }

            // '=' wins over ':' so an .npmrc line (//registry/:_authToken=...) splits at its '='; a YAML line has only the ':'.
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                separator = line.IndexOf(':');
            }

            if (separator <= 0)
            {
                continue;
            }

            var key = Unquote(line[..separator].Trim().TrimStart('-').Trim());
            // A JSON-like line that did not parse as JSON ("password": "x",) ends with the comma that separates it from the next one.
            var value = Unquote(StripComment(line[(separator + 1)..].Trim()).TrimEnd(',').TrimEnd());
            AddNamedValue(key, value, values);
        }
    }

    private static bool TryFromJson(string text, List<string> values)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64 });
            Walk(document.RootElement, null, false, values);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Walk(JsonElement element, string? name, bool inConnectionStrings, List<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var section = inConnectionStrings || string.Equals(property.Name, "ConnectionStrings", StringComparison.OrdinalIgnoreCase);
                    Walk(property.Value, property.Name, section, values);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, name, inConnectionStrings, values);
                }

                break;

            case JsonValueKind.String:
                var value = element.GetString() ?? string.Empty;
                if (inConnectionStrings)
                {
                    AddConnectionString(value, values);
                }

                if (string.Equals(name, "auth", StringComparison.OrdinalIgnoreCase))
                {
                    AddBasicAuth(value, values);
                }

                AddNamedValue(name, value, values);
                break;
        }
    }

    private static bool TryFromXml(string text, List<string> values)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return false;
        }

        foreach (var element in document.Descendants())
        {
            var key = element.Attribute("key")?.Value;
            var keyed = element.Attribute("value")?.Value;
            if (key is not null && keyed is not null)
            {
                AddNamedValue(key, keyed, values);
            }

            foreach (var attribute in element.Attributes())
            {
                var attributeName = attribute.Name.LocalName;
                if (attributeName.Contains("connectionstring", StringComparison.OrdinalIgnoreCase))
                {
                    AddConnectionString(attribute.Value, values);
                }
                else if (attributeName is not "key" and not "value")
                {
                    AddNamedValue(attributeName, attribute.Value, values);
                }
            }

            if (!element.HasElements)
            {
                AddNamedValue(element.Name.LocalName, element.Value, values);
            }
        }

        return true;
    }

    private static void FromNetrc(string text, List<string> values)
    {
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < tokens.Length - 1; index++)
        {
            if (string.Equals(tokens[index], "password", StringComparison.OrdinalIgnoreCase))
            {
                AddValue(tokens[index + 1], values);
            }
        }
    }

    // hostname:port:database:username:password, with \: and \\ escapes.
    private static void FromPgpass(string text, List<string> values)
    {
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var fields = new List<string>();
            var current = new StringBuilder();
            for (var index = 0; index < line.Length; index++)
            {
                var c = line[index];
                if (c == '\\' && index + 1 < line.Length)
                {
                    current.Append(line[++index]);
                }
                else if (c == ':' && fields.Count < 4)
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }

            if (fields.Count == 4)
            {
                AddValue(current.ToString(), values);
            }
        }
    }

    private static void AddNamedValue(string? name, string value, List<string> values)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (name is not null && name.Contains("connectionstring", StringComparison.OrdinalIgnoreCase))
        {
            AddConnectionString(value, values);
        }

        AddUrlPassword(value, values);
        AddUrlParameterSecrets(value, values);
        if (SensitiveNames.IsSensitive(name) || LooksGenerated(value))
        {
            AddValue(value, values);
        }
    }

    private static void AddConnectionString(string value, List<string> values)
    {
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = part[..equals].Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            if (ConnectionStringSecrets.Contains(key))
            {
                AddValue(Unquote(part[(equals + 1)..].Trim()), values);
            }
        }

        AddUrlPassword(value, values);
    }

    // The password of scheme://user:password@host, as written and decoded.
    private static void AddUrlPassword(string value, List<string> values)
    {
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme <= 0)
        {
            return;
        }

        var start = scheme + 3;
        var at = value.IndexOf('@', start);
        var slash = value.IndexOf('/', start);
        if (at < 0 || (slash >= 0 && slash < at))
        {
            return;
        }

        var userInfo = value[start..at];
        var colon = userInfo.IndexOf(':');
        if (colon < 0 || colon == userInfo.Length - 1)
        {
            return;
        }

        var password = userInfo[(colon + 1)..];
        AddValue(password, values);
        try
        {
            AddValue(Uri.UnescapeDataString(password), values);
        }
        catch (UriFormatException)
        {
            // The raw form is already kept.
        }
    }

    // A URL can carry the secret as a parameter, as JDBC URLs do: a password parameter after '?' or '&' (MySQL, PostgreSQL) or ';' (SQL Server).
    private static void AddUrlParameterSecrets(string value, List<string> values)
    {
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme <= 0)
        {
            return;
        }

        foreach (var part in value[(scheme + 3)..].Split((char[])['?', '&', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || equals == part.Length - 1 || !SensitiveNames.IsSensitive(part[..equals]))
            {
                continue;
            }

            var secret = part[(equals + 1)..];
            AddValue(secret, values);
            AddValue(Uri.UnescapeDataString(secret), values);
        }
    }

    // A docker 'auth' value is base64 of user:password.
    private static void AddBasicAuth(string value, List<string> values)
    {
        AddValue(value, values);
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value));
            var colon = decoded.IndexOf(':');
            if (colon >= 0)
            {
                AddValue(decoded[(colon + 1)..], values);
            }
        }
        catch (FormatException)
        {
            // Not base64: the value itself is kept.
        }
    }

    private static void AddValue(string value, List<string> values)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        values.Add(trimmed);

        // Maven writes an encrypted password, and the master password of settings-security.xml, as {base64}: a shape the placeholder filter drops as
        // {name}. The inside is the secret, kept when it looks machine-made, so a placeholder such as {password} never makes 'password' a known value.
        if (trimmed.Length > 2 && trimmed[0] == '{' && trimmed[^1] == '}' && LooksGenerated(trimmed[1..^1]))
        {
            values.Add(trimmed[1..^1]);
        }
    }

    // A value no person typed: long, letters and digits, and high entropy. Kept whatever its name.
    private static bool LooksGenerated(string value) =>
        value.Length >= 16
        && !value.Contains(' ')
        && value.Any(char.IsAsciiDigit)
        && value.Any(char.IsAsciiLetter)
        && RedactionValueFilters.Entropy(value) >= 3.5
        && !value.Contains("://", StringComparison.Ordinal);

    private static string StripComment(string value)
    {
        if (value.Length > 0 && value[0] is '"' or '\'')
        {
            return value;
        }

        var hash = value.IndexOf(" #", StringComparison.Ordinal);
        return hash >= 0 ? value[..hash].TrimEnd() : value;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
        {
            return value[1..^1];
        }

        return value;
    }

    private static IEnumerable<string> Lines(string text) => text.Split('\n').Select(line => line.TrimEnd('\r'));
}
