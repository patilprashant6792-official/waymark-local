using System.Text.RegularExpressions;

namespace Waymark.Core.Security.Rules;

/// <summary>
/// Waymark's own rules. <see cref="Leading"/> are the original shape rules (private keys, well-known token prefixes, connection strings, JSON,
/// environment lines, headers, command-line options): they run first, in this order, and keep their exact behaviour. <see cref="Specific"/> adds
/// cloud formats; it runs before the provider rules so those findings keep a Waymark kind. <see cref="Trailing"/> runs last and catches what is
/// left: a secret-named key with a quoted value anywhere, a secret-named key on a configuration line, and long machine-made tokens.
/// </summary>
internal static partial class WaymarkRules
{
    private const int TimeoutMilliseconds = 200;

    // A value that only names where the secret comes from, standing alone as the whole value: ${DB_PASSWORD}, $DB_PASSWORD, {password}, %DB_PWD%,
    // <your-password>, or a shell command substitution $(rand 12) that makes it when a script runs (retest of N20). Such a line shows a setting's
    // shape, not a secret, so it is left readable. A $NAME placeholder must be upper case (an environment variable); a value that starts with a
    // dollar sign followed by lower case is still treated as a secret.
    // A backtick may close it too, as in Markdown code (`password=$(rand 12)`, RN5).
    private const string Placeholder = @"[""'`]?(?:\$\{[^}\r\n]*\}|\$\([^)\r\n]*\)|(?-i:\$[A-Z_][A-Z0-9_]*)|\{[^}\r\n]*\}|%[A-Za-z_][A-Za-z0-9_]*%|<[^>\r\n]*>)[""'`]?(?:[;""'`\s,)\]|]|$)";

    // The words a secret-named key ends with, for the generic rules (the key must end with one, so tokenType and max_tokens stay readable).
    private const string SecretWord =
        @"(?:password|passwd|pwd|passphrase|secret|token|api[_.\-]?key|access[_.\-]?key|private[_.\-]?key|auth[_.\-]?key|credentials?|connection[_.\-]?string)";

    private static readonly string[] SecretWordKeywords =
        ["password", "passwd", "pwd", "passphrase", "secret", "token", "key", "credential", "connection"];

    private static readonly string[] IntegrityContext =
        ["integrity", "sha1-", "sha256-", "sha384-", "sha512-", "contenthash", "\"hash\"", "checksum", "base64,", "nonce"];

    public static IReadOnlyList<RedactionRule> Leading { get; } =
    [
        Whole("private-key", PrivateKeyBlock),
        Whole("private-key", PrivateKeyOpen),
        Whole("aws-access-key", AwsAccessKey),
        Whole("github-token", GitHubToken),
        Whole("slack-token", SlackToken),
        Whole("nuget-api-key", NuGetApiKey),
        Whole("google-api-key", GoogleApiKey),
        Whole("voyage-api-key", VoyageApiKey),
        Whole("waymark-credential", WaymarkCredential),
        Whole("api-key", SecretKeyPrefix),
        Whole("jwt", JsonWebToken),
        Whole("url-credentials", UrlCredentials),
        Keep("connection-secret", ConnectionSecret),
        Keep("json-secret", JsonSecret),
        Keep("auth-header", AuthHeader),
        Keep("cli-secret", CliSecret),
        Keep("env-secret", EnvSecret),
        Keep("env-secret", EnvSecretInline),
    ];

    public static IReadOnlyList<RedactionRule> Specific { get; } =
    [
        Linear("azure-sas", @"[?&;]sig=([A-Za-z0-9%+/=]{20,})", ["sig="], filterValues: true),
        Linear("azure-sas", @"(?i)SharedAccessSignature=([^;\s""']{20,})", ["sharedaccesssignature"], filterValues: true),
        Linear(
            "cloud-id",
            @"(?i)(?:tenant|client|app(?:lication)?|subscription|directory|object)[_.\-]?id[""']?[ \t]*(?::=|=>|=|:)[ \t]*[""']?"
            + @"([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})",
            ["tenant", "client", "app", "subscription", "directory", "object"],
            filterValues: true),
        Linear("gcp-key-id", @"""private_key_id""\s*:\s*""([a-f0-9]{40})""", ["private_key_id"], filterValues: true),
        Linear(
            "xml-secret",
            @"(?i)<([a-z0-9_.:\-]{0,40}(?:password|passwd|pwd|passphrase|secret|token|apikey|api_key|accesskey|access_key|privatekey|private_key|connectionstring|credentials?))>"
            + @"([^<\r\n]{4,})</",
            SecretWordKeywords,
            secretGroup: 2,
            filterValues: true),
        Linear(
            "xml-secret",
            @"(?i)<add\s+key\s*=\s*""[^""]{0,60}(?:password|passwd|pwd|secret|token|apikey|api_key|accesskey|access_key|connectionstring|credentials?)""\s+value\s*=\s*""([^""]{4,})""",
            SecretWordKeywords,
            filterValues: true),
    ];

