using System.Globalization;
using System.Text.RegularExpressions;

namespace Waymark.Core.Security;

/// <summary>One kind of secret found in a text and how many times.</summary>
public sealed record RedactionFinding(string Kind, int Count);

/// <summary>The text with every found secret replaced by a marker, and what was found.</summary>
public sealed record RedactionResult(string Text, IReadOnlyList<RedactionFinding> Findings)
{
    public bool HasFindings => Findings.Count > 0;
}

/// <summary>
/// Finds secrets that have a recognisable shape (private keys, cloud and source-host tokens, JWTs, passwords in connection strings and URLs,
/// secret-named JSON values and environment lines) and replaces each with a marker made of <c>[redacted:</c>, the kind and a closing bracket. It only replaces what it is sure enough about:
/// it is a safety net for output that is about to leave this computer, not a promise that nothing sensitive is left.
/// </summary>
public static partial class SensitiveDataScanner
{
    /// <summary>Every marker starts with this. Output that carries a finished marker was produced by Waymark, so a write that contains one is refused.</summary>
    public const string MarkerPrefix = "[redacted:";

    /// <summary>Reported when a pattern ran out of time, so the text could not be fully checked.</summary>
    public const string IncompleteKind = "scan-incomplete";

    private const int TimeoutMilliseconds = 200;

    private sealed record Rule(string Kind, Regex Pattern, Func<Match, string> Replace);
    // A value that only names where the secret comes from, standing alone as the whole value: ${DB_PASSWORD}, $DB_PASSWORD, {password}, %DB_PWD%,
    // <your-password>. Such a line shows a setting's shape, not a secret, so it is left readable. A $NAME placeholder must be upper case (an
    // environment variable); '$ecret123' is still treated as a secret.
    private const string Placeholder = @"[""']?(?:\$\{[^}\r\n]*\}|(?-i:\$[A-Z_][A-Z0-9_]*)|\{[^}\r\n]*\}|%[A-Za-z_][A-Za-z0-9_]*%|<[^>\r\n]*>)[""']?(?:[;""'\s]|$)";