    public static IReadOnlyList<RedactionRule> Trailing { get; } =
    [
        // A secret-named key with a quoted value, anywhere: code, JSON, YAML, TOML, named arguments ('apiKey: "..."', 'password="..."').
        // A backtick value must not start or end with a space: in Markdown, `password=` followed by prose and another code span is not a value (RN5).
        Linear(
            "config-secret",
            @"(?i)(?:^|[^a-z0-9_])[a-z0-9_.\-]{0,40}" + SecretWord + @"[""'`]?[ \t]*(?::=|=>|=|:)[ \t]*"
            + @"(?:""([^""\r\n]{4,})""|'([^'\r\n]{4,})'|`([^`\s][^`\r\n]{2,}[^`\s])`)",
            SecretWordKeywords,
            filterValues: true),

        // A secret-named key with a bare value that ends its line (.env, INI, YAML, properties, logs), in any letter case. The key may follow the
        // start of the line or a space, so a log prefix, a YAML '- ' item or a bullet does not hide it. The value must end the line, so a statement
        // ('user.Password = hash;'), a call or an expression stays readable; a reference such as process.env.API_KEY is left alone by the value filters.
        Linear(
            "config-secret",
            @"(?im)(?:^|[ \t])(?:export[ \t]+)?[""']?[a-z0-9_.\-]{0,40}" + SecretWord + @"[""']?[ \t]*[:=][ \t]*"
            + @"([^\s""'`#;,()\[\]{}<>]{4,})[ \t]*(?:#[^\r\n]*)?\r?$",
            SecretWordKeywords,
            filterValues: true),

        // A long machine-made token with no name around it. Hashes that are meant to be read (integrity, checksums) and paths stay readable.
        new RedactionRule(
            "random-token",
            RandomToken,
            RedactionTarget.Whole,
            filterValues: true,
            exclude: IsReadableToken),
    ];

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex PrivateKeyBlock();

    // A key whose end was cut off, for example by an output limit.
    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[A-Za-z0-9+/=\r\n ]{64,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex PrivateKeyOpen();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AGPA|AIDA|AROA)[0-9A-Z]{16}\b", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36,255}|github_pat_[A-Za-z0-9_]{50,255})\b", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\bxox[abprs]-[A-Za-z0-9\-]{10,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"\boy2[a-z0-9]{43}\b", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex NuGetApiKey();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_\-]{35}\b", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex GoogleApiKey();

    // Voyage AI keys: 'pa-' from the Voyage dashboard, 'al-' (optionally scoped, 'al-eu-') from MongoDB Atlas. Long enough that ordinary hyphenated words do not match.
    [GeneratedRegex(@"\b(?:pa|al)-[A-Za-z0-9_\-]{32,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex VoyageApiKey();

    [GeneratedRegex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9_\-]{20,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex SecretKeyPrefix();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex JsonWebToken();

    // user:password in front of the @ of a URL. A name without a colon (ssh://git@host) is not a secret.
    [GeneratedRegex(@"(?<=://)[^\s/@:'""<>]+:[^\s/@'""<>]+(?=@)", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex UrlCredentials();

    // The value after a password-like name and an equals sign: connection strings (Password=, Pwd=, AccountKey=, SharedAccessKey=) and
    // --password= options. Ordinary code such as 'user.Password = hash;' has spaces around the sign and is left alone.
    // A printf placeholder (storePassword=%s) is a format, not a value (N20).
    // The value stops at a backtick or at ' |' (Markdown code and table cells, RN5), so a hidden value never takes the rest of a table row with it.
    [GeneratedRegex(@"(?<keep>\b[A-Za-z_]{0,40}(?:password|pwd|accountkey|sharedaccesskey)=)(?!\[redacted:)(?!" + Placeholder + @")(?!%[-+ #0]*\d*(?:\.\d+)?[sdqvx](?:[;""'\s\\&]|$))(?:(?!\s\|)[^;""'`\r\n]){3,}", RegexOptions.IgnoreCase, TimeoutMilliseconds)]
    private static partial Regex ConnectionSecret();

    // A JSON value under a key that ends with a secret word, so "tokenType" and "max_tokens" are not touched.
    [GeneratedRegex(@"(?<keep>""[A-Za-z0-9_.\-]*(?:password|passwd|pwd|secret|apikey|api_key|accesskey|access_key|privatekey|private_key|token)""\s*:\s*"")(?!\[redacted:)[^""\r\n]{4,}(?="")", RegexOptions.IgnoreCase, TimeoutMilliseconds)]
    private static partial Regex JsonSecret();

    // Upper-case environment lines as printed by 'set', 'env' or a .env file (GITHUB_TOKEN=..., a bare TOKEN=...): the name must end with the
    // sensitive word, so MAX_TOKEN_COUNT is not touched.
    [GeneratedRegex(@"(?<keep>^[ \t]*(?:export[ \t]+)?[A-Z0-9_]*(?:PASSWORD|SECRET|TOKEN|API_?KEY|ACCESS_?KEY|PRIVATE_?KEY|CONNECTION_STRING)[ \t]*=[ \t]*)(?!\[redacted:)(?!" + Placeholder + @")[^\r\n]{4,}", RegexOptions.Multiline, TimeoutMilliseconds)]
    private static partial Regex EnvSecret();

    // The same names in the middle of a line: after 'export' (a report line such as 'command: export API_KEY=...') or after ';', '&' or '|'
    // ('cd app; TOKEN=... ./run'). Only the value is hidden, up to the next space or separator (or the closing quote), so the rest of the
    // command stays readable. A line that starts with the name is handled by EnvSecret above.
    [GeneratedRegex(@"(?<keep>(?:\bexport[ \t]+|(?<=[;&|][ \t]*))[A-Z0-9_]*(?:PASSWORD|SECRET|TOKEN|API_?KEY|ACCESS_?KEY|PRIVATE_?KEY|CONNECTION_STRING)[ \t]*=)(?!\[redacted:)(?!" + Placeholder + @")(?:""[^""\r\n]{4,}""|'[^'\r\n]{4,}'|[^\s;&|""']{4,})", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex EnvSecretInline();

    // The credential after 'Authorization: Bearer' or 'Basic' in a header line, a curl -H argument or a log.
    [GeneratedRegex(@"(?<keep>\bAuthorization[ \t]*[:=][ \t]*[""']?(?:Bearer|Basic|Token)[ \t]+)(?!\[redacted:)[A-Za-z0-9._~+/=\-]{8,}", RegexOptions.IgnoreCase, TimeoutMilliseconds)]
    private static partial Regex AuthHeader();

    // Waymark's own credentials: access values, refresh values and access keys. Each one opens this computer to whoever holds it.
    [GeneratedRegex(@"\bsm[akr]_[A-Za-z0-9_\-]{20,}", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex WaymarkCredential();

    // A secret given as a command-line option followed by a space and its value (--password, --token, --api-key, --client-secret).
    // The '=' form is caught by the rules above.
    [GeneratedRegex(@"(?<keep>(?:^|[ \t])--(?:password|passwd|token|api-key|apikey|secret|client-secret)[ \t]+)(?!\[redacted:)(?!-)(?!" + Placeholder + @")[^\s""']{3,}", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeoutMilliseconds)]
    private static partial Regex CliSecret();

    // A run of base64 or base64url characters that no other such character touches. Lookarounds need the backtracking engine; the classes are
    // simple, so each start position costs at most the run length.
    [GeneratedRegex(@"(?<![A-Za-z0-9+/_\-])[A-Za-z0-9+/_\-]{32,4096}={0,2}(?![A-Za-z0-9+/_\-=])", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex RandomToken();

    /// <summary>The provider rules as rules.</summary>
    public static RedactionRule FromProvider(ProviderRuleDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var pattern = definition.Pattern;
        return new RedactionRule(
            definition.Kind,
            () => RedactionRegex.Linear(pattern),
            RedactionTarget.SecretGroup,
            definition.Keywords,
            definition.SecretGroup,
            definition.EntropyFloor,
            definition.EntropyFloorInclusive,
            filterValues: true,
            exclude: definition.Kind == NameProneKind ? IsNameNotValue : null);
    }

    // This provider rule takes any word of ten characters after 'key', 'auth' or 'token' and a comma or colon, so a parameter list
    // (AgentKeyStore keys, AgentProviderHealth health) lost its type names. A name in PascalCase made of at least two words is code, not a value;
    // a secret-named setting still loses such a value to Waymark's own rules, which run after this one.
    private const string NameProneKind = "generic-api-key";

    private static bool IsNameNotValue(string input, Match match, string token) => token.Count(char.IsAsciiLetterUpper) >= 2 && IsTypeName(token);

    // A token that is meant to be read: a hash after an integrity or checksum label, a data URI, a path made of words, or something that does not
    // look machine-made at all.
    private static bool IsReadableToken(string input, Match match, string token)
    {
        var core = token.TrimEnd('=');
        if (core.Contains('/') && core.Split('/').Any(IsLowerWord))
        {
            return true;
        }

        // The last part of a qualified class name (com.android.build.gradle.internal.errors.SomeLongReporterName): an identifier after a dot, letters
        // and digits only, starting with a capital and made of words (N33).
        if (match.Index > 0 && input[match.Index - 1] == '.' && IsTypeName(core))
        {
            return true;
        }

        // An integrity hash written as one run (sha512-...): the dash joins the label to the hash.
        if (core.StartsWith("sha1-", StringComparison.OrdinalIgnoreCase) || core.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase)
            || core.StartsWith("sha384-", StringComparison.OrdinalIgnoreCase) || core.StartsWith("sha512-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!RedactionValueFilters.LooksRandom(core))
        {
            return true;
        }

        var start = Math.Max(0, match.Index - 24);
        var before = input.AsSpan(start, match.Index - start);
        foreach (var context in IntegrityContext)
        {
            if (before.Contains(context, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLowerWord(string segment) => segment.Length >= 3 && segment.All(char.IsAsciiLetterLower);

    private static bool IsTypeName(string token)
    {
        if (token.Length == 0 || !char.IsAsciiLetterUpper(token[0]))
        {
            return false;
        }

        // A Gradle build-service name: the class name, '_' and a per-class-loader id, a UUID in AGP
        // (com.android.build.gradle.internal.errors.AndroidProblemReporterProvider_3f2a9c1e-...). The id names a class loader, not a secret (N33).
        var underscore = token.LastIndexOf('_');
        if (underscore > 0 && IsLoaderId(token[(underscore + 1)..]) && IsIdentifier(token[..underscore]) && IsWordsName(token[..underscore]))
        {
            return true;
        }

        return IsIdentifier(token) && IsWordsName(token);
    }

    private static bool IsIdentifier(string text) => text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    // A UUID (8-4-4-4-12) or a run of at least 8 hex digits.
    private static bool IsLoaderId(string text) =>
        Guid.TryParseExact(text, "D", out _) || (text.Length >= 8 && text.All(char.IsAsciiHexDigit));

    // Words: most letters are lower case, as in a CamelCase name; a random token mixes cases about evenly.
    private static bool IsWordsName(string name)
    {
        var lower = name.Count(char.IsAsciiLetterLower);
        var upper = name.Count(char.IsAsciiLetterUpper);
        return name.Length > 0 && char.IsAsciiLetterUpper(name[0]) && lower >= upper * 3 && name.Count(char.IsAsciiDigit) <= 2;
    }

    private static RedactionRule Whole(string kind, Func<Regex> pattern) => new(kind, pattern, RedactionTarget.Whole);

    private static RedactionRule Keep(string kind, Func<Regex> pattern) => new(kind, pattern, RedactionTarget.KeepPrefix);

    private static RedactionRule Linear(
        string kind,
        string pattern,
        IReadOnlyList<string> keywords,
        int secretGroup = 0,
        bool filterValues = false,
        Func<string, Match, string, bool>? exclude = null) =>
        new(kind, () => RedactionRegex.Linear(pattern), RedactionTarget.SecretGroup, keywords, secretGroup, filterValues: filterValues, exclude: exclude);
}