    private static readonly Rule[] Rules =
    [
        Whole("private-key", PrivateKeyBlock()),
        Whole("private-key", PrivateKeyOpen()),
        Whole("aws-access-key", AwsAccessKey()),
        Whole("github-token", GitHubToken()),
        Whole("slack-token", SlackToken()),
        Whole("nuget-api-key", NuGetApiKey()),
        Whole("google-api-key", GoogleApiKey()),
        Whole("voyage-api-key", VoyageApiKey()),
        Whole("waymark-credential", WaymarkCredential()),
        Whole("api-key", SecretKeyPrefix()),
        Whole("jwt", JsonWebToken()),
        Whole("url-credentials", UrlCredentials()),
        Keep("connection-secret", ConnectionSecret()),
        Keep("json-secret", JsonSecret()),
        Keep("auth-header", AuthHeader()),
        Keep("cli-secret", CliSecret()),
        Keep("env-secret", EnvSecret()),
        Keep("env-secret", EnvSecretInline()),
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

    // Password=...; in a connection string or --password=... on a command line. No spaces around the = so that code such as 'user.Password = hash;' is left alone.
    [GeneratedRegex(@"(?<keep>\b[A-Za-z_]{0,40}(?:password|pwd|accountkey|sharedaccesskey)=)(?!\[redacted:)(?!" + Placeholder + @")[^;""'\r\n]{3,}", RegexOptions.IgnoreCase, TimeoutMilliseconds)]
    private static partial Regex ConnectionSecret();

    // "somePassword": "value" - the name must end with the sensitive word, so "tokenType" and "max_tokens" are not touched.
    [GeneratedRegex(@"(?<keep>""[A-Za-z0-9_.\-]*(?:password|passwd|pwd|secret|apikey|api_key|accesskey|access_key|privatekey|private_key|token)""\s*:\s*"")(?!\[redacted:)[^""\r\n]{4,}(?="")", RegexOptions.IgnoreCase, TimeoutMilliseconds)]
    private static partial Regex JsonSecret();

    // GITHUB_TOKEN=... lines as printed by 'set', 'env' or a .env file, and the bare TOKEN=, PASSWORD=, SECRET=, API_KEY= too. The name must end with
    // the sensitive word, so MAX_TOKEN_COUNT is not touched. Upper-case names only: lower-case 'token = ...' is ordinary code and stays readable.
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

    // A secret given as a command-line option with a space: --password hunter2, --token abc, --api-key abc. The '=' form is caught by the rules above.
    [GeneratedRegex(@"(?<keep>(?:^|[ \t])--(?:password|passwd|token|api-key|apikey|secret|client-secret)[ \t]+)(?!\[redacted:)(?!-)(?!" + Placeholder + @")[^\s""']{3,}", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeoutMilliseconds)]
    private static partial Regex CliSecret();

    public static string Marker(string kind) => MarkerPrefix + kind + "]";

    /// <summary>
    /// True when the text contains a finished marker (the prefix, a kind and the closing bracket). The bare prefix, as written in this very source file,
    /// does not count, so Waymark can still be used to edit its own code. A pattern that runs out of time counts as a marker: the write is refused.
    /// </summary>
    public static bool ContainsMarker(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            return FinishedMarker().IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    [GeneratedRegex(@"\[redacted:[a-z][a-z\-]*\]", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex FinishedMarker();

    public static RedactionResult Redact(string text) => Redact(text, keepLineBreaks: false);

    /// <summary>
    /// As <see cref="Redact(string)"/>; with <paramref name="keepLineBreaks"/> a secret that spans lines (a private key block) leaves as many line
    /// breaks after its marker as it had, so the text keeps its line count and a line number read before still points at the same line.
    /// </summary>
    public static RedactionResult Redact(string text, bool keepLineBreaks)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return new RedactionResult(text, []);
        }

        var findings = new List<RedactionFinding>();
        var current = text;
        foreach (var rule in Rules)
        {
            var count = 0;
            try
            {
                current = rule.Pattern.Replace(current, match =>
                {
                    count++;
                    var marker = rule.Replace(match);
                    return keepLineBreaks ? marker + new string('\n', LineBreaksLost(match.Value, marker)) : marker;
                });
            }
            catch (RegexMatchTimeoutException)
            {
                Add(findings, IncompleteKind, 1);
                continue;
            }

            if (count > 0)
            {
                Add(findings, rule.Kind, count);
            }
        }

        return new RedactionResult(current, findings);
    }

    /// <summary>Adds a finding to a list, merging it with an earlier finding of the same kind.</summary>
    public static void Add(List<RedactionFinding> findings, string kind, int count)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var index = findings.FindIndex(f => string.Equals(f.Kind, kind, StringComparison.Ordinal));
        if (index < 0)
        {
            findings.Add(new RedactionFinding(kind, count));
        }
        else
        {
            findings[index] = findings[index] with { Count = findings[index].Count + count };
        }
    }

    /// <summary>For example "github-token, json-secret x3". Contains kinds and counts only, never a value.</summary>
    public static string Summarize(IEnumerable<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return string.Join(
            ", ",
            findings.Select(f => f.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $"{f.Kind} x{f.Count}") : f.Kind));
    }

    private static Rule Whole(string kind, Regex pattern) => new(kind, pattern, _ => Marker(kind));

    private static Rule Keep(string kind, Regex pattern) => new(kind, pattern, match => match.Groups["keep"].Value + Marker(kind));

    // The line breaks the match had that its replacement (which may keep the match's start) no longer has.
    private static int LineBreaksLost(string matched, string replacement) =>
        Math.Max(0, matched.Count(c => c == '\n') - replacement.Count(c => c == '\n'));
}
